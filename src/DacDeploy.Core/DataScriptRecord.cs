using System.Security.Cryptography;
using System.Text;

namespace DacDeploy;

/// <summary>What a data script is: reference data, run again whenever it changes, or a one-off, run once.</summary>
public enum DataScriptKind
{
    ReferenceData,
    Migration,
}

/// <summary>A data script: its kind, its path inside its folder (what its record names), and where the file is.</summary>
public sealed record DataScript(DataScriptKind Kind, string Name, string Path)
{
    /// <summary>
    /// The scripts a project that declares none has: <c>Data/*.sql</c> (reference data) or <c>Migrations/*.sql</c>
    /// (one-offs) in <paramref name="projectDirectory"/>, without subfolders, by name.
    /// </summary>
    public static IReadOnlyList<DataScript> Conventional(string projectDirectory, DataScriptKind kind)
    {
        var folder = System.IO.Path.Combine(projectDirectory, kind == DataScriptKind.ReferenceData ? "Data" : "Migrations");
        return Directory.Exists(folder)
            ? [.. Directory.GetFiles(folder, "*.sql").Order(StringComparer.Ordinal).Select(file => new DataScript(kind, System.IO.Path.GetFileName(file), file))]
            : [];
    }
}

/// <summary>
/// The name of a data script's record on the database, an extended property holding the file's hash (<see cref="Hash"/>):
/// the script's kind and its path inside its folder (<c>dacdeploy:data:Settings.sql</c>,
/// <c>dacdeploy:migration:20990101-backfill.sql#pre</c>), never where the folder is, so the folder can move.
/// </summary>
public static class DataScriptRecord
{
    public const string Prefix = "dacdeploy:";

    /// <summary>The prefix of records named the older way, after the script's path from the project's folder.</summary>
    public const string OlderPrefix = "DataScripts:";

    private const string DataKind = "data:";
    private const string MigrationKind = "migration:";

    // The folders the older names count from: always these, next to the project.
    private const string OlderData = OlderPrefix + "Data/";
    private const string OlderMigrations = OlderPrefix + "Migrations/";

    /// <summary>The record of <paramref name="path"/> (inside its folder), or of one part of a one-off.</summary>
    public static string Name(DataScriptKind kind, string path, string? section) =>
        Prefix + (kind == DataScriptKind.ReferenceData ? DataKind : MigrationKind) + path + (section is null ? "" : "#" + section);

    /// <summary>
    /// The record a record named the older way stands for (<c>DataScripts:Data/Settings.sql</c> is
    /// <c>dacdeploy:data:Settings.sql</c>), or null when <paramref name="name"/> isn't one.
    /// </summary>
    public static string? FromOlderName(string name)
    {
        if (name.StartsWith(OlderData, StringComparison.Ordinal))
        {
            return Prefix + DataKind + name[OlderData.Length..];
        }

        return name.StartsWith(OlderMigrations, StringComparison.Ordinal) ? Prefix + MigrationKind + name[OlderMigrations.Length..] : null;
    }

    /// <summary>Whether an extended property is a data script's record, of either form.</summary>
    public static bool IsRecord(string name) =>
        name.StartsWith(Prefix, StringComparison.Ordinal) || name.StartsWith(OlderPrefix, StringComparison.Ordinal);

    /// <summary>
    /// What a record holds: the SHA-256 of <paramref name="file"/> with each "\r\n" as "\n", so checkouts with either
    /// line endings record the same. A file with "\n" line endings, or with a NUL byte, hashes as its bytes do.
    /// </summary>
    public static string Hash(byte[] file) => Sha256(WithNewlines(Latin1(file)));

    /// <summary>
    /// What dacdeploy 0.2.1 and earlier recorded for <paramref name="file"/>, the SHA-256 of its bytes, from any
    /// checkout: as it is, with "\n" line endings, or with "\r\n". A record holding one stands for the same file.
    /// </summary>
    public static IReadOnlySet<string> OlderHashes(byte[] file)
    {
        var bytes = Latin1(file);
        var newlines = WithNewlines(bytes);
        return new HashSet<string>(StringComparer.Ordinal)
        {
            Sha256(bytes), Sha256(newlines), Sha256(WithCrLf(newlines)),
        };
    }

    // Line endings are converted on the bytes, as git does: Latin-1 reads each byte as the char of the same value and
    // writes it back, whatever the file's encoding.
    private static string Latin1(byte[] file) => Encoding.Latin1.GetString(file);

    private static string WithNewlines(string bytes) =>
        Converts(bytes) ? bytes.Replace("\r\n", "\n", StringComparison.Ordinal) : bytes;

    private static string WithCrLf(string bytes) => Converts(bytes) ? bytes.Replace("\n", "\r\n", StringComparison.Ordinal) : bytes;

    /// <summary>
    /// Whether a checkout converts the file's line endings: as git does, not when it has a NUL byte, as a file in UTF-16
    /// does, where the bytes of "\r\n" can be halves of other characters.
    /// </summary>
    private static bool Converts(string bytes) => !bytes.Contains('\0', StringComparison.Ordinal);

    private static string Sha256(string bytes) => Convert.ToHexString(SHA256.HashData(Encoding.Latin1.GetBytes(bytes)));
}
