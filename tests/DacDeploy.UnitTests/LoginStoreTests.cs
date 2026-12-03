using GitCredentialManager;

namespace DacDeploy.UnitTests;

/// <summary>Logins saved and found again through <see cref="OsLoginStore"/>, on a store that names entries as Windows does.</summary>
public class LoginStoreTests
{
    private readonly UriNamedStore store = new();

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost,1433")]
    [InlineData(@"host\instance")]
    public void Get_ASavedLogin_GivesItBack(string server)
    {
        var logins = new OsLoginStore(store);

        logins.Save(server, readOnly: false, new Login("deployer", "secret"));
        logins.Save(server, readOnly: true, new Login("reader", "secret too"));

        logins.Get(server, readOnly: false).Should().Be(new Login("deployer", "secret"));
        logins.Get(server, readOnly: true).Should().Be(new Login("reader", "secret too"));
    }

    [Fact]
    public void Get_TheReadOnlyLogin_IsNeverTheLoginThatCanWrite()
    {
        var logins = new OsLoginStore(store);

        logins.Save("localhost,1433", readOnly: false, new Login("deployer", "secret"));

        logins.Get("localhost,1433", readOnly: true).Should().BeNull();
    }

    [Fact]
    public void Save_AnotherUser_ReplacesTheLoginSavedBefore()
    {
        var logins = new OsLoginStore(store);

        logins.Save("localhost,1433", readOnly: false, new Login("deployer", "secret"));
        logins.Save("localhost,1433", readOnly: false, new Login("other", "other secret"));

        logins.Get("localhost,1433", readOnly: false).Should().Be(new Login("other", "other secret"));
        store.Count.Should().Be(1);
    }

    /// <summary>
    /// Entries in memory, named and matched as Windows Credential Manager does: a name must be an absolute URI, and two
    /// names match when their scheme, host, port and path do.
    /// </summary>
    private sealed class UriNamedStore : ICredentialStore
    {
        private readonly List<(Uri Service, string Account, string Secret)> entries = [];

        public int Count => entries.Count;

        public IList<string> GetAccounts(string service) => Matching(service, account: null).Select(entry => entry.Account).ToList();

        public ICredential? Get(string service, string? account) =>
            Matching(service, account).Select(entry => new Credential(entry.Account, entry.Secret)).FirstOrDefault();

        public void AddOrUpdate(string service, string account, string secret)
        {
            var name = new Uri(service, UriKind.Absolute);
            entries.RemoveAll(entry => Same(entry.Service, name) && entry.Account == account);
            entries.Add((name, account, secret));
        }

        public bool Remove(string service, string account) =>
            entries.RemoveAll(entry => Matching(service, account).Contains(entry)) > 0;

        private List<(Uri Service, string Account, string Secret)> Matching(string service, string? account) =>
            Uri.TryCreate(service, UriKind.Absolute, out var name)
                ? entries.Where(entry => Same(entry.Service, name) && (account is null || entry.Account == account)).ToList()
                : [];

        private static bool Same(Uri a, Uri b) =>
            string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
            && a.Port == b.Port
            && string.Equals(a.AbsolutePath, b.AbsolutePath, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record Credential(string Account, string Password) : ICredential;
}
