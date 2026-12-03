namespace Alcifra.Api.Certificates;

/// <summary>
/// What an enrolment says about where its private key lives (#385, core ADR 1128): <c>Hardware</c> is a key held in a
/// security chip, <c>Software</c> a key that can be exported from the device, and <c>Unspecified</c> what every client
/// older than the field says. Only Software is GATED: the tenant administrator decides whether software keys may exist
/// at all; an unspecified key cannot be judged, and is treated as it was before the field.
/// </summary>
public enum KeyProtection
{
    Unspecified,
    Hardware,
    Software,
}
