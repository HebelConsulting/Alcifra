using System.Formats.Asn1;
using System.Security.Cryptography.X509Certificates;

namespace Alcifra.Presentation;

/// <summary>
/// Every e-mail address a certificate asserts in its subject alternative name, and the effective address strict
/// binding reads (ADR 1292).
/// </summary>
/// <remarks>
/// <para>
/// <c>X509SubjectAlternativeNameExtension</c> exposes only DNS names and IP addresses, and
/// <c>GetNameInfo(X509NameType.EmailName)</c> returns a single address — the FIRST <c>rfc822Name</c>, or the
/// subject's deprecated <c>emailAddress</c> attribute when the SAN carries none. A certificate may assert
/// several addresses (a holder reachable at more than one address), and strict binding (ADR 0971) accepts the
/// certificate where ANY of them is the account's address or a confirmed identity alias. So the SAN is decoded
/// here rather than asking the framework for "the" address.
/// </para>
/// <para>
/// The subject's <c>emailAddress</c> attribute stays the fallback when the SAN asserts no address — the one
/// reading <c>GetNameInfo</c> has always given such certificates. A malformed SAN asserts nothing and falls
/// back too: a value half-parsed out of a broken extension must not decide binding.
/// </para>
/// </remarks>
public static class CertificateEmailAddresses
{
    // rfc822Name [1] IA5String — IMPLICIT context-specific, primitive.
    private static readonly Asn1Tag Rfc822Name = new(TagClass.ContextSpecific, 1);

    /// <summary>The distinct addresses the certificate asserts, in the order they appear.</summary>
    /// <remarks>All <c>rfc822Name</c> entries of the SAN; the subject fallback is used only when the SAN carries none.</remarks>
    public static IReadOnlyList<string> Of(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);

        if (InSan(certificate) is { Count: > 0 } fromSan)
        {
            return fromSan;
        }

        return certificate.GetNameInfo(X509NameType.EmailName, forIssuer: false) is { Length: > 0 } fallback
            ? [fallback.Trim()]
            : [];
    }

    /// <summary>
    /// Only the addresses in <c>rfc822Name</c> SAN entries, in order; empty when the SAN names no address. A
    /// malformed SAN yields an empty list, never a partial reading.
    /// </summary>
    public static IReadOnlyList<string> FromSan(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return InSan(certificate) ?? [];
    }

    private static List<string>? InSan(X509Certificate2 certificate)
    {
        foreach (var extension in certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>())
        {
            if (ReadSanAddresses(extension.RawData) is { Count: > 0 } fromSan)
            {
                return fromSan;
            }
        }

        return null;
    }

    private static List<string>? ReadSanAddresses(byte[] rawData)
    {
        try
        {
            var reader = new AsnReader(rawData, AsnEncodingRules.DER);
            var names = reader.ReadSequence();
            var addresses = new List<string>();
            while (names.HasData)
            {
                if (names.PeekTag() == Rfc822Name)
                {
                    var address = names.ReadCharacterString(UniversalTagNumber.IA5String, Rfc822Name).Trim();
                    if (address.Length > 0 && !addresses.Contains(address, StringComparer.OrdinalIgnoreCase))
                    {
                        addresses.Add(address);
                    }
                }
                else
                {
                    names.ReadEncodedValue();
                }
            }

            reader.ThrowIfNotEmpty();
            return addresses;
        }
        catch (AsnContentException)
        {
            return null;
        }
    }
}
