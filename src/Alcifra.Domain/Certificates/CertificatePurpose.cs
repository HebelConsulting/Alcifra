namespace Alcifra.Domain.Certificates;

/// <summary>
/// What an enrolled certificate is for. Reader certificates receive envelopes; offline-signing certificates sign
/// write-back batches and never receive one. The pair is deliberately separate: key separation forbids one key doing
/// both (ADR 1230).
/// </summary>
public enum CertificatePurpose
{
    /// <summary>An envelope recipient (the original, and the default for every existing certificate).</summary>
    Reader = 0,

    /// <summary>A device-bound key signing offline write-back batches (ADR 1230).</summary>
    OfflineSigning = 1,
}

/// <summary>The wire and Certificate-document field spelling of <see cref="CertificatePurpose"/>.</summary>
public static class CertificatePurposes
{
    public const string Reader = "reader";
    public const string OfflineSigning = "offlineSigning";

    /// <summary>
    /// Parses the name; null or empty is <see cref="CertificatePurpose.Reader"/> for every certificate enrolled before
    /// the purpose existed.
    /// </summary>
    public static bool TryParse(string? value, out CertificatePurpose purpose)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || string.Equals(text, Reader, StringComparison.OrdinalIgnoreCase))
        {
            purpose = CertificatePurpose.Reader;
            return true;
        }

        if (string.Equals(text, OfflineSigning, StringComparison.OrdinalIgnoreCase))
        {
            purpose = CertificatePurpose.OfflineSigning;
            return true;
        }

        purpose = CertificatePurpose.Reader;
        return false;
    }

    public static string Name(CertificatePurpose purpose) => purpose switch
    {
        CertificatePurpose.OfflineSigning => OfflineSigning,
        _ => Reader,
    };
}
