namespace Alcifra.Localization;

/// <summary>
/// Turns an API <c>errorCode</c> into text for the user, in their language.
/// </summary>
/// <remarks>
/// The API's Problem Details <c>detail</c> is <b>English</b> — 153 exception classes carry their message as a
/// constructor literal, so no <c>Accept-Language</c> handling can reach them (the request-localization middleware
/// only governs the server-rendered pages). Both clients used to display <c>detail</c> verbatim, so a German user
/// got German until something went wrong and English exactly when it mattered (issue #423/#424).
///
/// The fix is not to translate the API. The <c>errorCode</c> is already the stable contract — tests assert on it,
/// and ADR 0543 makes codes and rel names the compatibility surface, precisely so that prose can change without
/// breaking anyone. So the code crosses the wire and the CLIENT owns the words. That also keeps the API's payload
/// language-neutral, which is what a machine-readable interface should be; <c>detail</c> goes back to being a
/// developer-facing explanation rather than user copy.
///
/// The mapping is an explicit switch rather than <c>Strings.Get("ApiErr_" + code)</c>, and that is deliberate: a
/// computed key is invisible to <c>LocalizationKeyTests</c>, which scans for literal key names. Spelling every key
/// out keeps the four languages guarded. An unmapped code falls back to a generic localised sentence — never to
/// the English <c>detail</c>, because a fallback that leaks English is the bug this exists to remove.
///
/// The keys on the left are the codes the API ACTUALLY emits, which is not always what the exception class is
/// called: <c>DocumentUnderLegalHoldException</c> emits <c>LEGAL_HOLD</c>, and the invalid-transition one emits
/// <c>INVALID_WORKFLOW_TRANSITION</c>. Two mappings here were originally written from the class names and so
/// could never fire — silently, because an unmapped code still produces a sensible generic sentence.
/// <c>ApiErrorCodesExistTests</c> now fails the build on a code the API never emits.
///
/// Guarded on three sides: <c>NoServerDetailInClientsTests</c> fails the build if a client reads <c>detail</c>
/// again, and <c>WebApiErrorLocalizationTests</c> / <c>DesktopApiErrorLocalizationTests</c> drive each client in
/// German against a real server refusal and assert the German sentence reaches the user.
/// </remarks>
public static class ApiErrorText
{
    /// <summary>The message for a problem document whose detail may be LICENSED: the module's catalog composed it
    /// for the request culture (ABI 0.10, core ADR 0767), or the CORE's did (#2600, ADR 1131) — the server texts
    /// the no-server-detail rule licenses, because they are localized by construction. <c>ProblemAsync</c> hands
    /// out the detail only when a marker licenses it, so a non-empty one is shown as it is; everything else maps
    /// through the code as before.</summary>
    public static string For(string? errorCode, string? module, string? detail) =>
        !string.IsNullOrWhiteSpace(detail) ? detail! : For(errorCode);

    /// <summary>
    /// The sentence for a refusal that names a FIELD as data (<c>field</c> in the problem details, #2217): a required
    /// field left empty says which one, translated by its well-known label where it has one. Without the field, the
    /// code's general sentence.
    /// </summary>
    public static string For(string? errorCode, string? field) =>
        errorCode == "REQUIRED_FIELD_MISSING" && !string.IsNullOrWhiteSpace(field)
            ? string.Format(Strings.Get("ApiErrRequiredFieldMissing"), WellKnownLabels.For(field!))
            : For(errorCode);

    /// <summary>The code's sentence from the ONE table (<see cref="ApiErrorKeys"/>, #2600/ADR 1131: the server composes
    /// the same sentence for the request culture), or the generic sentence for a code the table does not know.</summary>
    public static string For(string? errorCode) =>
        Strings.Get(ApiErrorKeys.For(errorCode) ?? "ApiErrGeneric");
}
