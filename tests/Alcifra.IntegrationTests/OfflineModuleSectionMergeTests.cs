using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient.Offline;

namespace Alcifra.IntegrationTests;

// Module-contributed sections in the phone's cache (#2646 slice 3): an offline export's named section is a complete
// snapshot per path prefix, so the newest complete one replaces the copy's; a failed one keeps the previous complete
// section stale but whole while the record names the failure; a prefix the export no longer declares is dropped.
public sealed class OfflineModuleSectionMergeTests
{
    private static readonly Guid Anchor = Guid.NewGuid();

    private static byte[] Export(string? moduleSections, params (string Path, string Text)[] files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Put(string path, string text)
            {
                using var stream = zip.CreateEntry(path).Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }

            Put("manifest.json", JsonSerializer.Serialize(new { formatVersion = 2, root = new { documentId = Anchor, name = "Repo" } }));
            Put("tree/documents.jsonl", JsonSerializer.Serialize(new { id = Anchor, name = "Repo" }));
            if (moduleSections is not null)
            {
                Put("tree/module-sections.jsonl", moduleSections);
            }

            foreach (var (path, text) in files)
            {
                Put(path, text);
            }
        }

        return buffer.ToArray();
    }

    private static string Row(string prefix, bool failed = false, string module = "messenger") =>
        JsonSerializer.Serialize(new
        {
            moduleId = module,
            pathPrefix = prefix,
            entries = 1,
            bytes = 3L,
            failed = failed ? "IOException" : null,
            @sealed = false,
        }) + "\n";

    private static async Task<ArchiveMerger> CopyAsync(string directory) =>
        await ArchiveMerger.OpenAsync(directory, "Offline copies", (_, bytes) => bytes, (_, bytes, _) => Task.FromResult(bytes));

    private static string Text(byte[]? bytes) => bytes is null ? string.Empty : Encoding.UTF8.GetString(bytes);

    [Fact]
    public async Task The_newest_complete_section_replaces_the_prefix_and_a_prefix_no_longer_declared_is_dropped()
    {
        var directory = Directory.CreateTempSubdirectory("module-sections-").FullName;
        try
        {
            var copy = await CopyAsync(directory);
            await copy.MergeAsync(new ZipArchiveStorage(Export(Row("messages/"), ("messages/one.jsonl", "one"))));
            copy.Flush();
            var kept = new DirectoryArchiveStorage(directory);
            Assert.Equal("one", Text(await kept.ReadAsync("messages/one.jsonl")));

            await copy.MergeAsync(new ZipArchiveStorage(Export(Row("messages/"), ("messages/two.jsonl", "two"))));
            copy.Flush();
            Assert.Null(await kept.ReadAsync("messages/one.jsonl"));
            Assert.Equal("two", Text(await kept.ReadAsync("messages/two.jsonl")));
            Assert.Equal(["messages/two.jsonl"], await kept.ListAsync("messages/"));

            await copy.MergeAsync(new ZipArchiveStorage(Export(moduleSections: null)));
            copy.Flush();
            Assert.Null(await kept.ReadAsync("messages/two.jsonl"));
            Assert.Null(await kept.ReadAsync("tree/module-sections.jsonl"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task A_failed_section_keeps_the_previous_complete_one_and_the_record_names_the_failure()
    {
        var directory = Directory.CreateTempSubdirectory("module-failure-").FullName;
        try
        {
            var copy = await CopyAsync(directory);
            await copy.MergeAsync(new ZipArchiveStorage(Export(Row("messages/"), ("messages/one.jsonl", "complete"))));
            copy.Flush();

            // The export records the section failed and may hold partial files: neither replaces the previous complete one.
            await copy.MergeAsync(new ZipArchiveStorage(Export(Row("messages/", failed: true), ("messages/partial.jsonl", "partial"))));
            copy.Flush();
            var kept = new DirectoryArchiveStorage(directory);
            Assert.Equal("complete", Text(await kept.ReadAsync("messages/one.jsonl")));
            Assert.Null(await kept.ReadAsync("messages/partial.jsonl"));
            var rows = Text(await kept.ReadAsync("tree/module-sections.jsonl")).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement).ToList();
            Assert.Contains(rows, r => r.GetProperty("failed").ValueKind == JsonValueKind.Null);
            Assert.Contains(rows, r => r.GetProperty("failed").GetString() == "IOException");

            // A module that fails to declare its sections leaves the previous sections of that module in place too.
            var declarationFailure = JsonSerializer.Serialize(new
            {
                moduleId = "messenger",
                pathPrefix = (string?)null,
                entries = 0,
                bytes = 0L,
                failed = "InvalidOperationException",
                @sealed = false,
            }) + "\n";
            await copy.MergeAsync(new ZipArchiveStorage(Export(declarationFailure)));
            copy.Flush();
            Assert.Equal("complete", Text(await kept.ReadAsync("messages/one.jsonl")));
            Assert.Contains("InvalidOperationException", Text(await kept.ReadAsync("tree/module-sections.jsonl")), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
