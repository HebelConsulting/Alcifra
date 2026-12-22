using Alcifra.ApiClient.Offline;

namespace Alcifra.HardwareKeys;

/// <summary>
/// Connects the hardware-key card openers and PIN-prompt state to the shared offline envelope opener (ADR 1246).
/// The shared client library may not reference the PKCS#11 package, so each host (desktop, CLI) installs these
/// seams once before opening archives or sealed stores.
/// </summary>
public static class CardKeyHost
{
    /// <summary>Installs the card's envelope openers, seen certificates and prompt state on <see cref="EnvelopeOpener"/>.</summary>
    public static void Install()
    {
        EnvelopeOpener.CardOpenNamed = CardEnvelopeOpener.TryOpenNamed;
        EnvelopeOpener.CardOpenRaw = CardEnvelopeOpener.TryOpenRawAsync;
        EnvelopeOpener.CardOpenContentKey = CardEnvelopeOpener.TryOpenContentKeyAsync;
        EnvelopeOpener.CardCertificatesSeen = () => CardEnvelopeOpener.LastSeen;
        EnvelopeOpener.PromptDeclined = () => CardSession.HasDeclined;
        EnvelopeOpener.CardMissingReason = CardEnvelopeOpener.WhatIsMissing;
    }
}
