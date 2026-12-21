using Microsoft.SqlServer.Dac;
using Microsoft.SqlServer.Dac.Model;

namespace DacDeploy.IntegrationTests;

/// <summary>
/// The one SQL Server container every test shares (an assembly fixture, see AssemblyFixture.cs), for tests that deploy
/// SampleDatabase: a project of a few tables and one reference data script, so a deploy takes seconds. Each test works
/// in a database of its own (<see cref="NewDatabase"/>), and SampleDatabase changes nothing server-wide, so tests running
/// at once don't meet.
/// </summary>
public sealed class SampleDatabaseFixture : SqlServerFixture
{
    /// <summary>SampleDatabase next to the test binaries, laid out as a database folder: the dacpac, the publish profile, Data/.</summary>
    public static string Directory => Path.Combine(AppContext.BaseDirectory, "SampleDatabase");

    public static string DacpacPath => Path.Combine(Directory, "SampleDatabase.dacpac");

    /// <summary>The sample built for <paramref name="platform"/> instead of its own, as a dacpac next to its own.</summary>
    public static string DacpacFor(SqlServerVersion platform)
    {
        using var sample = TSqlModel.LoadFromDacpac(DacpacPath, new ModelLoadOptions());
        using var model = new TSqlModel(platform, sample.CopyModelOptions());
        foreach (var item in sample.GetObjects(DacQueryScopes.UserDefined))
        {
            if (item.TryGetScript(out var script))
            {
                model.AddObjects(script);
            }
        }

        var path = Path.Combine(Directory, $"SampleDatabase.{platform}.dacpac");
        File.Delete(path);
        DacPackageExtensions.BuildPackage(path, model, new PackageMetadata { Name = "SampleDatabase" });
        return path;
    }

    /// <summary>The sample's publish profile.</summary>
    public static string ProfilePath => Path.Combine(Directory, "SampleDatabase.publish.xml");

    /// <summary>The sample as dacdeploy finds it, for running dacdeploy's commands in-process.</summary>
    public static DatabaseProject Project => new(Path.Combine(Directory, "SampleDatabase.sqlproj"), ProfilePath, UserSecretsId: null);

    /// <summary>
    /// A Deployer of the sample, its data scripts read from <paramref name="dataScriptsRoot"/> (by default its own), the
    /// project declaring <paramref name="hooks"/>.
    /// </summary>
    public static Deployer Deployer(string? dataScriptsRoot = null, IReadOnlyList<string>? hooks = null) =>
        new(new DeploymentFiles(DacpacPath, ProfilePath, dataScriptsRoot ?? Directory) { Hooks = hooks ?? [] });

    /// <summary>A database of the calling test's own on this server, not created yet.</summary>
    public TestDatabase NewDatabase() => new(this);
}
