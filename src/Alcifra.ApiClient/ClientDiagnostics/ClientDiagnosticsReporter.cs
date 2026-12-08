using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Alcifra.Presentation;
using Microsoft.Extensions.Logging;

namespace Alcifra.ApiClient.ClientDiagnostics;

/// <summary>
/// Sends a client's rolling log when — and only as much as — the server asks for (#2684, ADR 1146): it reads the
/// <c>client-diagnostics</c> rel from whoami (following rels only, ADR 0543), uploads the buffered entries at or above
/// the effective level in gzipped batches, and stops at the first sign the door is closed (rel absent, a 403, the
/// per-user cap). The person's local silence switch is honoured unless the administrator forced a level.
/// </summary>
/// <remarks>
/// One implementation for every client host (the phone and the desktop), so a fix reaches both: what differs per
/// host — the buffer's source, the stored preferences, the version and OS strings, the kind the server records — is a
/// constructor argument or an implementation, never a copy.
/// </remarks>
public sealed class ClientDiagnosticsReporter(
    ApiCore core,
    ClientDiagnosticsBuffer buffer,
    IClientDiagnosticsPreferences preferences,
    string clientKind,
    Func<string> clientVersion,
    Func<string> operatingSystem,
    ILogger<ClientDiagnosticsReporter> logger)
{
    private readonly SemaphoreSlim _busy = new(1, 1);

    /// <summary>The notice redraws: the policy or the silence switch changed.</summary>
    public event Action? Changed;

    public ClientDiagnosticsPolicy Policy { get; private set; } = ClientDiagnosticsPolicy.Disabled;

    public bool OptedOut
    {
        get => preferences.OptedOut;
        set
        {
            preferences.OptedOut = value;
            Changed?.Invoke();
        }
    }

    /// <summary>Whether anything would be sent right now: the server asked, and the person has not silenced it (or may not).</summary>
    public bool Sending => Policy.Enabled && (!OptedOut || Policy.Forced);

    /// <summary>One round: read the policy, then upload what it asks for. Safe to call on a timer; one round at a time.</summary>
    public async Task RefreshAndUploadAsync(CancellationToken cancellationToken = default)
    {
        if (!await _busy.WaitAsync(0, cancellationToken))
        {
            return;
        }

        try
        {
            await ReadPolicyAsync(cancellationToken);
            if (Sending)
            {
                await UploadAsync(cancellationToken);
            }

            Changed?.Invoke();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            // Unreachable or a garbled answer: nothing to send this round, and the buffer keeps what it has.
            logger.LogDebug(e, "Client diagnostics: the policy could not be read this round");
        }
        finally
        {
            _busy.Release();
        }
    }

    private async Task ReadPolicyAsync(CancellationToken cancellationToken)
    {
        var whoami = await GetAsync(await core.RootHrefAsync("whoami", cancellationToken), cancellationToken);
        if (Href(whoami, WireNames.ClientDiagnosticsRel) is not { } infoHref)
        {
            Policy = ClientDiagnosticsPolicy.Disabled;
            return;
        }

        var info = await GetAsync(infoHref, cancellationToken);
        var level = info.TryGetProperty("level", out var l) && l.TryGetInt32(out var li) ? (ClientDiagnosticLevel)li : ClientDiagnosticLevel.Off;
        var forced = info.TryGetProperty("forced", out var f) && f.ValueKind == JsonValueKind.True;
        var maySilence = !info.TryGetProperty("maySilence", out var ms) || ms.ValueKind == JsonValueKind.True;
        var maxEntries = info.TryGetProperty("maxEntriesPerRequest", out var me) && me.TryGetInt32(out var mei)
            ? mei : ClientDiagnosticsLimits.MaxEntriesPerRequest;
        var maxBytes = info.TryGetProperty("maxRequestBytes", out var mb) && mb.TryGetInt32(out var mbi)
            ? mbi : ClientDiagnosticsLimits.MaxRequestBytes;
        Policy = level != ClientDiagnosticLevel.Off && Href(info, "entries") is { } uploadHref
            ? new ClientDiagnosticsPolicy(level, forced, maySilence, maxEntries, maxBytes, uploadHref)
            : ClientDiagnosticsPolicy.Disabled;
    }

    private async Task UploadAsync(CancellationToken cancellationToken)
    {
        var eligible = buffer.AtOrAbove(Policy.Level);
        var offset = 0;
        while (offset < eligible.Count)
        {
            var batch = new List<ClientDiagnosticEntry>();
            var estimated = 0;
            while (offset < eligible.Count && batch.Count < Policy.MaxEntriesPerRequest)
            {
                var entry = eligible[offset];
                estimated += entry.Message.Length + (entry.Exception?.Length ?? 0) + 200;
                if (estimated > Policy.MaxRequestBytes && batch.Count > 0)
                {
                    break;
                }

                batch.Add(entry);
                offset++;
            }

            var payload = new { entries = batch.Select(e => e.ToWire(clientKind, clientVersion(), preferences.InstanceId)).ToArray() };
            using var request = new HttpRequestMessage(HttpMethod.Post, Policy.UploadHref)
            {
                Content = Gzip(payload),
            };
            AddClientHeaders(request);
            using var response = await core.Http.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Conflict)
            {
                // The door closed under us (level turned off, override off, or the per-user cap): stop sending and do
                // not lose the entries — the next policy read decides.
                logger.LogDebug("Client diagnostics: the server refused the upload ({Status}); it stays buffered",
                    (int)response.StatusCode);
                return;
            }

            response.EnsureSuccessStatusCode();
            buffer.Remove(batch);
        }
    }

    private async Task<JsonElement> GetAsync(string href, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, href);
        AddClientHeaders(request);
        using var response = await core.Http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
    }

    // The headers the server records presence from (#2684): on every request this reporter makes, so whoami — the
    // one call every client makes — already names the build and the OS.
    private void AddClientHeaders(HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation(WireNames.ClientKindHeader, clientKind);
        request.Headers.TryAddWithoutValidation(WireNames.ClientVersionHeader, clientVersion());
        request.Headers.TryAddWithoutValidation(WireNames.ClientOperatingSystemHeader, operatingSystem());
        request.Headers.TryAddWithoutValidation(WireNames.ClientInstanceHeader, preferences.InstanceId.ToString());
    }

    private static ByteArrayContent Gzip(object payload)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionMode.Compress, leaveOpen: true))
        {
            gzip.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, WebJson)));
        }

        var content = new ByteArrayContent(buffer.ToArray());
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        content.Headers.ContentEncoding.Add("gzip");
        return content;
    }

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static string? Href(JsonElement resource, string rel)
    {
        if (!resource.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var link in links.EnumerateArray())
        {
            if (link.TryGetProperty("rel", out var r) && r.GetString() == rel)
            {
                return link.GetProperty("href").GetString();
            }
        }

        return null;
    }
}
