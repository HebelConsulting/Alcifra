namespace Alcifra.Infrastructure.Modules;

/// <summary>
/// The installation cannot say which certificates a person is addressed by: a module declares reader certificates but
/// is not active for the tenant (its licence lapsed or was never filed), or it failed when asked.
/// </summary>
/// <remarks>
/// Deliberately NOT an empty answer, and never a fall-through to the core's registry (ADR 0859): a module that has not
/// said "this reader has none" has said nothing, and answering from a weaker source would let a certificate the module
/// revoked go on receiving content — the union ADR 0842 forbids. Raised from the module facade's per-person certificate
/// answer so that a module asks the same question <c>/me</c> asks (core #2767).
/// </remarks>
public sealed class ModuleReaderCertificatesUnavailableException(ReaderCertificateOutcome outcome)
    : InvalidOperationException(outcome switch
    {
        ReaderCertificateOutcome.LicenceLapsed =>
            "No module that answers reader certificates is active for this tenant, so nothing can be sealed to anyone "
            + "until its licence is filed.",
        _ => "The module that answers reader certificates failed when asked, so nothing can be sealed right now.",
    })
{
    /// <summary>Why the answer is unobtainable: <see cref="ReaderCertificateOutcome.LicenceLapsed"/> or
    /// <see cref="ReaderCertificateOutcome.AskFailed"/>.</summary>
    public ReaderCertificateOutcome Outcome { get; } = outcome;
}
