using CommunityToolkit.Mvvm.ComponentModel;

namespace Alcifra.DesktopClient.ViewModels;

// A live module report in the preview pane (ABI 2.7, ADR 1175; #2826), its own partial like the password entry and the
// cards: another thing a preview shows beside pages and text.
public sealed partial class PreviewViewModel
{
    /// <summary>The report on show; null when the preview shows anything else.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview))]
    [NotifyPropertyChangedFor(nameof(HasWatermark))]
    private ModuleReportViewModel? _report;

    /// <summary>Shows a live module report in place of a rendering.</summary>
    public void ShowReport(ModuleReportViewModel report)
    {
        Reset(null);
        LastRendered = null;
        (PreviewConverted, _annotationsUrl, AddNoteMode) = (false, null, false);
        Report = report;
    }
}
