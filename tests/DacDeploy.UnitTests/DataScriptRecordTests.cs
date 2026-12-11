using System.Security.Cryptography;
using System.Text;

namespace DacDeploy.UnitTests;

/// <summary>
/// How a data script's record on the database is named: after the script's kind and its path inside its folder, never
/// after where the folder is, so the folder can move; and how a record named the older way translates. And what it
/// holds: the file's hash, the same from a checkout with either line endings.
/// </summary>
public sealed class DataScriptRecordTests
{
    [Theory]
    [InlineData(DataScriptKind.ReferenceData, "Settings.sql", null, "dacdeploy:data:Settings.sql")]
    [InlineData(DataScriptKind.ReferenceData, "lookups/Countries.sql", null, "dacdeploy:data:lookups/Countries.sql")]
    [InlineData(DataScriptKind.Migration, "20990101-backfill.sql", "pre", "dacdeploy:migration:20990101-backfill.sql#pre")]
    [InlineData(DataScriptKind.Migration, "20990101-backfill.sql", "post", "dacdeploy:migration:20990101-backfill.sql#post")]
    public void Name_IsTheKindAndThePathInsideItsFolder(DataScriptKind kind, string path, string? section, string record) =>
        DataScriptRecord.Name(kind, path, section).Should().Be(record);

    [Theory]
    [InlineData("DataScripts:Data/Settings.sql", "dacdeploy:data:Settings.sql")]
    [InlineData("DataScripts:Migrations/20990101-backfill.sql#pre", "dacdeploy:migration:20990101-backfill.sql#pre")]
    [InlineData("DataScripts:Migrations/20990101-backfill.sql#post", "dacdeploy:migration:20990101-backfill.sql#post")]
    public void ARecordNamedTheOlderWay_TranslatesExactly(string older, string record) =>
        DataScriptRecord.FromOlderName(older).Should().Be(record);

    [Theory]
    [InlineData("DataScripts:Elsewhere/Settings.sql")]
    [InlineData("dacdeploy:data:Settings.sql")]
    [InlineData("MS_Description")]
    public void ANameThatIsntAnOlderRecord_DoesntTranslate(string name) =>
        DataScriptRecord.FromOlderName(name).Should().BeNull();

    [Theory]
    [InlineData("dacdeploy:data:Settings.sql", true)]
    [InlineData("dacdeploy:migration:20990101-backfill.sql#post", true)]
    [InlineData("DataScripts:Data/Settings.sql", true)]
    [InlineData("MS_Description", false)]
    public void IsRecord_KnowsBothForms(string name, bool isRecord) =>
        DataScriptRecord.IsRecord(name).Should().Be(isRecord);

    [Fact]
    public void Hash_IsTheSameWithEitherLineEndings() =>
        DataScriptRecord.Hash(Bytes("SELECT 1;\r\nGO\r\n")).Should().Be(DataScriptRecord.Hash(Bytes("SELECT 1;\nGO\n")));

    [Fact]
    public void Hash_OfAFileWithNewlineLineEndings_IsTheSha256OfItsBytes()
    {
        var file = Bytes("SELECT 1;\nGO\n");

        DataScriptRecord.Hash(file).Should().Be(Sha256(file));
    }

    [Theory]
    [InlineData("SELECT 1;\nGO\n")]
    [InlineData("SELECT 1;\r\nGO\r\n")]
    [InlineData("SELECT 1;\r\nGO\n")]
    public void OlderHashes_AreTheFilesBytesFromACheckoutWithEitherLineEndings(string text)
    {
        var file = Bytes(text);

        DataScriptRecord.OlderHashes(file).Should().Contain(
            [Sha256(file), Sha256(Bytes(text.ReplaceLineEndings("\n"))), Sha256(Bytes(text.ReplaceLineEndings("\r\n")))]);
    }

    [Fact]
    public void AFileWithANulByte_IsHashedAsItsBytes()
    {
        // UTF-16, where the bytes of "\r\n" can be halves of other characters: U+0A0D is 0D 0A.
        var file = Encoding.Unicode.GetBytes("SELECT N'਍';\r\n");

        DataScriptRecord.Hash(file).Should().Be(Sha256(file));
        DataScriptRecord.OlderHashes(file).Should().BeEquivalentTo([Sha256(file)]);
    }

    [Fact]
    public void OlderHashes_OfAnEditedFile_DontHoldTheOriginals()
    {
        var original = Bytes("SELECT 1;\r\nGO\r\n");

        DataScriptRecord.OlderHashes(Bytes("SELECT 2;\r\nGO\r\n")).Should().NotContain(Sha256(original));
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
