using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Alcifra.DesktopClient.Services;
using Alcifra.Localization;
using Alcifra.Presentation;
using Alcifra.Theming;

namespace Alcifra.DesktopClient.Views;

// About box (ADR 0504): the publisher's imprint and, in a white-label edition, the credit, both from the brand (ADR 0995),
// + the running client version beside the SERVER's (issue #2556, owner decision 2026-12-02: any difference flags, worded
// older/newer where the order can be told, highlighted only). The server's number is supplied by the shell — the one
// that has read the API root — as a constructor argument (ADR 0730: what the shell supplies is a constructor argument).
public partial class AboutDialog : Window
{
    // The runtime loader reachability Avalonia's XAML compiler asks for (AVLN3001); the real callers hand the server
    // version over, and a construction without one says "not advertised" rather than inventing a match.
    public AboutDialog() : this(null)
    {
    }

    /// <param name="serverVersion">The server's build version from its API root (<c>serverVersion</c>, ADR 0512), or
    /// null where the server does not say or could not be reached — shown as "not advertised".</param>
    public AboutDialog(string? serverVersion)
    {
        InitializeComponent();

        var clientVersion = ClientUpdate.RunningVersion;
        var standing = VersionPair.Compare(clientVersion, serverVersion);
        var differs = VersionPair.Differs(standing);
        var brush = this.GetResourceObservable(differs ? "WbDanger" : "WbMuted");

        ClientVersionBlock.Text = $"{Strings.Get("AboutClientVersion")} {clientVersion}";
        ServerVersionBlock.Text = $"{Strings.Get("AboutServerVersion")} " +
            (serverVersion ?? Strings.Get("AboutServerVersionUnknown"));
        ClientVersionBlock.Bind(TextBlock.ForegroundProperty, brush);
        ServerVersionBlock.Bind(TextBlock.ForegroundProperty, brush);

        if (standing switch
        {
            VersionPair.Standing.ClientOlder => "AboutClientOlder",
            VersionPair.Standing.ClientNewer => "AboutClientNewer",
            VersionPair.Standing.Mismatch => "AboutVersionDiffers",
            _ => null,
        } is { } warning)
        {
            VersionWarningBlock.Text = Strings.Get(warning);
            VersionWarningBlock.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("WbDanger"));
            VersionWarningBlock.IsVisible = true;
        }

        var imprint = Brand.Shipped.Imprint;
        for (var i = 0; i < imprint.Lines.Count; i++)
        {
            ImprintPanel.Children.Add(Centred(imprint.Lines[i], i == 0 ? FontWeight.SemiBold : FontWeight.Normal));
        }

        var contact = Centred(imprint.Contact, FontWeight.Normal);
        contact.Margin = new Thickness(0, 2, 0, 0);
        ImprintPanel.Children.Add(contact);

        if (Brand.Shipped.Credit is { } credit)
        {
            var line = Centred(credit, FontWeight.Normal);
            line.Margin = new Thickness(0, 10, 0, 0);
            line.Opacity = 0.7;
            ImprintPanel.Children.Add(line);
        }
    }

    private static TextBlock Centred(string text, FontWeight weight) =>
        new() { Text = text, FontWeight = weight, HorizontalAlignment = HorizontalAlignment.Center };

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
