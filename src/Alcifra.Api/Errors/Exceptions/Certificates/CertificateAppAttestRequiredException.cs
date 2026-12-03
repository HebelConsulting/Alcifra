using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Certificates;

/// <summary>
/// The enrolment declares a SOFTWARE key but carries no App Attest proof (#385, core ADR 1129): an exportable phone key
/// is admitted only from our iOS app on genuine Apple hardware, and the proof of that must travel with it.
/// </summary>
public sealed class CertificateAppAttestRequiredException : CertificateException
{
    public CertificateAppAttestRequiredException()
        : base("CERTIFICATE_APP_ATTEST_REQUIRED", StatusCodes.Status403Forbidden,
            $"A software reader key is admitted only from the {Alcifra.Localization.Strings.ProductName} iOS app on genuine "
            + "Apple hardware, and this enrolment carries no App Attest proof. Request the app attest challenge and answer "
            + "it, or enrol a hardware-held key.")
    {
    }
}
