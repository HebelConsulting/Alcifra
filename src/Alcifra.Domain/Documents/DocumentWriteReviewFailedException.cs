namespace Alcifra.Domain.Documents;

/// <summary>
/// A module's document-write review threw something other than its own refusal (ABI 2.8, ADR 1179). The save is
/// refused rather than admitted unreviewed, because a rule that has quietly stopped applying is discovered by bad
/// data rather than by a screen; the Error log names the module and the exception behind it.
/// </summary>
public sealed class DocumentWriteReviewFailedException : Exception
{
    /// <summary>Creates the refusal, naming the module that could not answer.</summary>
    public DocumentWriteReviewFailedException(string moduleId, Exception innerException)
        : base($"The {moduleId} module could not review this document write, so it was not saved.", innerException) =>
        ModuleId = moduleId;

    /// <summary>The module whose review handler failed.</summary>
    public string ModuleId { get; }
}
