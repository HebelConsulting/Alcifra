using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;

namespace Alcifra.UiEndToEndTests;

/// <summary>
/// The window a tab view-model is given when a test constructs it without one (#517, ADR 0729).
/// </summary>
/// <remarks>
/// It CAPTURES what the tab reports rather than discarding it: before the seam became a constructor argument a
/// test simply left <c>StatusReporter</c> null, so everything a tab said went nowhere and no test could assert
/// on it. Recording it costs nothing and makes the messages available to any test that wants them.
/// </remarks>
internal sealed class TestShell : IShellContext
{
    public List<string> Reports { get; } = [];

    public int CheckoutsChangedCount { get; private set; }

    public void Report(string status) => Reports.Add(status);

    public void SaveLayout()
    {
    }

    public void ActivateIntray()
    {
    }

    public Task DocumentChangedOnServerAsync(Guid documentId) => Task.CompletedTask;

    /// <summary>The duplicate prompt a test's check-in received (ADR 1118); null means none was shown.</summary>
    public MainWindowViewModel.DuplicatePromptRequest? DuplicatePrompt { get; private set; }

    public Task<MainWindowViewModel.DuplicatePromptResult?> AskDuplicateAsync(MainWindowViewModel.DuplicatePromptRequest request)
    {
        // The scripted user's answer (ADR 1118): the suites' fixtures repeat content across tests in one shared
        // tenant, and their intent is always "file it" — a real user would see this dialog and answer the same.
        DuplicatePrompt = request;
        return Task.FromResult<MainWindowViewModel.DuplicatePromptResult?>(
            new MainWindowViewModel.DuplicatePromptResult("file", Guid.Empty));
    }

    /// <summary>What "Go to" asked the shell to reveal, so a test can assert it without a window (#1122).</summary>
    public (Guid DocumentId, string DocumentHref, string? ParentHref)? Revealed { get; private set; }

    public Task RevealDocumentAsync(Guid documentId, string documentHref, string? parentHref)
    {
        Revealed = (documentId, documentHref, parentHref);
        return Task.CompletedTask;
    }

    public Task CheckoutsChangedAsync()
    {
        CheckoutsChangedCount++;
        return Task.CompletedTask;
    }

    public DropFiling? DropFiling => null;

    public OcrLanguageCatalog? OcrLanguages => null;

    public Guid? CurrentUserId => null;
}
