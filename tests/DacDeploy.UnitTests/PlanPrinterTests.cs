namespace DacDeploy.UnitTests;

/// <summary>How plan and apply show a plan: its lists, each line marked with the kind of change, then a summary.</summary>
public class PlanPrinterTests
{
    private static readonly PlanTarget Target = new("dev", "localhost,1433", "Shop", new Dictionary<string, string> { ["OtherDb"] = "Other" });

    private static string Saved(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Plans", file));

    [Theory]
    [InlineData("full")]
    [InlineData("prune")]
    [InlineData("nothing-to-apply")]
    public void Show_PrintsTheListsAndASummary(string name)
    {
        var plan = PlanFile.Read(Saved($"{name}.plan.sql"), $"{name}.plan.sql", Target);

        PlanPrinter.Show(plan, color: false).Should().Be(Saved($"{name}.shown.txt").ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Show_InATerminal_ColoursEachKindOfChange()
    {
        var plan = PlanFile.Read(Saved("full.plan.sql"), "full.plan.sql", Target);

        var shown = PlanPrinter.Show(plan, color: true);

        shown.Should().Contain("  \u001b[32m+\u001b[0m create  [dbo].[NewView]")
            .And.Contain("  \u001b[33m~\u001b[0m alter   [dbo].[Item]")
            .And.Contain("  \u001b[36m>\u001b[0m Settings.sql")
            .And.Contain("    view    [dbo].[OldView]");
    }

    [Fact]
    public void Show_APlanThatOnlyRehashesRecords_CountsThem()
    {
        var plan = new Plan(Target) { RecordsToRehash = ["dacdeploy:data:Settings.sql"], Fingerprint = "AB" };

        PlanPrinter.Show(plan, color: false).Should().EndWith(
            "\nRecords to rehash so line endings don't count:\n  ~ dacdeploy:data:Settings.sql\n\n1 record to rehash.\n");
    }

    [Fact]
    public void Show_APlanThatRunsAHook_ListsItsMigrationsToRun()
    {
        var plan = new Plan(Target) { Hook = "after-release", HookMigrations = ["20261121-backfill.sql"], Fingerprint = "AB" };

        plan.Changed.Should().BeTrue();
        PlanPrinter.Show(plan, color: false).Should().EndWith(
            "\nMigrations to run for the after-release hook:\n  > 20261121-backfill.sql\n\n1 script to run.\n");
    }

    [Fact]
    public void Show_MigrationsWaitingForTheirHook_ListsThemByHook_WithNothingToApply()
    {
        var plan = new Plan(Target)
        {
            WaitingForHooks = ["after-release  20261121-backfill.sql", "Stable         20261122-drop-old-totals.sql"],
            Fingerprint = "AB",
        };

        plan.Changed.Should().BeFalse();
        PlanPrinter.Show(plan, color: false).Should().EndWith(
            "\nMigrations waiting for their hook (run with --hook <hook>):\n" +
            "    after-release  20261121-backfill.sql\n" +
            "    Stable         20261122-drop-old-totals.sql\n" +
            "\nNothing to apply. 2 scripts waiting for their hook.\n");
    }
}
