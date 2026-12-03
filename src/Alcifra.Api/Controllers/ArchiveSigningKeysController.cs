using System.Security.Cryptography.X509Certificates;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Alcifra.Api.Hypermedia;
using Alcifra.Api.OfflineArchives;

namespace Alcifra.Api.Controllers;

/// <summary>
/// The installation's public certificates that sign <c>.alcifra</c> archives (ADR 0961), newest first (the current
/// key, then every retired one, so old archives keep verifying). Published as a rel on <c>/api</c>
/// (<c>archiveSigningKeys</c>, owner 2026-12-03): a client caches them at sign-in, and an OPENED archive's cover then
/// verifies with no server in reach — which is the whole point of the signed cover.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/archive-signing-keys")]
[Authorize]
public class ArchiveSigningKeysController(ArchiveSigningKey signing) : ControllerBase
{
    public class ArchiveSigningKeysResource : HypermediaResource
    {
        /// <summary>The signing certificates as PEM, the current key first.</summary>
        public List<string> Certificates { get; set; } = [];
    }

    [HttpGet]
    public IActionResult Get()
    {
        var resource = new ArchiveSigningKeysResource
        {
            Certificates = [.. signing.History.Select(k => k.ExportCertificatePem())],
            Links = [new Link("self", "/api/archive-signing-keys", "GET")],
        };
        return Ok(resource);
    }

    [HttpHead]
    public IActionResult Head() => Ok();
}
