using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.Dac.Deployment;
using Microsoft.SqlServer.Dac.Model;

namespace DacDeploy;

/// <summary>
/// A deployment contributor that runs the data scripts in the same deployment as the schema: reference data whenever
/// its file changes, and one-offs once.
/// <para>
/// A one-off may split into a part that runs before the schema changes (<c>--# pre</c>) and one that runs after
/// (<c>--# post</c>); one without either runs after. It may also hold a part for each of the project's own hooks
/// (<see cref="HooksArgument"/>), which waits until a deployment runs that hook (<see cref="RunHooksArgument"/>). The
/// order is: every pre part, the schema, <c>Data/</c>, every post part, then the hooks' parts, hook by hook in the
/// order the project declares them, each by file name.
/// </para>
/// <para>
/// Each part runs with its record, in the deployment's one transaction (see <see cref="RequireAllInTransaction"/>): an
/// extended property on the database, named after the part (<see cref="DataScriptRecord"/>), holding the file's hash.
/// DacFx drops extended properties the project doesn't have; this keeps its own. A record named the older way is renamed
/// in the same transaction, and one holding a hash an older dacdeploy took of the same file is rehashed. A one-off whose
/// file changed after a part of it ran stops the deployment.
/// </para>
/// <para>
/// It takes the scripts from the file <see cref="ManifestArgument"/> names, or else Data/ and Migrations/ in the folder
/// <see cref="RootArgument"/> names (the project's), and records the parts it runs, in order, in the deployment's
/// <see cref="DeploymentReport"/>.
/// </para>
/// </summary>
[ExportDeploymentPlanModifier(Id, "1.0.0.0")]
public sealed partial class DataScripts : DeploymentPlanModifier
{
    public const string Id = "DacDeploy.DataScripts";

    public const string RootArgument = "DacDeploy.DataScripts.Root";

    /// <summary>A file listing the deployment's data scripts; without it, those in Data/ and Migrations/ under the root.</summary>
    public const string ManifestArgument = "DacDeploy.DataScripts.Manifest";

    /// <summary>The project's own hooks, comma-separated, in the order it declares them.</summary>
    public const string HooksArgument = "DacDeploy.DataScripts.Hooks";

    /// <summary>The project's hooks whose parts this deployment runs, comma-separated; the other hooks' parts wait.</summary>
    public const string RunHooksArgument = "DacDeploy.DataScripts.RunHooks";

    /// <summary>dacdeploy's own hooks: the parts of a one-off that run before the schema changes and after them.</summary>
    internal static readonly string[] BuiltInHooks = ["pre", "post"];

    private const int MaxRecordName = 128;

    private enum Slot
    {
        Before,
        Data,
        After,
        Hook,
    }

    /// <summary>
    /// A part of a script: <paramref name="File"/> is its path under the root ("Migrations/x.sql"), and
    /// <paramref name="Name"/> its path inside its folder ("x.sql"), which its record names. A one-off's
    /// <paramref name="Section"/> is its hook: pre, post or one of the project's. <paramref name="Hash"/> is
    /// what its record holds, and <paramref name="OlderHashes"/> what older dacdeploys recorded for the same file.
    /// </summary>
    private sealed record Part(
        string File, DataScriptKind Kind, string Name, string? Section, Slot Slot, string Hash, IReadOnlySet<string> OlderHashes, string Sql)
    {
        public string Record => DataScriptRecord.Name(Kind, Name, Section);

        /// <summary>Whether a record holding <paramref name="hash"/> was taken of the file as it is.</summary>
        public bool Unchanged(string hash) => hash == Hash || OlderHashes.Contains(hash);
    }

    [GeneratedRegex(@"^[ \t]*GO[ \t]*(?:--[^\r\n]*)?\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex Go();

    [GeneratedRegex(@"^--#(?<directive>.*?)[ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex Directive();

    protected override void OnExecute(DeploymentPlanContributorContext context)
    {
        if (!context.Arguments.TryGetValue(RootArgument, out var root))
        {
            throw new DeploymentFailedException($"{Id} needs the {RootArgument} argument: the folder holding Data/ and Migrations/.");
        }

        var report = DeploymentReport.For(context.Arguments);
        var hooks = Names(context.Arguments, HooksArgument);
        var runHooks = Names(context.Arguments, RunHooksArgument);
        var steps = PlanSteps.All(context.PlanHandle);
        foreach (var drop in steps.OfType<DropElementStep>().Where(d => IsRecord(d.TargetElement)))
        {
            Remove(context.PlanHandle, drop);
        }

        // Each record by its name, an older-named one by the name it stands for; the older ones get renamed.
        var recorded = new Dictionary<string, string>(StringComparer.Ordinal);
        var older = new List<(string Older, string Name, string Hash)>();
        foreach (var property in context.Target.GetObjects(DacQueryScopes.All, ExtendedProperty.TypeClass).Where(IsRecord))
        {
            var name = property.Name.Parts[^1];
            // The value is a SQL literal, read as a string through the untyped accessor; the typed one refuses.
            var hash = Unquote(property.GetProperty(ExtendedProperty.Value)?.ToString() ?? "");
            if (name.StartsWith(DataScriptRecord.Prefix, StringComparison.Ordinal))
            {
                recorded[name] = hash;
            }
            else if (DataScriptRecord.FromOlderName(name) is { } newName)
            {
                recorded.TryAdd(newName, hash);
                older.Add((name, newName, hash));
            }
        }

        var scripts = context.Arguments.TryGetValue(ManifestArgument, out var manifest)
            ? DataScriptManifest.Read(manifest)
            : [.. DataScript.Conventional(root, DataScriptKind.ReferenceData), .. DataScript.Conventional(root, DataScriptKind.Migration)];
        var parts = Parts(scripts, root, hooks).ToList();
        // Every part, a waiting one too, so a file with a part that can't be recorded stops before any of its parts runs.
        if (parts.FirstOrDefault(p => p.Record.Length > MaxRecordName) is { } tooLong)
        {
            throw new DeploymentFailedException(
                $"{tooLong.File}: its path is too long to record; keep it under {MaxRecordName - tooLong.Record.Length + tooLong.Name.Length} characters.");
        }

        if (parts.FirstOrDefault(p => p.Slot != Slot.Data && recorded.TryGetValue(p.Record, out var hash) && !p.Unchanged(hash)) is { } changed)
        {
            throw new DeploymentFailedException($"{changed.File} changed after it ran. A one-off never changes once it has run anywhere; write a new one.");
        }

        var pending = parts.Where(p => !recorded.TryGetValue(p.Record, out var hash) || (p.Slot == Slot.Data && !p.Unchanged(hash))).ToList();
        // A hook's parts wait for a deployment that runs it.
        var waiting = pending.Where(p => p.Slot == Slot.Hook && !runHooks.Contains(p.Section!)).ToList();
        pending = [.. pending.Except(waiting)];
        foreach (var part in waiting.OrderBy(p => hooks.IndexOf(p.Section!)).ThenBy(p => p.Name, StringComparer.Ordinal))
        {
            report?.AddWaiting(part.Section!, part.Name);
        }

        var rehash = parts.Where(p => recorded.TryGetValue(p.Record, out var hash) && hash != p.Hash && p.Unchanged(hash)).ToList();
        if (pending.Count > 0 || older.Count > 0 || rehash.Count > 0)
        {
            // Inside the deployment's one transaction: renamed records, then rehashed ones, and pre parts right after it
            // starts, the others right before it ends.
            var (begin, end) = Transaction(context.PlanHandle, steps);
            var pre = begin.Next;
            foreach (var (olderName, newName, hash) in older.OrderBy(record => record.Older, StringComparer.Ordinal))
            {
                AddBefore(context.PlanHandle, pre, new DeploymentScriptStep([Rename(olderName, newName, hash)]));
                report?.AddRename(olderName, newName);
            }

            foreach (var part in rehash.OrderBy(p => p.Record, StringComparer.Ordinal))
            {
                AddBefore(context.PlanHandle, pre, new DeploymentScriptStep([Rehash(part.Record, recorded[part.Record], part.Hash)]));
                report?.AddRehash(part.Record);
            }

            var order = pending
                .OrderBy(p => p.Slot)
                .ThenBy(p => p.Slot == Slot.Hook ? hooks.IndexOf(p.Section!) : 0)
                .ThenBy(p => p.Name, StringComparer.Ordinal);
            foreach (var part in order)
            {
                AddBefore(context.PlanHandle, part.Slot == Slot.Before ? pre : end, new DeploymentScriptStep(Batches(part)));
                report?.Add(new DataScriptPart(Enum.Parse<DataScriptSlot>(part.Slot.ToString()), part.Name, part.Slot == Slot.Hook ? part.Section : null));
            }
        }

        RequireAllInTransaction(context.PlanHandle);
    }

    /// <summary>
    /// The steps that start and end the deployment's transaction: DacFx's (IncludeTransactionalScripts), or, in a
    /// plan with no schema changes, where DacFx opens none, a pair of its own around the pre- and post-deployment
    /// slots.
    /// </summary>
    private (DeploymentStep Begin, DeploymentStep End) Transaction(DeploymentPlanHandle plan, List<DeploymentStep> steps)
    {
        if (steps.OfType<SqlBeginTransactionStep>().FirstOrDefault() is { } begin && steps.OfType<SqlEndTransactionStep>().FirstOrDefault() is { } end)
        {
            return (begin, end);
        }

        var ownBegin = new DeploymentScriptStep(["SET XACT_ABORT ON;\nBEGIN TRANSACTION;"]);
        var ownEnd = new DeploymentScriptStep(["COMMIT TRANSACTION;"]);
        AddBefore(plan, steps.OfType<EndPreDeploymentScriptStep>().Single(), ownBegin);
        AddBefore(plan, steps.OfType<EndPostDeploymentScriptStep>().Single(), ownEnd);
        return (ownBegin, ownEnd);
    }

    /// <summary>
    /// Whether a step only frames the deployment (its script's header and settings, USE, messages, section markers), so it
    /// may run outside the transaction. DacFx writes the changes themselves as element steps; these aren't.
    /// </summary>
    private static bool IsFraming(DeploymentStep step) => step is DeploymentScriptStep or DeploymentScriptDomStep or SqlChangeDatabaseStep
        or SqlPrintStep or EmptyStep or BeginPreDeploymentScriptStep or EndPreDeploymentScriptStep or BeginPostDeploymentScriptStep
        or EndPostDeploymentScriptStep or SqlBeginPreservationStep or SqlEndPreservationStep or SqlBeginDropsStep or SqlEndDropsStep
        or SqlBeginAltersStep or SqlEndAltersStep or SqlBeginTransactionStep or SqlEndTransactionStep;

    /// <summary>Refuses a plan with a change outside its transaction, which a failure further on wouldn't undo.</summary>
    private static void RequireAllInTransaction(DeploymentPlanHandle plan)
    {
        var inside = false;
        var outside = new List<string>();
        for (var step = plan.Head; step != null; step = step.Next)
        {
            inside = step switch
            {
                SqlBeginTransactionStep => true,
                SqlEndTransactionStep => false,
                _ => inside,
            };
            if (!inside && !IsFraming(step))
            {
                outside.Add(string.Join(" ", step.GenerateTSQL()).Trim() is var sql && sql.Length > 80 ? sql[..80] + "..." : sql);
            }
        }

        if (outside.Count > 0)
        {
            throw new DeploymentFailedException(
                "These changes would run outside the deployment's transaction, so a failure wouldn't undo them; " +
                $"check IncludeTransactionalScripts in the publish profile:\n{string.Join("\n", outside)}");
        }
    }

    /// <summary>The names a comma-separated argument lists; none without it.</summary>
    private static List<string> Names(IDictionary<string, string> arguments, string name) =>
        arguments.TryGetValue(name, out var names) ? [.. names.Split(',', StringSplitOptions.RemoveEmptyEntries)] : [];

    private static bool IsRecord(TSqlObject? element) =>
        element?.ObjectType == ExtendedProperty.TypeClass && DataScriptRecord.IsRecord(element.Name.Parts[^1]);

    /// <summary>Renames a record named the older way, keeping its value; one already renamed is left as it is.</summary>
    private static string Rename(string older, string name, string hash) =>
        $"""
        EXEC sys.sp_dropextendedproperty @name = N'{older.Replace("'", "''")}';
        IF NOT EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = N'{name.Replace("'", "''")}')
            EXEC sys.sp_addextendedproperty @name = N'{name.Replace("'", "''")}', @value = N'{hash}';
        """;

    /// <summary>
    /// Rewrites a record's hash while it still holds the <paramref name="older"/> one this plan read; it runs after the
    /// renames, so the record has its name by then.
    /// </summary>
    private static string Rehash(string name, string older, string hash) =>
        $"""
        IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = N'{name.Replace("'", "''")}' AND CAST(value AS NVARCHAR(4000)) = N'{older}')
            EXEC sys.sp_updateextendedproperty @name = N'{name.Replace("'", "''")}', @value = N'{hash}';
        """;

    /// <summary>An extended property's value as the model holds it, a string literal (N'...'), without the quotes.</summary>
    private static string Unquote(string literal) =>
        literal.StartsWith("N'", StringComparison.Ordinal) ? literal[2..^1].Replace("''", "'") : literal.Trim('\'');

    /// <summary>
    /// The scripts' parts: reference data whole, one-offs by their sections. <paramref name="root"/>, the project's
    /// folder, is what messages give a script's path from; <paramref name="hooks"/> are the project's own.
    /// </summary>
    private static IEnumerable<Part> Parts(IReadOnlyList<DataScript> scripts, string root, List<string> hooks)
    {
        foreach (var script in scripts.Where(s => s.Kind == DataScriptKind.ReferenceData).OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            var bytes = File.ReadAllBytes(script.Path);
            yield return new Part(
                Relative(root, script.Path), script.Kind, script.Name, null, Slot.Data, DataScriptRecord.Hash(bytes), DataScriptRecord.OlderHashes(bytes),
                Text(script.Path));
        }

        foreach (var script in scripts.Where(s => s.Kind == DataScriptKind.Migration).OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            var file = Relative(root, script.Path);
            RequireDated(file);
            var bytes = File.ReadAllBytes(script.Path);
            var (hash, olderHashes) = (DataScriptRecord.Hash(bytes), DataScriptRecord.OlderHashes(bytes));
            foreach (var (section, sql) in Sections(file, Text(script.Path), hooks))
            {
                var slot = section switch
                {
                    "pre" => Slot.Before,
                    "post" => Slot.After,
                    _ => Slot.Hook,
                };
                yield return new Part(file, script.Kind, script.Name, section, slot, hash, olderHashes, sql);
            }
        }
    }

    /// <summary>One-offs run in file name order, so each name starts with the date: <c>yyyyMMdd-</c>.</summary>
    private static void RequireDated(string file)
    {
        var name = Path.GetFileName(file);
        if (name.Length < 10 || name[8] != '-'
            || !DateTime.TryParseExact(name[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            throw new DeploymentFailedException($"{file}: name one-offs <yyyyMMdd>-<what>.sql (such as 20261120-backfill-client-defaults.sql), so they run in date order.");
        }
    }

    /// <summary>
    /// A one-off's parts: ("post", everything) without directives, else each directive's section: pre, then post, then
    /// any of the project's <paramref name="hooks"/>, each at most once.
    /// </summary>
    private static List<(string Section, string Sql)> Sections(string file, string text, List<string> hooks)
    {
        var directives = Directive().Matches(text);
        if (directives.Count == 0)
        {
            return [("post", text)];
        }

        var head = text[..directives[0].Index];
        if (head.Split('\n').Any(line => line.Trim().Length > 0 && !line.TrimStart().StartsWith("--", StringComparison.Ordinal)))
        {
            throw new DeploymentFailedException($"{file}: only comments may come before its first --# line.");
        }

        var sections = new List<(string Section, string Sql)>();
        for (var i = 0; i < directives.Count; i++)
        {
            var section = directives[i].Groups["directive"].Value.Trim();
            var valid = section switch
            {
                "pre" => sections.Count == 0,
                "post" => sections.TrueForAll(s => s.Section == "pre"),
                _ => hooks.Contains(section) && !sections.Exists(s => s.Section == section),
            };
            if (!valid)
            {
                var then = hooks.Count == 0 ? "" : $", then --# <hook> for any of the project's hooks ({string.Join(", ", hooks)})";
                throw new DeploymentFailedException(
                    $"{file}: \"--#{directives[i].Groups["directive"].Value}\" isn't valid here. A one-off may have --# pre, then --# post{then}, each at most once.");
            }

            var start = directives[i].Index + directives[i].Length;
            var end = i + 1 < directives.Count ? directives[i + 1].Index : text.Length;
            sections.Add((section, text[start..end]));
        }

        return sections;
    }

    /// <summary>A script's text with each "\r\n" as "\n", as its record hashes it, so checkouts with either line endings run the same SQL.</summary>
    private static string Text(string path) => File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string Relative(string root, string file) => Path.GetRelativePath(root, file).Replace('\\', '/');

    /// <summary>The part's batches, then the batch that records it; the deployment's transaction holds them.</summary>
    private static List<string> Batches(Part part)
    {
        var name = part.Record.Replace("'", "''");
        var label = (part.File + (part.Section is null ? "" : $" ({part.Section})")).Replace("'", "''");
        return
        [
            $"PRINT N'Running {label}...';",
            .. Go().Split(part.Sql).Where(batch => !string.IsNullOrWhiteSpace(batch)),
            $"""
            IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = N'{name}')
                EXEC sys.sp_updateextendedproperty @name = N'{name}', @value = N'{part.Hash}';
            ELSE
                EXEC sys.sp_addextendedproperty @name = N'{name}', @value = N'{part.Hash}';
            """,
        ];
    }
}
