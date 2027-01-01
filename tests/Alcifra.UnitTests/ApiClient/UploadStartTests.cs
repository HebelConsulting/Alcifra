using System.Text.Json;
using Alcifra.ApiClient;

namespace Alcifra.UnitTests.ApiClient;

// The native upload path (shared by the desktop, the phone and the load harness) starts a new document in ONE
// request when the folder advertised its `uploads` rel (ADR 1285): the legacy create → create-version chain stays
// for callers that hold only `children` or ask for a mask after finalize.
[Collection(ApiClientSettingsCollection.Name)]
public sealed class UploadStartTests : ApiClientSettingsTest
{
    [Fact]
    public async Task An_upload_with_the_folders_uploads_rel_starts_in_one_request()
    {
        var folderId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var phases = new List<string>();
        LoopbackServer? server = null;
        server = new LoopbackServer((method, path, _) =>
            method == "POST" && path == $"/api/documents/{folderId}/uploads"
                ? (201, JsonSerializer.Serialize(new
                {
                    documentId,
                    versionId,
                    objectKey = "tenants/t/x.txt",
                    uploadUrl = $"{server!.BaseUrl}storage/object-1",
                    links = new[] { new { rel = "self", href = $"/api/documents/{documentId}/versions/{versionId}", method = "GET" } },
                }))
                : method == "PUT" && path == "/storage/object-1"
                    ? (200, string.Empty)
                    : method == "PUT" && path == $"/api/documents/{documentId}/versions/{versionId}"
                        ? (200, JsonSerializer.Serialize(new
                        {
                            row = new { id = documentId, name = "report" },
                        }))
                        : (404, "{}"));
        using var _ = server;
        var documents = new DocumentsClient(
            ApiCore.Over(new HttpClient { BaseAddress = new Uri(server.BaseUrl) }),
            () => throw new InvalidOperationException("no reminders in this test"));

        var uploaded = await documents.UploadFileWithRowAsync(
            childrenHref: $"/api/documents/{folderId}/children",
            fileName: "report.txt",
            bytes: "hello"u8.ToArray(),
            trace: (phase, _) => phases.Add(phase),
            uploadsHref: $"/api/documents/{folderId}/uploads");

        Assert.Equal(documentId, uploaded.Id);
        Assert.Equal("report", uploaded.Row?.Name);
        Assert.Equal(
            [
                $"POST /api/documents/{folderId}/uploads",
                "PUT /storage/object-1",
                $"PUT /api/documents/{documentId}/versions/{versionId}",
            ],
            server.Requests.Select(r => $"{r.Method} {r.Path}"));
        Assert.Contains("\"fileExtension\":\".txt\"", server.Requests[0].Body, StringComparison.Ordinal);
        Assert.Equal(["upload_start", "storage_put", "finalize"], phases);
    }
}
