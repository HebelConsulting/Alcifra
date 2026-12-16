namespace Alcifra.Api.Android;

/// <summary>
/// The Android app that claims this installation's <c>/go/{id}</c> links (#1711): its package name and release
/// signing certificate fingerprints, published at <c>/.well-known/assetlinks.json</c>. Empty by default, so an
/// installation claims nothing until its operator configures the app.
/// </summary>
public sealed class AndroidAppLinksOptions
{
    public const string SectionName = "AndroidAppLinks";

    /// <summary>The Android package name (for example <c>com.alcifra.mobile</c>).</summary>
    public string PackageName { get; set; } = string.Empty;

    /// <summary>The SHA-256 fingerprints of the certificates that sign the published app's releases.</summary>
    public string[] CertificateFingerprints { get; set; } = [];
}
