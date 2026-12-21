using System.Security.Cryptography;
using System.Text;
using Microsoft.SqlServer.Dac.Model;

namespace DacDeploy.IntegrationTests;

/// <summary>
/// Planning and applying SampleDatabase in-process, as dacdeploy plan and dacdeploy apply do.
/// </summary>
public sealed class DeployerTests(SampleDatabaseFixture fixture)
{
    private static readonly Deployer Deployer = SampleDatabaseFixture.Deployer();

    [Fact]
    public async Task Plan_ForAnEmptyDatabase_ListsTheSchemaChangesAndTheReferenceData()
    {
        var database = await EmptyDatabaseAsync();

        var plan = Deployer.Plan(database.Target);

        plan.Changed.Should().BeTrue();
        plan.SchemaChanges.Should().Contain(change => change.StartsWith("Create") && change.EndsWith("[dbo].[Item]"));
        plan.ReferenceData.Should().Contain("Settings.sql");
        plan.Fingerprint.Should().MatchRegex("^[0-9A-F]{64}$");
        plan.Sql.Should().Contain("CREATE TABLE [dbo].[Item]");
        plan.Target.Should().Be(database.Target.Identity);
    }

    [Fact]
    public async Task Plan_ForADeployedDatabaseWithAViewNotInTheProject_ListsItAsKept_AndNothingToApply()
    {
        var database = await DeployedDatabaseAsync();
        await database.ExecuteAsync("CREATE VIEW dbo.RemovedView AS SELECT 1 AS One");

        var plan = Deployer.Plan(database.Target);

        plan.Changed.Should().BeFalse();
        plan.NotInProject.Should().Equal("View  [dbo].[RemovedView]");
    }

    [Fact]
    public async Task Apply_DeploysThePlan_ThenNothingIsLeftToApply()
    {
        var database = await EmptyDatabaseAsync();
        var plan = Deployer.Plan(database.Target);

        Deployer.Apply(database.Target, plan);

        Deployer.Plan(database.Target).Changed.Should().BeFalse();
        (await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.extended_properties WHERE class = 0 AND name = N'dacdeploy:data:Settings.sql'"))
            .Should().Be(1);
    }

    [Fact]
    public async Task Apply_DeploysAProjectThatTargetsSqlServer2025()
    {
        var database = await EmptyDatabaseAsync();
        var deployer = new Deployer(new DeploymentFiles(
            SampleDatabaseFixture.DacpacFor(SqlServerVersion.Sql170), SampleDatabaseFixture.ProfilePath, SampleDatabaseFixture.Directory));

        deployer.Apply(database.Target, deployer.Plan(database.Target));

        deployer.Plan(database.Target).Changed.Should().BeFalse();
        (await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name IN (N'Heap', N'Item', N'Setting', N'Ticket')"))
            .Should().Be(4);
        (await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Ticket') AND name = N'IX_Ticket_Owner'"))
            .Should().Be(1);
    }

    [Fact]
    public async Task Plan_ForADatabaseWithOlderRecords_RenamesThem_AndRunsNothingAgain()
    {
        var database = await DeployedDatabaseAsync();
        await database.RenameRecordAsync("dacdeploy:data:Settings.sql", "DataScripts:Data/Settings.sql");

        var plan = Deployer.Plan(database.Target);

        plan.Changed.Should().BeTrue();
        plan.RecordsToRename.Should().Equal("DataScripts:Data/Settings.sql → dacdeploy:data:Settings.sql");
        plan.ReferenceData.Should().BeEmpty();
        plan.SchemaChanges.Should().BeEmpty();

        Deployer.Apply(database.Target, plan);

        (await database.RecordsAsync()).Should().Equal("dacdeploy:data:Settings.sql");
        Deployer.Plan(database.Target).Changed.Should().BeFalse();
    }

    [Fact]
    public async Task Plan_ForADatabaseWithRecordsOfOtherLineEndings_RehashesThem_AndRunsNothingAgain()
    {
        var database = await DeployedDatabaseAsync();
        // As an older dacdeploy recorded Settings.sql from a checkout with "\r\n" line endings: the SHA-256 of those bytes.
        var settings = await File.ReadAllTextAsync(Path.Combine(SampleDatabaseFixture.Directory, "Data", "Settings.sql"), TestContext.Current.CancellationToken);
        var older = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settings.ReplaceLineEndings("\r\n"))));
        await database.ExecuteAsync($"EXEC sys.sp_updateextendedproperty @name = N'dacdeploy:data:Settings.sql', @value = N'{older}';");

        var plan = Deployer.Plan(database.Target);

        plan.Changed.Should().BeTrue();
        plan.RecordsToRehash.Should().Equal("dacdeploy:data:Settings.sql");
        plan.ReferenceData.Should().BeEmpty();
        plan.SchemaChanges.Should().BeEmpty();

        Deployer.Apply(database.Target, plan);

        Deployer.Plan(database.Target).Changed.Should().BeFalse();
    }

    [Fact]
    public async Task Apply_RefusesAPlanTheDatabaseHasMovedOnFrom()
    {
        var database = await EmptyDatabaseAsync();
        var plan = Deployer.Plan(database.Target);
        // The reference data now looks run, so Publish's plan leaves it out: not the plan that was reviewed.
        var hash = DataScriptRecord.Hash(await File.ReadAllBytesAsync(
            Path.Combine(SampleDatabaseFixture.Directory, "Data", "Settings.sql"), TestContext.Current.CancellationToken));
        await database.ExecuteAsync($"EXEC sys.sp_addextendedproperty @name = N'dacdeploy:data:Settings.sql', @value = N'{hash}'");

        var apply = () => Deployer.Apply(database.Target, plan);

        apply.Should().Throw<DeploymentException>().WithMessage("*out of date*");
        (await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped = 0")).Should().Be(0);
    }

    [Fact]
    public async Task Apply_RefusesAPlanMadeForAnotherTarget()
    {
        var planned = await EmptyDatabaseAsync();
        var other = await EmptyDatabaseAsync();
        var plan = Deployer.Plan(planned.Target);

        var apply = () => Deployer.Apply(other.Target, plan);

        apply.Should().Throw<DeploymentException>().WithMessage($"The plan was made for *Database {planned.Name}*, not *Database {other.Name}*. Plan again for this target.");
        (await other.ScalarAsync<int>("SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped = 0")).Should().Be(0);
    }

    [Fact]
    public async Task Plan_WithPrune_RefusesWhilePendingChangesRemain()
    {
        var database = await DeployedDatabaseAsync();
        await database.ExecuteAsync("CREATE VIEW dbo.RemovedView AS SELECT 1 AS One; ");
        await database.ExecuteAsync("DROP INDEX IX_Ticket_Owner ON dbo.Ticket");

        var plan = () => Deployer.Plan(database.Target, prune: true);

        plan.Should().Throw<DeploymentException>().WithMessage("*changes are pending*");
    }

    [Fact]
    public async Task Plan_ForAHook_RefusesWhileOtherChangesArePending()
    {
        var database = await EmptyDatabaseAsync();

        var plan = () => SampleDatabaseFixture.Deployer(hooks: ["after-release"]).Plan(database.Target, hook: "after-release");

        plan.Should().Throw<DeploymentException>().WithMessage("--hook runs only its hook's migrations, and other changes are pending.*");
    }

    [Theory]
    [InlineData("after-release", "\"stable\" isn't one of the project's hooks (after-release).")]
    [InlineData("", "\"stable\" isn't one of the project's hooks: it declares none.")]
    public void Plan_RefusesAHookTheProjectDoesntDeclare(string hooks, string message)
    {
        var deployer = SampleDatabaseFixture.Deployer(hooks: hooks.Split(',', StringSplitOptions.RemoveEmptyEntries));

        var plan = () => deployer.Plan(fixture.NewDatabase().Target, hook: "stable");

        plan.Should().Throw<DeploymentException>().WithMessage(message);
    }

    [Theory]
    [InlineData("post", "The project's hook \"post\" has the name of one of dacdeploy's own (pre, post): give it another name.")]
    [InlineData("Pre", "The project's hook \"Pre\" has the name of one of dacdeploy's own (pre, post): give it another name.")]
    [InlineData("after release", "The project's hook \"after release\" needs a name of ASCII letters, digits, '-', '_' and '.'.")]
    [InlineData("pháse", "The project's hook \"pháse\" needs a name of ASCII letters, digits, '-', '_' and '.'.")]
    [InlineData("stable,stable", "The project declares the hook \"stable\" more than once.")]
    public void Plan_RefusesHooksTheProjectCantDeclare(string hooks, string message)
    {
        var plan = () => SampleDatabaseFixture.Deployer(hooks: hooks.Split(',')).Plan(fixture.NewDatabase().Target);

        plan.Should().Throw<DeploymentException>().WithMessage(message);
    }

    private async Task<TestDatabase> EmptyDatabaseAsync()
    {
        var database = fixture.NewDatabase();
        await database.CreateAsync();
        return database;
    }

    private async Task<TestDatabase> DeployedDatabaseAsync()
    {
        var database = fixture.NewDatabase();
        await database.DeployAsync();
        return database;
    }
}
