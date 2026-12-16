using System.Globalization;
using CAManagement.Pkcs11;
using CAManagement.Pkcs11.DataStructures;
using Alcifra.ApiClient;
using Alcifra.HardwareKeys;
using Alcifra.Localization;

namespace Alcifra.DesktopUiEndToEndTests;

// #2864: a card refusing the PIN's LENGTH (CKR_PIN_LEN_RANGE, D-TRUST Card 5.x with a transport PIN) is its own
// user-visible refusal, distinct from CKR_PIN_INCORRECT and CKR_PIN_LOCKED — and the harmless
// CKR_TOKEN_NOT_RECOGNIZED of libcvP11's virtual SoftSlot is skipped quietly so the log points at the real failure.
public sealed class CardPinFailureTests
{
    [Fact]
    public void The_three_pin_refusals_are_distinct_and_only_they_are_pin_refusals()
    {
        Assert.Equal(CardPinFailure.WrongLength, CardSession.PinFailureOf(new Pkcs11Exception(CK_RV.CKR_PIN_LEN_RANGE, "C_Login")));
        Assert.Equal(CardPinFailure.Incorrect, CardSession.PinFailureOf(new Pkcs11Exception(CK_RV.CKR_PIN_INCORRECT, "C_Login")));
        Assert.Equal(CardPinFailure.Blocked, CardSession.PinFailureOf(new Pkcs11Exception(CK_RV.CKR_PIN_LOCKED, "C_Login")));
        Assert.Null(CardSession.PinFailureOf(new Pkcs11Exception(CK_RV.CKR_TOKEN_NOT_RECOGNIZED, "C_OpenSession")));
        Assert.Null(CardSession.PinFailureOf(new Pkcs11Exception(CK_RV.CKR_GENERAL_ERROR, "C_Login")));
        Assert.Null(CardSession.PinFailureOf(new InvalidOperationException("no card")));
    }

    [Fact]
    public void A_wrong_pin_length_has_its_own_state_and_localized_sentence()
    {
        var length = CardEnvelopeOpener.PinOutcome(CardPinFailure.WrongLength);
        var incorrect = CardEnvelopeOpener.PinOutcome(CardPinFailure.Incorrect);
        var blocked = CardEnvelopeOpener.PinOutcome(CardPinFailure.Blocked);

        Assert.Equal(SealedContentState.KeyPinLengthRejected, length.State);
        Assert.Equal("PvKeyPinLengthRejected", length.TitleKey);
        Assert.Equal("PvKeyPinLengthRejectedHint", length.SublineKey);
        Assert.Equal(SealedContentState.KeyPinIncorrect, incorrect.State);
        Assert.Equal(SealedContentState.KeyPinBlocked, blocked.State);
        Assert.NotEqual(length.TitleKey, incorrect.TitleKey);
        Assert.NotEqual(length.TitleKey, blocked.TitleKey);
        Assert.Equal(
            "The card rejected the PIN's length.\nThe card did not verify it as a wrong PIN. Enter a PIN of the length the card expects.",
            length.Text);

        Assert.Contains("Länge", Strings.Get("PvKeyPinLengthRejectedHint", CultureInfo.GetCultureInfo("de")), StringComparison.Ordinal);
        Assert.Contains("lunghezza", Strings.Get("PvKeyPinLengthRejectedHint", CultureInfo.GetCultureInfo("it")), StringComparison.Ordinal);
        Assert.Contains("longitud", Strings.Get("PvKeyPinLengthRejectedHint", CultureInfo.GetCultureInfo("es")), StringComparison.Ordinal);
    }

    [Fact]
    public void A_pin_length_refusal_reaches_clients_as_its_sealed_outcome_not_a_generic_decline()
    {
        var outcome = CardEnvelopeOpener.PinOutcome(CardPinFailure.WrongLength);
        var refusal = new EnvelopeStaysSealedException(
            "the card rejected the entered PIN's length (it was not verified as a wrong PIN)", outcome);

        Assert.Equal(outcome, SealedContent.OutcomeOf(refusal));
        Assert.DoesNotContain("declined", refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not its key", refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_virtual_soft_slot_is_not_treated_as_a_failed_card_slot()
    {
        Assert.True(CardModule.IsUnrecognisedVirtualSlot(new Pkcs11Exception(CK_RV.CKR_TOKEN_NOT_RECOGNIZED, "C_OpenSession")));
        Assert.False(CardModule.IsUnrecognisedVirtualSlot(new Pkcs11Exception(CK_RV.CKR_GENERAL_ERROR, "C_OpenSession")));
        Assert.False(CardModule.IsUnrecognisedVirtualSlot(new Pkcs11Exception(CK_RV.CKR_PIN_LEN_RANGE, "C_Login")));
        Assert.False(CardModule.IsUnrecognisedVirtualSlot(new InvalidOperationException("not pkcs11")));
    }
}
