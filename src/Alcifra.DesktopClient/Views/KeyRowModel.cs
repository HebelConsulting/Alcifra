namespace Alcifra.DesktopClient.Views;

/// <summary>One key's display data, shared by the enrolment token list and the "My keys" list.</summary>
public sealed record KeyRowModel(
    string Title,
    string? Subject,
    string? Summary,
    string? Device,
    string? Status,
    bool StatusIsWarning = false)
{
    public bool HasSubject => Subject is { Length: > 0 };

    public bool HasSummary => Summary is { Length: > 0 };

    public bool HasDevice => Device is { Length: > 0 };

    public bool HasStatusMuted => Status is { Length: > 0 } && !StatusIsWarning;

    public bool HasStatusWarning => Status is { Length: > 0 } && StatusIsWarning;
}
