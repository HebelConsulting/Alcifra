using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Alcifra.Api.CalDav;
using Alcifra.Api.Concurrency;
using Alcifra.Api.Errors.Exceptions.PushRegistrations;
using Alcifra.Api.Hypermedia;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Notifications;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Controllers;

/// <summary>
/// A user's phones, registered for push (AlcifraMobile #20, slice B; owner decisions 2026-10-12). A device posts
/// its UnifiedPush endpoint and Web Push keys after signing in, refreshes them with <c>If-Match</c>, and removes its
/// registration on sign-out. The collection also tells the phone what it needs to set up: the server's public Web
/// Push key and the address of the installation's push server, for the distributor app.
/// </summary>
/// <remarks>
/// Only a signed-in USER registers a phone; a row is visible and changeable only to its owner. The registration is
/// concurrency-tracked (owner: one user may have several clients), so PUT and DELETE require the tag of the row the
/// device read (428 without, 412 when stale; ADR 0878).
/// </remarks>
[ApiController]
[ApiVersion("1.0")]
[Authorize]
[Route("api/push-registrations")]
public sealed class PushRegistrationsController : ControllerBase
{

    private readonly AlcifraDbContext _dbContext;
    private readonly ICurrentUserAccessor _currentUser;
    private readonly ICurrentTenantAccessor _currentTenant;
    private readonly PhonePushRegistrationVerbs _registrations;
    private readonly DavPushConfiguration _webPush;
    private readonly PhonePushOptions _options;
    private readonly Notifications.ApnsOptions _apns;
    private readonly IAuditRecorder _audit;
    private readonly bool _development;

    public PushRegistrationsController(
        AlcifraDbContext dbContext,
        ICurrentUserAccessor currentUser,
        ICurrentTenantAccessor currentTenant,
        PhonePushRegistrationVerbs registrations,
        DavPushConfiguration webPush,
        IOptions<PhonePushOptions> options,
        IOptions<Notifications.ApnsOptions> apns,
        IAuditRecorder audit,
        IHostEnvironment environment)
    {
        _development = environment.IsDevelopment();
        (_dbContext, _currentUser, _currentTenant, _registrations, _webPush, _audit) = (dbContext, currentUser, currentTenant, registrations, webPush, audit);
        _options = options.Value;
        _apns = apns.Value;
    }

    public sealed class RegistrationRequest
    {
        public string App { get; set; } = string.Empty;
        public string DeviceLabel { get; set; } = string.Empty;
        public string Endpoint { get; set; } = string.Empty;
        public string P256dh { get; set; } = string.Empty;
        public string Auth { get; set; } = string.Empty;

        /// <summary><c>webpush</c> (the default, what every app sent before APNs) or <c>apns</c> (iOS, core #1805).</summary>
        public string Transport { get; set; } = PushTransports.WebPush;

        /// <summary>For APNs: <c>sandbox</c> (a development build) or <c>production</c> (TestFlight, the App Store).</summary>
        public string? ApnsEnvironment { get; set; }
    }

    public sealed class RegistrationResource : HypermediaResource
    {
        public Guid Id { get; set; }
        public string App { get; set; } = string.Empty;
        public string DeviceLabel { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset LastRegisteredAt { get; set; }
    }

    public sealed class RegistrationsResource : HypermediaResource
    {
        public List<RegistrationResource> Registrations { get; set; } = [];

        /// <summary>The server's public Web Push (VAPID) key, which the distributor needs; null when push is off.</summary>
        public string? VapidPublicKey { get; set; }

        /// <summary>The installation's push server, for the distributor app's settings; null when none is set.</summary>
        public string? PushServer { get; set; }

        /// <summary>Whether the installation sends through APNs, so an iPhone registers its device token (core #1805).</summary>
        public bool ApnsAvailable { get; set; }
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        if (_currentUser.UserId is not { } userId)
        {
            return Forbid();
        }

        var rows = await _dbContext.PhonePushRegistrations.Where(r => r.UserId == userId)
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).ToListAsync(cancellationToken);
        // The push server the offer names (owner decision 2026-12-05, #2615): the tenant's own, else the platform
        // default, else the installation's deployment config (the kiosk's bottom default); none at every level offers none.
        var tenantOverride = _currentTenant.TenantId is { } tenantId
            ? await _dbContext.Tenants.Where(t => t.Id == tenantId).Select(t => t.PushServerUrl).SingleOrDefaultAsync(cancellationToken)
            : null;
        var platformDefault = await _dbContext.PlatformSettings
            .Where(s => s.Key == Alcifra.Domain.Settings.PlatformSetting.PushServerKey)
            .Select(s => s.Value).SingleOrDefaultAsync(cancellationToken);
        return Ok(new RegistrationsResource
        {
            Registrations = [.. rows.Select(Resource)],
            VapidPublicKey = _webPush.IsEnabled ? _webPush.VapidPublicKey : null,
            PushServer = PhonePushOptions.Resolve(tenantOverride, platformDefault, _options.ServerUrl),
            ApnsAvailable = _apns.IsConfigured,
            // One rel for the collection: GET lists, POST to the same address registers (ADR 0719).
            Links = [new Link("self", Url.Action(nameof(List))!, "GET")],
        });
    }

    [HttpHead]
    public IActionResult ListHead() => _currentUser.UserId is null ? Forbid() : NoContent();

    /// <summary>
    /// Registers this device. A device registering again with an address it already registered gets its row back
    /// unchanged, with its tag, and refreshes it with PUT; an address registered to ANOTHER user is refused, or
    /// anyone who learned a device's address could aim their own notifications at it.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Register([FromBody] RegistrationRequest request, CancellationToken cancellationToken)
    {
        if (_currentUser.UserId is not { } userId || _currentTenant.TenantId is not { } tenantId)
        {
            return Forbid();
        }

        Validate(request, requireApp: true, _development, _apns.IsConfigured);
        if (await _dbContext.PhonePushRegistrations.FirstOrDefaultAsync(r => r.Endpoint == request.Endpoint, cancellationToken) is { } existing)
        {
            if (existing.UserId != userId)
            {
                throw new PushEndpointTakenException();
            }

            _registrations.EmitETag(Response, existing);
            return Ok(Resource(existing));
        }

        var now = DateTimeOffset.UtcNow;
        var registration = new PhonePushRegistration
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            App = request.App.Trim(),
            DeviceLabel = request.DeviceLabel.Trim(),
            Transport = request.Transport,
            Endpoint = request.Endpoint,
            P256dh = IsApns(request) ? null : request.P256dh,
            Auth = IsApns(request) ? null : request.Auth,
            ApnsEnvironment = IsApns(request) ? request.ApnsEnvironment : null,
            CreatedAt = now,
            LastRegisteredAt = now,
        };
        _dbContext.PhonePushRegistrations.Add(registration);
        await _registrations.MutateAsync(Request, registration, () => Task.CompletedTask,
            afterCommit: () => _audit.RecordAsync(AuditActions.PushDeviceRegistered, "PushRegistration", registration.Id, registration.DeviceLabel, registration.App, cancellationToken: cancellationToken),
            touchEntity: false, cancellationToken: cancellationToken);
        _registrations.EmitETag(Response, registration);
        return CreatedAtAction(nameof(Get), new { id = registration.Id }, Resource(registration));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        var registration = await MineAsync(id, cancellationToken);
        _registrations.EmitETag(Response, registration);
        return Ok(Resource(registration));
    }

    [HttpHead("{id:guid}")]
    public async Task<IActionResult> GetHead(Guid id, CancellationToken cancellationToken)
    {
        _registrations.EmitETag(Response, await MineAsync(id, cancellationToken));
        return NoContent();
    }

    /// <summary>Refreshes the device's keys, address and label (a distributor may hand out new ones), with If-Match.</summary>
    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Refresh(Guid id, [FromBody] RegistrationRequest request, CancellationToken cancellationToken)
    {
        _registrations.RequireIfMatch(Request);
        var registration = await MineAsync(id, cancellationToken);
        Validate(request, requireApp: false, _development, _apns.IsConfigured);
        if (request.Transport != registration.Transport)
        {
            throw new InvalidPushRegistrationException();   // a device that changes transport registers anew
        }

        if (request.Endpoint != registration.Endpoint
            && await _dbContext.PhonePushRegistrations.AnyAsync(r => r.Endpoint == request.Endpoint && r.Id != id, cancellationToken))
        {
            throw new PushEndpointTakenException();
        }

        await _registrations.MutateAsync(Request, registration, () =>
        {
            registration.DeviceLabel = request.DeviceLabel.Trim();
            registration.Endpoint = request.Endpoint;
            registration.P256dh = IsApns(request) ? null : request.P256dh;
            registration.Auth = IsApns(request) ? null : request.Auth;
            registration.ApnsEnvironment = IsApns(request) ? request.ApnsEnvironment : null;
            registration.LastRegisteredAt = DateTimeOffset.UtcNow;
            return Task.CompletedTask;
        },
        afterCommit: () => _audit.RecordAsync(AuditActions.PushDeviceUpdated, "PushRegistration", registration.Id, registration.DeviceLabel, registration.App, cancellationToken: cancellationToken),
        cancellationToken: cancellationToken);
        _registrations.EmitETag(Response, registration);
        return Ok(Resource(registration));
    }

    /// <summary>Removes the device's registration (sign-out, a deleted profile), with If-Match.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Unregister(Guid id, CancellationToken cancellationToken)
    {
        _registrations.RequireIfMatch(Request);
        var registration = await MineAsync(id, cancellationToken);
        await _registrations.MutateAsync(Request, registration, () =>
        {
            _dbContext.PhonePushRegistrations.Remove(registration);
            return Task.CompletedTask;
        },
        afterCommit: () => _audit.RecordAsync(AuditActions.PushDeviceRemoved, "PushRegistration", registration.Id, registration.DeviceLabel, registration.App, cancellationToken: cancellationToken),
        touchEntity: false, cancellationToken: cancellationToken);
        return NoContent();
    }

    // The caller's own row, or 404: another user's registration is not even acknowledged to exist.
    private async Task<PhonePushRegistration> MineAsync(Guid id, CancellationToken cancellationToken) =>
        _currentUser.UserId is { } userId
        && await _dbContext.PhonePushRegistrations.FirstOrDefaultAsync(r => r.Id == id && r.UserId == userId, cancellationToken) is { } registration
            ? registration
            : throw new PushRegistrationNotFoundException();

    private static bool IsApns(RegistrationRequest request) => request.Transport == PushTransports.Apns;

    private static void Validate(RegistrationRequest request, bool requireApp, bool development, bool apnsConfigured)
    {
        if (!PushRegistrationRules.IsValid(request, requireApp, development, apnsConfigured))
        {
            throw new InvalidPushRegistrationException();
        }
    }

    private RegistrationResource Resource(PhonePushRegistration r) => new()
    {
        Id = r.Id,
        App = r.App,
        DeviceLabel = r.DeviceLabel,
        CreatedAt = r.CreatedAt,
        LastRegisteredAt = r.LastRegisteredAt,
        // One rel per resource, the method says which action (ADR 0719): GET reads it, PUT refreshes, DELETE removes.
        Links = [new Link("self", Url.Action(nameof(Get), new { id = r.Id })!, "GET")],
    };
}

/// <summary>The installation's push settings for phones (AlcifraMobile #20).</summary>
public sealed class PhonePushOptions
{
    public const string SectionName = "PhonePush";

    /// <summary>The address of the installation's UnifiedPush server, which the phone's distributor app connects to.</summary>
    public string? ServerUrl { get; set; }

    /// <summary>The offer's server, by precedence (owner decision 2026-12-05, #2615): the tenant's override, else the
    /// platform default, else the deployment config; the first non-empty wins, and none offers no push server.</summary>
    public static string? Resolve(string? tenantOverride, string? platformDefault, string? configured) =>
        new[] { tenantOverride, platformDefault, configured }.FirstOrDefault(url => !string.IsNullOrWhiteSpace(url));

    /// <summary>What a push-server setting may carry: an absolute http or https address (#2615). One rule for the
    /// installation's default and a tenant's override (#2619), whichever surface is written.</summary>
    public static bool IsAbsoluteHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
}
