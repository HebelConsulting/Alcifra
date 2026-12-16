namespace Alcifra.HardwareKeys;

/// <summary>Why a card refused the entered PIN at <c>C_Login</c> (PKCS#11 return values).</summary>
public enum CardPinFailure
{
    /// <summary><c>CKR_PIN_LEN_RANGE</c>: the card rejected the PIN's LENGTH — it was not verified as a wrong PIN.</summary>
    WrongLength,

    /// <summary><c>CKR_PIN_INCORRECT</c>: the card checked the PIN and did not accept it.</summary>
    Incorrect,

    /// <summary><c>CKR_PIN_LOCKED</c>: the PIN is blocked until unblocked with the PUK.</summary>
    Blocked,
}

/// <summary>
/// The card refused the PIN typed at <c>C_Login</c> (#2864). Distinct from "no card / declined / not its key":
/// the caller maps it to its own user-visible sealed state and does not treat it as the harness declining.
/// </summary>
public sealed class CardPinRejectedException(CardPinFailure failure, string tokenSerial, Exception? inner = null)
    : Exception($"The card {tokenSerial} rejected the PIN ({failure}).", inner)
{
    public CardPinFailure Failure { get; } = failure;

    public string TokenSerial { get; } = tokenSerial;
}
