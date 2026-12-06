using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Errors.Exceptions.Concurrency;
using Alcifra.Api.Errors.Exceptions.PlatformSettings;
using Alcifra.Api.Errors.Exceptions.PushRegistrations;
using Alcifra.Api.Hypermedia;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Settings;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Controllers;

/// <summary>
/// The installation's platform-wide settings (owner decision 2026-12-05, core #2615): a PLATFORM administrator's surface,
/// like the attestation roots and with no client UI of its own — <c>alcifra</c> follows the rels (ADR 0871). Today one
/// value, the default phone push server, which the push offer reads after a tenant's own override; the administration
/// surfaces are #2619.
/// </summary>
/// <remarks>
/// Concurrency-tracked like every editable row (ADR 0878): the ETag goes out and If-Match is required to change an
/// existing value (428 without, 412 on a stale one); the first set creates the row and needs no precondition. An empty
/// value clears the setting — the deployment config then answers, as before.
/// </remarks>
[ApiController]
[ApiVersion("1.0")]
[Route("api/platform-settings")]
[Authorize]
public class PlatformSettingsController(
    AlcifraDbContext dbContext,
    ICurrentPlatformAdministratorAccessor platformAdministrator,
    IAuditRecorder audit) : ControllerBase
{
    private const string Self = "/api/platform-settings";

    public class SettingsResource : HypermediaResource
    {
        /// <summary>The installation's default phone push server, or null when unset (the deployment config answers).</summary>
        public string? PushServer { get; set; }

        /// <summary>The set's tag, for the next change's If-Match; null when unset (a first set needs none).</summary>
        public string? PushServerETag { get; set; }
    }

    public class PushServerRequest
    {
        /// <summary>An absolute http(s) address; empty clears the setting.</summary>
        public string? Value { get; set; }
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        RequirePlatformAdministrator();
        var pushServer = await dbContext.PlatformSettings.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Key == PlatformSetting.PushServerKey, cancellationToken);
        return Ok(new SettingsResource
        {
            // A row holding the empty string IS "unset" (a clear writes ""): answering null for both keeps one state
            // for one meaning, and mirrors the tenant resource, whose effective value resolves the same way (#2619).
            PushServer = string.IsNullOrEmpty(pushServer?.Value) ? null : pushServer.Value,
            PushServerETag = pushServer is null ? null : $"\"{pushServer.ConcurrencyToken}\"",
            Links = [new Link("self", Self, "GET"), new Link("push-server", $"{Self}/push-server", "PUT")],
        });
    }

    // Standing convention: every GET action gets a companion HEAD action of its own.
    [HttpHead]
    public IActionResult ListHead()
    {
        RequirePlatformAdministrator();
        return NoContent();
    }

    [HttpPut("push-server")]
    public async Task<IActionResult> PutPushServer([FromBody] PushServerRequest request, CancellationToken cancellationToken)
    {
        RequirePlatformAdministrator();
        var value = request.Value?.Trim();
        if (value is { Length: > 0 } && !PhonePushOptions.IsAbsoluteHttpUrl(value))
        {
            // Refused at the write: the phone must reach it, and the app checks a distributor's endpoint against it — a
            // hostname nobody can resolve would be refused on every phone with no one to ask why.
            throw new PushServerAddressInvalidException();
        }

        var setting = await dbContext.PlatformSettings.SingleOrDefaultAsync(s => s.Key == PlatformSetting.PushServerKey, cancellationToken);
        if (setting is null)
        {
            if (value is not { Length: > 0 })
            {
                return NoContent();   // clearing what was never set is a no-op, not a row with an empty value
            }

            setting = new PlatformSetting { Id = Guid.NewGuid(), Key = PlatformSetting.PushServerKey, Value = value, UpdatedAt = DateTimeOffset.UtcNow };
            dbContext.PlatformSettings.Add(setting);
        }
        else
        {
            var ifMatch = Request.Headers.IfMatch.ToString().Trim('"');
            if (!Guid.TryParse(ifMatch, out var expected))
            {
                throw new IfMatchRequiredException();
            }

            dbContext.Entry(setting).Property(s => s.ConcurrencyToken).OriginalValue = expected;
            (setting.Value, setting.UpdatedAt) = (value ?? string.Empty, DateTimeOffset.UtcNow);
        }

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw EtagMismatchException.ForPlatformSetting();
        }

        Response.Headers.ETag = $"\"{setting.ConcurrencyToken}\"";
        await audit.RecordAsync(AuditActions.PlatformSettingChanged, "PlatformSetting", setting.Id, PlatformSetting.PushServerKey,
            value is { Length: > 0 } ? "Push server set" : "Push server cleared", cancellationToken: cancellationToken);
        return NoContent();
    }

    private void RequirePlatformAdministrator()
    {
        if (platformAdministrator.PlatformAdministratorId is null)
        {
            throw new PlatformSettingsPlatformOnlyException();
        }
    }
}
