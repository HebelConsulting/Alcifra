using Alcifra.Pass;
using Alcifra.Pass.Commands;

namespace Alcifra.UnitTests;

// `apass cicd apply` (ADR 1084, owner decision 2026-12-02): the command LISTS by default; applying takes an explicit
// scope on both axes — an entry (or --all-entries) and a target (or --all-targets) — so no keystroke rotates secrets by
// accident, and naming a scope twice is refused rather than guessed.
public sealed class CiCdApplyScopeTests
{
    [Fact]
    public void Without_a_scope_the_command_only_lists_and_says_what_both_axes_need()
    {
        Assert.Equal(
            "an entry (or --all-entries) and --target <TARGET> (or --all-targets)",
            CiCdApplyCommand.MissingScope(entryNamed: false, allEntries: false, targetNamed: false, allTargets: false));
    }

    [Fact]
    public void Half_a_scope_names_the_missing_axis()
    {
        Assert.Equal("--target <TARGET>, or --all-targets",
            CiCdApplyCommand.MissingScope(entryNamed: true, allEntries: false, targetNamed: false, allTargets: false));
        Assert.Equal("an entry, or --all-entries",
            CiCdApplyCommand.MissingScope(entryNamed: false, allEntries: false, targetNamed: true, allTargets: false));
    }

    [Theory]
    [InlineData(true, false, true, false)]    // entry + --target
    [InlineData(false, true, false, true)]    // --all-entries + --all-targets
    [InlineData(true, false, false, true)]    // entry + --all-targets
    [InlineData(false, true, true, false)]    // --all-entries + --target
    public void A_complete_scope_may_apply(bool entryNamed, bool allEntries, bool targetNamed, bool allTargets) =>
        Assert.Null(CiCdApplyCommand.MissingScope(entryNamed, allEntries, targetNamed, allTargets));

    [Fact]
    public void Naming_a_scope_twice_is_refused_rather_than_guessed()
    {
        Assert.Contains("not both",
            Assert.Throws<PassException>(() => CiCdApplyCommand.MissingScope(true, true, true, false)).Message);
        Assert.Contains("not both",
            Assert.Throws<PassException>(() => CiCdApplyCommand.MissingScope(true, false, true, true)).Message);
    }
}
