using Alcifra.Pass;
using Alcifra.Pass.Commands;

namespace Alcifra.UnitTests;

// `apass cicd apply` (ADR 1084, owner decision 2026-12-02; refined by ADR 1143, owner decision 2026-12-07): the
// command LISTS by default; applying takes an explicit scope — an entry (--all-entries) and a target (--target or
// --all-targets) — so no keystroke rotates secrets by accident, and naming a scope twice is refused rather than
// guessed. A switch is NOT demanded where there is nothing to choose between: --all-entries when the store holds one
// entry, the target switch when the selected entries name one target.
public sealed class CiCdApplyScopeTests
{
    [Fact]
    public void One_entry_needs_no_entry_switch_and_several_do()
    {
        Assert.Null(CiCdApplyCommand.MissingEntryScope(entryNamed: false, allEntries: false, entryCount: 1));
        Assert.Null(CiCdApplyCommand.MissingEntryScope(entryNamed: false, allEntries: false, entryCount: 0));
        Assert.Equal("an entry, or --all-entries",
            CiCdApplyCommand.MissingEntryScope(entryNamed: false, allEntries: false, entryCount: 2));
        Assert.Null(CiCdApplyCommand.MissingEntryScope(entryNamed: true, allEntries: false, entryCount: 2));
        Assert.Null(CiCdApplyCommand.MissingEntryScope(entryNamed: false, allEntries: true, entryCount: 2));
    }

    [Fact]
    public void Several_targets_still_need_the_target_switch_and_one_does_not()
    {
        Assert.Equal("--target <TARGET>, or --all-targets",
            CiCdApplyCommand.MissingTargetScope(targetNamed: false, allTargets: false, targetCount: 2));
        Assert.Null(CiCdApplyCommand.MissingTargetScope(targetNamed: false, allTargets: false, targetCount: 1));
        Assert.Null(CiCdApplyCommand.MissingTargetScope(targetNamed: false, allTargets: false, targetCount: 0));
    }

    [Theory]
    [InlineData(true, false)]   // --target
    [InlineData(false, true)]   // --all-targets
    public void Either_target_switch_completes_the_axis_however_many_targets_there_are(bool targetNamed, bool allTargets) =>
        Assert.Null(CiCdApplyCommand.MissingTargetScope(targetNamed, allTargets, targetCount: 5));

    [Fact]
    public void Naming_a_scope_twice_is_refused_rather_than_guessed()
    {
        Assert.Contains("not both",
            Assert.Throws<PassException>(() =>
                CiCdApplyCommand.MissingEntryScope(entryNamed: true, allEntries: true, entryCount: 2)).Message);
        Assert.Contains("not both",
            Assert.Throws<PassException>(() =>
                CiCdApplyCommand.MissingTargetScope(targetNamed: true, allTargets: true, targetCount: 5)).Message);
    }
}
