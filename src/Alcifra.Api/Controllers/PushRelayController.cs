using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Alcifra.Api.Notifications;

namespace Alcifra.Api.Controllers;

/// <summary>
/// The vendor push relay's door (owner decision 2026-12-05, core #2616): an installation running the official app posts
/// its id-only iPhone/iPad push here instead of calling Apple with a key it cannot lawfully hold. Thin by design — the
/// work (credential, rate, forward, logging) is <see cref="PushRelay"/>.
/// </summary>
/// <remarks>
/// Not a user endpoint: the caller is another installation, authenticated by the relay credential it was issued (checked
/// in the service, in constant time). Off unless the relay is enabled, and its answers carry Apple's status so the
/// calling installation acts exactly as the direct path would (a gone token is unregistered there).
/// </remarks>
[ApiController]
[ApiVersion("1.0")]
[Route("api/push-relay")]
[AllowAnonymous]
public class PushRelayController(PushRelay relay) : ControllerBase
{
    public sealed class ForwardRequest
    {
        /// <summary>The installation's id, as the relay knows it (its credential was issued to it).</summary>
        public string? Installation { get; set; }

        /// <summary>The registered device token.</summary>
        public string? DeviceToken { get; set; }

        /// <summary><c>sandbox</c> or <c>production</c>: the token's own environment (core ADR 0951).</summary>
        public string? Environment { get; set; }

        /// <summary>The app's bundle id.</summary>
        public string? Topic { get; set; }

        /// <summary>The id-only payload the installation built; forwarded verbatim.</summary>
        public string? Payload { get; set; }
    }

    [HttpPost]
    public async Task<IActionResult> Forward([FromBody] ForwardRequest body, CancellationToken cancellationToken)
    {
        var credential = Request.Headers.Authorization.ToString() is { } header && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header["Bearer ".Length..].Trim()
            : null;
        var (status, reason) = await relay.ForwardAsync(
            body.Installation, credential,
            new PushRelayRequest(body.DeviceToken, body.Environment, body.Topic, body.Payload), cancellationToken);
        return status switch
        {
            200 => Ok(),
            404 => NotFound(),
            _ => StatusCode(status, new { reason }),
        };
    }

    // Every GET has a companion HEAD (the API's rule); a POST-only door still answers a HEAD about itself: the relay is
    // there when it is enabled, whoever asks (nothing of an installation is disclosed).
    [HttpHead]
    public IActionResult Probe() => Ok();
}
