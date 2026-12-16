using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Alcifra.Api.Android;

/// <summary>
/// Android App Links verification for the installation's deep links (#1711): <c>/.well-known/assetlinks.json</c>,
/// anonymous by necessity — Android's verifier fetches it without credentials — and empty when the installation
/// has not configured an app, so nothing is claimed by default.
/// </summary>
[ApiController]
[AllowAnonymous]
public class AssetLinksController(IOptions<AndroidAppLinksOptions> options) : ControllerBase
{
    public const string Path = "/.well-known/assetlinks.json";

    public sealed class AssetLinkStatement
    {
        [JsonPropertyName("relation")]
        public string[] Relation { get; init; } = ["delegate_permission/common.handle_all_urls"];

        [JsonPropertyName("target")]
        public AssetLinkTarget Target { get; init; } = new();
    }

    public sealed class AssetLinkTarget
    {
        [JsonPropertyName("namespace")]
        public string Namespace { get; init; } = "android_app";

        [JsonPropertyName("package_name")]
        public string PackageName { get; init; } = string.Empty;

        [JsonPropertyName("sha256_cert_fingerprints")]
        public string[] Sha256CertFingerprints { get; init; } = [];
    }

    [HttpGet(Path)]
    [Produces("application/json")]
    public IActionResult Get()
    {
        Response.Headers.CacheControl = "public, max-age=3600";
        return new JsonResult(Statements());
    }

    // Standing convention: every GET action gets a companion HEAD action.
    [HttpHead(Path)]
    public IActionResult Head()
    {
        Response.Headers.CacheControl = "public, max-age=3600";
        return NoContent();
    }

    private IReadOnlyList<AssetLinkStatement> Statements()
    {
        var packageName = options.Value.PackageName.Trim();
        var fingerprints = options.Value.CertificateFingerprints
            .Select(fingerprint => fingerprint.Trim())
            .Where(fingerprint => fingerprint.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (packageName.Length == 0 || fingerprints.Length == 0)
        {
            return [];
        }

        return
        [
            new AssetLinkStatement
            {
                Target = new AssetLinkTarget
                {
                    PackageName = packageName,
                    Sha256CertFingerprints = fingerprints,
                },
            },
        ];
    }
}
