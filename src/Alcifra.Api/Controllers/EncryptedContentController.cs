using System.Text.Json;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Alcifra.Api.Encryption;
using Alcifra.Api.Http;
using Alcifra.Application.Abstractions;

namespace Alcifra.Api.Controllers;

/// <summary>
/// Serves an encrypted-at-rest object as plaintext against a time-limited token (ADR 0818) — the
/// core-served door that replaces a presigned S3 link where the bucket holds ciphertext. Anonymous by
/// design, exactly like the presigned URL it substitutes: the TOKEN is the authorization (issued only to
/// callers who already passed the resource's own gate), it expires, and it names one object. The bytes
/// come through the at-rest decorator, which is what does the decrypting.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/encrypted-content")]
[AllowAnonymous]
public class EncryptedContentController : ControllerBase
{
    private readonly IObjectStorageClient _storage;
    private readonly IDataProtectionProvider _dataProtection;
    private readonly ILogger<EncryptedContentController> _logger;

    public EncryptedContentController(
        IObjectStorageClient storage,
        IDataProtectionProvider dataProtection,
        ILogger<EncryptedContentController> logger)
    {
        _storage = storage;
        _dataProtection = dataProtection;
        _logger = logger;
    }

    [HttpGet]
    public async Task<IActionResult> Get([FromQuery(Name = "t")] string token, CancellationToken cancellationToken)
    {
        if (Unprotect(token) is not { } payload)
        {
            return NotFound(); // expired or forged — indistinguishable on purpose, like a dead presigned link
        }

        // Range-aware since #2902 option 2: an object stored in the chunked at-rest format is decrypted by the
        // storage seam a chunk at a time, so a player fetches only the bytes it seeks to; the legacy whole-object
        // format stays readable and is sliced after decrypting whole.
        Response.Headers.AcceptRanges = "bytes";
        if (!string.IsNullOrEmpty(Request.Headers.Range.ToString()))
        {
            var info = await _storage.GetObjectInfoAsync(payload.ObjectKey, cancellationToken);
            var range = ByteRange.Parse(Request.Headers.Range.ToString(), info.Size);
            if (range.Present && !range.Ok)
            {
                Response.Headers.ContentRange = ByteRange.Unsatisfiable(info.Size);
                return StatusCode(StatusCodes.Status416RangeNotSatisfiable);
            }

            if (range.Present)
            {
                var slice = await _storage.GetObjectRangeForClientAsync(
                    payload.ObjectKey, range.From, range.To, "the content link", cancellationToken);
                Response.StatusCode = StatusCodes.Status206PartialContent;
                Response.Headers.ContentRange = ByteRange.ContentRange(range.From, range.To, info.Size);
                return FileFor(payload, slice);
            }
        }

        var content = await _storage.GetObjectForClientAsync(payload.ObjectKey, "the content link", cancellationToken);
        return FileFor(payload, content);
    }

    [HttpHead]
    public async Task<IActionResult> Head([FromQuery(Name = "t")] string token, CancellationToken cancellationToken)
    {
        if (Unprotect(token) is not { } payload)
        {
            return NotFound();
        }

        Response.Headers.AcceptRanges = "bytes";
        var info = await _storage.GetObjectInfoAsync(payload.ObjectKey, cancellationToken);
        Response.ContentType = payload.ContentType ?? "application/octet-stream";
        if (!string.IsNullOrEmpty(Request.Headers.Range.ToString()))
        {
            var range = ByteRange.Parse(Request.Headers.Range.ToString(), info.Size);
            if (range.Present && !range.Ok)
            {
                Response.Headers.ContentRange = ByteRange.Unsatisfiable(info.Size);
                return StatusCode(StatusCodes.Status416RangeNotSatisfiable);
            }

            if (range.Present)
            {
                Response.Headers.ContentRange = ByteRange.ContentRange(range.From, range.To, info.Size);
                Response.ContentLength = range.To - range.From + 1;
                return StatusCode(StatusCodes.Status206PartialContent);
            }
        }

        Response.ContentLength = info.Size;
        return NoContent();
    }

    private IActionResult FileFor(EncryptedContentUrlIssuer.Token payload, Stream content)
    {
        var contentType = payload.ContentType ?? "application/octet-stream";
        if (!payload.Inline)
        {
            return File(content, contentType, payload.FileName ?? payload.ObjectKey.Split('/')[^1]);
        }

        Response.Headers.ContentDisposition = payload.FileName is { } inlineName
            ? $"inline; filename=\"{Uri.EscapeDataString(inlineName)}\""
            : "inline";
        return File(content, contentType);
    }

    private EncryptedContentUrlIssuer.Token? Unprotect(string token)
    {
        try
        {
            var protector = _dataProtection.CreateProtector(EncryptedContentUrlIssuer.Purpose).ToTimeLimitedDataProtector();
            return JsonSerializer.Deserialize<EncryptedContentUrlIssuer.Token>(protector.Unprotect(token));
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or JsonException)
        {
            _logger.LogDebug("Encrypted-content token refused: {Reason}.", exception.Message);
            return null;
        }
    }
}
