using System.Net.Http.Headers;
using System.Text;

namespace Alcifra.LoadTest;

/// <summary>
/// One simulated person on a WebDAV client — the archive mounted as a drive (ADR 1289). It does the same everyday
/// work as the other kinds where WebDAV has a counterpart: a PROPFIND listing of the repository root ("open
/// repository"), a GET of its own document ("open document"), and every fourth pass the edit-and-save cycle
/// (GET the document, modify its bytes, PUT it back — "upload"). There is no search through WebDAV.
/// </summary>
/// <remarks>
/// Everything is timed and nothing is asserted, as in the other users: a failure is recorded and the loop carries on.
/// Authentication is HTTP Basic with the account's app-specific WebDAV password (enrolled by
/// <see cref="BenchAccounts.EnrolWebDavAsync"/>). The account's own folder is fixed for the run, so its listing and
/// document stay small, exactly like the native and browser users' upload folders.
/// </remarks>
public sealed class WebDavUser : IDisposable
{
    private const string Kind = "webdav";
    private readonly HttpClient _http;
    private readonly string _repositoryPath;
    private readonly string _documentPath;
    private readonly ActionLog _log;
    private readonly Pacing _pacing;
    private readonly Random _think;
    private readonly int _user;
    private readonly bool _uploadOnly;

    /// <param name="repositoryPath">The URL-escaped WebDAV path of the benchmark repository (PROPFIND target).</param>
    /// <param name="documentPath">The URL-escaped WebDAV path of this account's own editable document.</param>
    public WebDavUser(
        string baseUrl, string email, string davPassword, string repositoryPath, string documentPath,
        ActionLog log, int user, Pacing pacing, bool uploadOnly = false)
    {
        (_repositoryPath, _documentPath, _log, _user, _pacing, _uploadOnly) =
            (repositoryPath, documentPath, log, user, pacing, uploadOnly);
        _think = new Random(user * 7919 + 17);
        _http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(100) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{email}:{davPassword}")));
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Alcifra-LoadTest-WebDAV/1.0");
    }

    private Task ThinkAsync(CancellationToken cancellationToken) =>
        Task.Delay(_pacing.Next(_think), cancellationToken);

    private Task<ActionSample> TimeAsync(string action, CancellationToken cancellationToken, Func<ActionTrace, Task> body) =>
        _log.TimeAsync(action, Kind, _user, async trace =>
        {
            var correlationId = $"{Kind}-{_user}-{Guid.NewGuid():N}";
            trace.CorrelationId = correlationId;
            _http.DefaultRequestHeaders.Remove("X-Correlation-ID");
            _http.DefaultRequestHeaders.Add("X-Correlation-ID", correlationId);
            await body(trace);
        }, cancellationToken);

    /// <summary>Proves the WebDAV password and path answer before the warm-up load begins.</summary>
    public async Task<bool> LoginAsync()
    {
        var sample = await _log.TimeAsync("login", Kind, _user, async trace =>
        {
            using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"),
                "/" + Alcifra.Presentation.WireNames.WebDavSegment + "/");
            request.Headers.TryAddWithoutValidation("Depth", "0");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            trace.Mark("propfind");
            await EnsureStatusAsync(response, [207], "WebDAV login PROPFIND", CancellationToken.None);
        });
        return !sample.Failed;
    }

    /// <summary>One pass of the WebDAV workload.</summary>
    public async Task IterateAsync(int iteration, CancellationToken cancellationToken, CancellationToken pauseToken)
    {
        if (!_uploadOnly)
        {
            await TimeAsync("open repository", cancellationToken, async trace =>
            {
                using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), _repositoryPath);
                request.Headers.TryAddWithoutValidation("Depth", "1");
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                trace.Mark("propfind");
                await EnsureStatusAsync(response, [207], "PROPFIND repository", cancellationToken);
                _ = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                trace.Mark("body");
            });

            await ThinkAsync(pauseToken);

            await TimeAsync("open document", cancellationToken, async trace =>
            {
                using var response = await _http.GetAsync(_documentPath, cancellationToken);
                trace.Mark("get");
                await EnsureStatusAsync(response, [200], "GET document", cancellationToken);
                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                trace.Mark("body");
                if (bytes.Length == 0)
                {
                    throw new InvalidOperationException("The WebDAV document GET returned an empty body.");
                }
            });

            await ThinkAsync(pauseToken);
        }

        if (_uploadOnly || iteration % 4 == 3)
        {
            await ThinkAsync(pauseToken);

            await TimeAsync("upload", cancellationToken, async trace =>
            {
                // Loading → modifying → uploading: download this account's document, change its bytes and PUT the
                // result back to the same path, exactly what an editor does over a mounted drive.
                using var load = await _http.GetAsync(_documentPath, cancellationToken);
                await EnsureStatusAsync(load, [200], "GET document before edit", cancellationToken);
                var loaded = await load.Content.ReadAsByteArrayAsync(cancellationToken);
                trace.Mark("load");

                var firstLine = Encoding.UTF8.GetString(loaded).Split('\n')[0];
                var modified = Encoding.UTF8.GetBytes(
                    $"{firstLine}\nedited {iteration} {DateTimeOffset.UtcNow:O} {Guid.NewGuid():N}\n");
                using var put = new HttpRequestMessage(HttpMethod.Put, _documentPath)
                {
                    Content = new ByteArrayContent(modified),
                };
                put.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
                using var response = await _http.SendAsync(put, cancellationToken);
                trace.Mark("put");
                await EnsureStatusAsync(response, [200, 201, 204], "PUT document", cancellationToken);
            });
        }

        await ThinkAsync(pauseToken);
    }

    private static async Task EnsureStatusAsync(
        HttpResponseMessage response, int[] accepted, string what, CancellationToken cancellationToken)
    {
        if (accepted.Contains((int)response.StatusCode))
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var detail = body.Replace('\n', ' ').Trim();
        if (detail.Length > 200)
        {
            detail = detail[..200];
        }

        throw new InvalidOperationException(
            $"{what} answered {(int)response.StatusCode} {response.ReasonPhrase}{(detail.Length > 0 ? $": {detail}" : string.Empty)}");
    }

    public void Dispose() => _http.Dispose();
}
