namespace Alcifra.ManualCapture;

// The catalog of screens the manual illustrates — one source of truth for the stable file names (desktop-<name>.png
// / web-<name>.png) that the Typst sources reference. Adding/removing a screen here + in the .typ figure is the
// anti-staleness contract: a renamed tab breaks the capture (the figure name has no PNG) and the manual build fails.

// A desktop screen rendered by the Avalonia client's headless --screenshot hooks (Program.cs). `Flags` are the
// extra CLI args appended after `--screenshot <out> --demo`. `Window` selects a dedicated-window hook instead.
// `Pdf` (a repo-relative path) is passed as `--pdf`, so a real PDF renders in the preview pane instead of the
// placeholder text.
public sealed record DesktopScreen(
    string Name,
    string[] Flags,
    DesktopWindow Window = DesktopWindow.Main,
    string? Pdf = null,
    Capture Capture = Capture.Fixture,
    string? WhyFixture = null,
    CaptureAccount Account = CaptureAccount.Demo,
    CaptureReaderKey ReaderKey = CaptureReaderKey.Default,
    string? QuickLook = null);

/// <summary>Which account a LIVE desktop screen signs in as (#2590): the demo admin, or the strict capture tenant's.</summary>
public enum CaptureAccount
{
    Demo,
    StrictCapture,
}

/// <summary>What reader key the strict capture desktop process gets (#2590).</summary>
public enum CaptureReaderKey
{
    /// <summary>Leave the desktop's key sources as shipped (demo screens).</summary>
    Default,

    /// <summary>Hand the headless hook the strict capture tenant's throwaway reader key.</summary>
    Reader,

    /// <summary>Use no software key at all, so the strict read shows its sealed refusal state.</summary>
    None,
}

/// <summary>Where a published desktop figure's DATA comes from (#1358).</summary>
public enum Capture
{
    /// <summary>
    /// A hand-written populator in the client's own screenshot hooks. Fast and Docker-free — and unable to
    /// fail when the product moves, which is the whole reason this enum exists. Every one of these must say
    /// WHY in <c>WhyFixture</c>, so a fixture screen can never be mistaken for a live one.
    /// </summary>
    Fixture,

    /// <summary>
    /// Captured against the real seeded app, like every web figure. The figure then cannot describe a dataset
    /// the product does not have.
    /// </summary>
    Live,
}

public enum DesktopWindow
{
    Main,      // --screenshot <out> --demo <flags>
    Logon,     // --logon-screenshot <out>
    Servers,   // --servers-screenshot <out>
    SortDialog, // --sortdialog-screenshot <out> <pdf> — the sort & rotate dialog over the sample batch (#527)
    ContactDialog, // --contact-screenshot <out> --raw — the structured editor with its raw disclosure open (#651)
    BookingDialog, // --booking-screenshot <out> — the Bookings… dialog over a plausible schedule (room reservations)
    AudienceDialog, // --audience-screenshot <out> --rows — who a sealed document is encrypted for (#2314)
    SealDialog,     // --seal-screenshot <out> — what a sealed document's content is sealed to (#2314)
    CardPin,        // --card-screenshot <out> --pin --rows — the card PIN prompt (#2590)
    DeviceDialog,   // --device-screenshot <out> --files-locked — device enrolment with the files door refused (#2590)
}

// A web screen: after login, click the bottom tab whose label is the app's string `Tab` (a key in Strings.resx, so the
// German capture finds the German tab; null = the default workbench, or the pre-login `Login` page) and screenshot
// the workbench.
public sealed record WebScreen(string Name, string? Tab, bool BeforeLogin = false);

public static class Screens
{
    // Desktop — the Avalonia fat client. Each maps to an existing demo populator in DesktopClient/Program.cs.
    public static readonly IReadOnlyList<DesktopScreen> Desktop =
    [
        new("logon", [], DesktopWindow.Logon, WhyFixture: "Pre-authentication by definition — there is no session to drive it from."),
        new("workbench", [], Pdf: "src/Alcifra.Api/DemoData/manual/alpenglas-invoice.pdf", Capture: Capture.Live),
        // The office preview figure (ADR 1269): the desktop's preview ladder on an office spreadsheet, drawn by quick
        // look because the capture harness points the server's Gotenberg URL at nothing and a CI runner has no office
        // suite. LIVE: the document, its details and the badge come from the server's ladder, not a fixture.
        new("office-preview", [], QuickLook: "src/Alcifra.Api/DemoData/manual/bergkraft-forecast.xlsx", Capture: Capture.Live),
        new("search", ["--search"], WhyFixture: "Needs a query whose hits are stable; live search ordering is the next slice."),
        new("search-hit-overlay", ["--hitoverlay", "--fullscreen"], WhyFixture: "Needs OCR word boxes for a specific page — the heaviest live surface, deliberately last."),
        new("intray", ["--intray"], WhyFixture: "Needs scanned pages staged in the intray, which the seed does not file."),
        new("tasks", ["--workflow", "--tasks"], WhyFixture: "Needs workflow tasks assigned to the captured user; the seed creates none."),
        new("users", ["--users"], Capture: Capture.Live),
        new("audit", ["--audit"], WhyFixture: "Needs audit entries whose timestamps would churn the figure on every run."),
        new("recycle-bin", ["--recyclebin"], WhyFixture: "Needs soft-deleted documents, which the seed does not leave behind."),
        new("tenant", ["--tenant"], Capture: Capture.Live),
        new("checkout", ["--checkout"], WhyFixture: "Needs a document checked out BY the captured user."),
        // A document's context menu with the actions that left the details pane (ADR 0970). The module action is
        // synthetic state, like --module-action's: the test installation runs no module that offers one.
        new("document-menu", ["--doc-menu", "--module-action", "--workflow-steps"], WhyFixture: "A menu is open only while a user holds it open; the module action needs a module the seed does not run, and the review steps a review in progress."),
        new("server-manager", [], DesktopWindow.Servers, WhyFixture: "A pre-session window over local configuration — no app to capture from."),
        // The sort & rotate dialog over the checked-in sample batch — its mis-rotated page 4 shown mid-fix,
        // which is the figure the manual's page-operations section stands on (#527).
        new("sort-rotate", [], DesktopWindow.SortDialog, Pdf: "src/Alcifra.Api/wwwroot/download/samples/Patch3-Sample-Batch.pdf", WhyFixture: "A dialog over a fixed sample batch; its mis-rotated page is what the figure is of."),
        new("contacts", ["--contacts"], Capture: Capture.Live),
        new("calendar", ["--calendar"], WhyFixture:
            "MEASURED, not assumed (#1358, second slice): the live capture drew October 2026 while the "
            + "seed's frozen clock is 2026-06-01. The grid comes from the CLIENT's today and Demo:Clock "
            + "freezes the SERVER's, so this figure would change on the first of every month — and the "
            + "harness's determinism check cannot see it, because two captures seconds apart agree. "
            + "Live again once the client's today is reachable by the capture."),
        new("messages", ["--messages"], WhyFixture:
            "The test installation runs no Messenger module, and a message opens only with its reader's key: the figure "
            + "is the demo thread, drawn by the same display rules as a real one (core #1813)."),
        new("messages-members", ["--messages", "--members"], WhyFixture:
            "As the Messages figure: no Messenger on the test installation, so a group's members are the demo group's (ADR 0967)."),
        new("passwords", ["--passwords"], WhyFixture:
            "An entry opens only with its reader's attested hardware key, which no capture holds: the figure is the demo "
            + "entry, its fields set as the key would have opened them (ADR 0968)."),
        new("passwords-edit", ["--passwords", "--edit"], WhyFixture:
            "As the Passwords figure: the edit form is filled from the demo entry, with the generator open (ADR 0968)."),
        // A sealed document's two dialogs (#2314). LIVE, because the invented keys must be the ones the SERVER answers
        // — the labels and holder names in the seal inspection are the enrolment's answer, and a hand-written sample
        // could not fail when enrolment, the audience or the seal changes. The fixture pass renders the same dialogs
        // from the desktop's own sample, so the PR gate checks their layout without Docker.
        new("sealed-audience", [], DesktopWindow.AudienceDialog, Capture: Capture.Live),
        new("sealed-inspect", [], DesktopWindow.SealDialog, Capture: Capture.Live),
        // The strict capture tenant's sealed flows (#2590, owner 2026-12-15: capture tenant, desktop first). LIVE: the
        // envelope is real, opened by the invented reader key the harness enrolled; the refusal runs with no key at
        // all. The fixture pass draws the same two states from the desktop's own sample for the PR gate.
        new("strict-read", ["--enveloped", "--fullscreen"], Pdf: "src/Alcifra.Api/DemoData/manual/alpenglas-invoice.pdf", Capture: Capture.Live,
            Account: CaptureAccount.StrictCapture, ReaderKey: CaptureReaderKey.Reader),
        new("strict-sealed", ["--sealed", "insert-key", "--fullscreen"], Capture: Capture.Live,
            Account: CaptureAccount.StrictCapture, ReaderKey: CaptureReaderKey.None),
        // The password-store entry opened with the invented reader key on the strict capture tenant (#2590). LIVE:
        // the entry is sealed to that key in My Passwords; the fixture pass renders the desk's demo entry as its twin.
        new("strict-passwords", ["--passwords"], Capture: Capture.Live,
            Account: CaptureAccount.StrictCapture, ReaderKey: CaptureReaderKey.Reader),
        // The PIN prompt is a card dialog; the capture stack has no reader. It renders with an invented card whose
        // label matches the sealed-state figure ("Office key"), like the sealed-audience figures show invented keys
        // (ADR 1099).
        new("strict-pin", [], DesktopWindow.CardPin, WhyFixture:
            "The card PIN prompt is a card dialog and the capture stack has no reader: the figure shows it with an "
            + "invented card, as the sealed-audience figures show invented keys (ADR 1099)."),
        // The same prompt in the desktop Passwords chapter, where an entry is opened with the card (#2590). Its own
        // screen, because the site bundle refuses one figure id twice in a manual.
        new("passwords-pin", [], DesktopWindow.CardPin, WhyFixture:
            "As the strict-pin figure: the card PIN prompt rendered with an invented card (ADR 1099)."),
        // The strict tenant refuses plaintext doors (#2590, ADR 0829): the device dialog shows the files switch
        // LOCKED with the reason (#2311). LIVE, because the server's FilesAvailable decides the lock; the fixture
        // pass draws the same locked switch for the PR gate.
        new("strict-files-refused", [], DesktopWindow.DeviceDialog, Capture: Capture.Live,
            Account: CaptureAccount.StrictCapture, ReaderKey: CaptureReaderKey.None),
        // The structured contact editor with the "Advanced: the stored item" disclosure OPEN. Its own window,
        // because neither of the two tabs above can show it — and the disclosure is the part of this feature a
        // reader is least likely to guess at, since its whole point is the properties the form does not show.
        new("contact-editor", [], DesktopWindow.ContactDialog, WhyFixture: "A dialog with its raw disclosure open; no list view can show it."),
        // The Bookings… dialog on a meeting room — reservations above, the new-booking row below, times TYPED.
        // Synthetic fixed-date rows (WindowShots.cs), so the figure does not churn with the calendar.
        new("bookings", [], DesktopWindow.BookingDialog, WhyFixture: "Deliberately synthetic fixed-date rows, so the figure does not churn with the calendar."),
    ];

    // Web — the Blazor workbench. Tabs are named by the bottom tab bar's (.wb-tab) string keys. The demo admin holds every right,
    // so all gated tabs are present.
    public static readonly IReadOnlyList<WebScreen> Web =
    [
        new("login", null, BeforeLogin: true),
        new("repositories", null),
        new("intray", "TabIntray"),
        new("checkout", "TabCheckout"),
        new("search", "TabSearch"),
        new("recycle-bin", "TabRecycleBin"),
        new("tasks", "TabTasks"),
        new("my-work", "TabMyWork"),
        new("users", "TabUsersGroups"),
        new("audit", "TabAudit"),
        new("legal-holds", "TabLegalHolds"),
        new("retention", "TabRetention"),
        new("tenant", "TabTenant"),
        new("tags", "TabTags"),
        new("contacts", "TabContacts"),
        new("calendar", "TabCalendar"),
    ];
}
