using Alcifra.ApiClient.ClientDiagnostics;
using Alcifra.Presentation;

namespace Alcifra.UnitTests;

// The client-diagnostics notice and buffer, shared by every client host (#2684, ADR 1146): the rules the phone's
// notifications page and the desktop's preferences dialog both render, decided without a display.
public class ClientDiagnosticsNoticeTests
{
    [Fact]
    public void The_notice_is_hidden_while_the_server_asks_for_nothing()
    {
        Assert.False(ClientDiagnosticsNotice.Of(ClientDiagnosticsPolicy.Disabled, optedOut: false).Visible);
    }

    [Fact]
    public void The_notice_names_the_level_and_offers_the_switch_that_silences_it()
    {
        var policy = PolicyOf(ClientDiagnosticLevel.Information);

        var notice = ClientDiagnosticsNotice.Of(policy, optedOut: false);
        Assert.True(notice.Visible);
        Assert.Equal("Information", notice.LevelName);
        Assert.True(notice.SilenceOffered);
        Assert.False(notice.Forced);

        // The switch reflects the person's choice; flipping it is the reporter's OptedOut, read on the next draw.
        Assert.True(ClientDiagnosticsNotice.Of(policy, optedOut: true).Silenced);

        // A tenant that does not let the person silence shows the notice without the switch.
        Assert.False(ClientDiagnosticsNotice.Of(policy with { MaySilence = false }, optedOut: false).SilenceOffered);
    }

    [Fact]
    public void A_forced_level_says_so_instead_of_offering_a_switch_that_would_do_nothing()
    {
        var notice = ClientDiagnosticsNotice.Of(PolicyOf(ClientDiagnosticLevel.Warning) with { Forced = true }, optedOut: true);

        Assert.True(notice.Visible);
        Assert.True(notice.Forced);
        Assert.False(notice.SilenceOffered);
    }

    [Fact]
    public void The_buffer_keeps_the_newest_forgets_the_stale_and_survives_a_reload()
    {
        var file = Path.Combine(Path.GetTempPath(), $"alcifra-diagnostics-{Guid.NewGuid():N}.jsonl");
        try
        {
            var buffer = new ClientDiagnosticsBuffer(file);
            for (var i = 0; i < ClientDiagnosticsBuffer.MaxEntries + 50; i++)
            {
                buffer.Add(new ClientDiagnosticEntry(DateTimeOffset.UtcNow, ClientDiagnosticLevel.Debug, "t", $"line {i}", null));
            }

            Assert.Equal(ClientDiagnosticsBuffer.MaxEntries, buffer.Count);
            buffer.Add(new(DateTimeOffset.UtcNow, ClientDiagnosticLevel.Error, "t", "boom", "System.InvalidOperationException: x"));
            buffer.Add(new(DateTimeOffset.UtcNow - ClientDiagnosticsBuffer.MaxAge - TimeSpan.FromMinutes(1), ClientDiagnosticLevel.Error, "t", "ancient", null));

            // A reload reads back what Add appended — the pre-enablement history the design exists for.
            var reloaded = new ClientDiagnosticsBuffer(file);
            var errors = reloaded.AtOrAbove(ClientDiagnosticLevel.Error);
            Assert.Contains(errors, e => e.Message == "boom");
            Assert.DoesNotContain(errors, e => e.Message == "ancient");
            Assert.DoesNotContain(reloaded.AtOrAbove(ClientDiagnosticLevel.Debug), e => e.Message == "line 0");

            // Sent entries leave; the rewrite keeps the rest on disk.
            reloaded.Remove([errors.First(e => e.Message == "boom")]);
            Assert.DoesNotContain(new ClientDiagnosticsBuffer(file).AtOrAbove(ClientDiagnosticLevel.Error), e => e.Message == "boom");
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static ClientDiagnosticsPolicy PolicyOf(ClientDiagnosticLevel level) =>
        new(level, Forced: false, MaySilence: true, ClientDiagnosticsLimits.MaxEntriesPerRequest, ClientDiagnosticsLimits.MaxRequestBytes,
            "https://server/api/client-diagnostics/entries");
}
