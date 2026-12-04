using GitCredentialManager;

namespace DacDeploy.UnitTests;

/// <summary>Logins saved and found again through <see cref="OsLoginStore"/>, on a store that works as Windows' does.</summary>
public class LoginStoreTests
{
    private readonly WindowsCredentials credentials = new();
    private readonly OsLoginStore logins;

    public LoginStoreTests() => logins = new OsLoginStore(credentials.Open);

    [Theory]
    [InlineData("db.example.com", "dacdeploy:sqlserver://db.example.com")]
    [InlineData("localhost,1433", "dacdeploy:sqlserver://localhost:1433")]
    [InlineData(@"host\instance", "dacdeploy:sqlserver://host/instance")]
    [InlineData(@"host\instance,50000", "dacdeploy:sqlserver://host:50000/instance")]
    [InlineData("tcp:DB.example.com,1433", "dacdeploy:sqlserver://db.example.com:1433")]
    [InlineData("[::1],1433", "dacdeploy:sqlserver://[::1]:1433")]
    [InlineData(".", "dacdeploy:sqlserver://.")]
    public void Save_NamesTheLoginByItsServersUrl(string server, string name)
    {
        logins.Save(server, readOnly: false, new Login("deployer", "secret"));

        credentials.Names.Should().Equal(name);
    }

    [Fact]
    public void Save_TheReadOnlyLogin_NamesItInItsOwnNamespace()
    {
        logins.Save("localhost,1433", readOnly: true, new Login("reader", "secret"));

        credentials.Names.Should().Equal("dacdeploy-read-only:sqlserver://localhost:1433");
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost,1433")]
    [InlineData(@"host\instance")]
    [InlineData(".")]
    public void Get_ASavedLogin_GivesItBack(string server)
    {
        logins.Save(server, readOnly: false, new Login("deployer", "secret"));
        logins.Save(server, readOnly: true, new Login("reader", "secret too"));

        logins.Get(server, readOnly: false).Should().Be(new Login("deployer", "secret"));
        logins.Get(server, readOnly: true).Should().Be(new Login("reader", "secret too"));
    }

    [Fact]
    public void Get_EachServerAndRole_GivesItsOwnLogin()
    {
        string[] servers = [".", "read-only", "localhost", "localhost,1433", @"localhost\instance"];
        bool[] roles = [false, true];
        foreach (var server in servers)
        {
            foreach (var readOnly in roles)
            {
                logins.Save(server, readOnly, new Login($"{server} {readOnly}", "secret"));
            }
        }

        foreach (var server in servers)
        {
            foreach (var readOnly in roles)
            {
                logins.Get(server, readOnly).Should().Be(new Login($"{server} {readOnly}", "secret"), $"{server} (read-only: {readOnly})");
            }
        }
    }

    [Fact]
    public void Get_TheReadOnlyLogin_IsNeverTheLoginThatCanWrite()
    {
        logins.Save("localhost,1433", readOnly: false, new Login("deployer", "secret"));

        logins.Get("localhost,1433", readOnly: true).Should().BeNull();
    }

    [Fact]
    public void Save_AnotherUser_ReplacesTheLoginSavedBefore()
    {
        logins.Save("localhost,1433", readOnly: false, new Login("deployer", "secret"));
        logins.Save("localhost,1433", readOnly: false, new Login("other", "other secret"));

        logins.Get("localhost,1433", readOnly: false).Should().Be(new Login("other", "other secret"));
        credentials.Names.Should().ContainSingle();
    }

    [Theory]
    [InlineData("(local)")]
    [InlineData(@"(localdb)\MSSQLLocalDB")]
    public void Save_AServerWithoutANetworkAddress_SaysToNameItsAddress(string server)
    {
        var save = () => logins.Save(server, readOnly: false, new Login("deployer", "secret"));

        save.Should().Throw<ToolException>().WithMessage($"Can't save a login for {server}: *localhost*");
        credentials.Names.Should().BeEmpty();
    }

    [Fact]
    public void Get_AServerWithoutANetworkAddress_FindsNoLogin() =>
        logins.Get("(local)", readOnly: false).Should().BeNull();

    /// <summary>
    /// Credential Manager on Windows, as Git Credential Manager uses it, in memory: an entry is named by its namespace
    /// and an absolute URI, and a lookup finds the entries in its namespace whose URI has the same scheme, host, port
    /// and path.
    /// </summary>
    private sealed class WindowsCredentials
    {
        private readonly List<(string Namespace, Uri Service, string Account, string Secret)> entries = [];

        public IEnumerable<string> Names => entries.Select(entry => $"{entry.Namespace}:{entry.Service.OriginalString}");

        public ICredentialStore Open(string @namespace) => new Store(this, @namespace);

        private sealed class Store(WindowsCredentials credentials, string @namespace) : ICredentialStore
        {
            public IList<string> GetAccounts(string service) => [.. Matching(service, account: null).Select(entry => entry.Account)];

            public ICredential? Get(string service, string? account) =>
                Matching(service, account).Select(entry => new Credential(entry.Account, entry.Secret)).FirstOrDefault();

            public void AddOrUpdate(string service, string account, string secret)
            {
                var name = new Uri(service, UriKind.Absolute);
                credentials.entries.RemoveAll(entry => Same(entry, name) && entry.Account == account);
                credentials.entries.Add((@namespace, name, account, secret));
            }

            public bool Remove(string service, string account)
            {
                var matching = Matching(service, account);
                return credentials.entries.RemoveAll(matching.Contains) > 0;
            }

            private List<(string Namespace, Uri Service, string Account, string Secret)> Matching(string service, string? account) =>
                Uri.TryCreate(service, UriKind.Absolute, out var name)
                    ? [.. credentials.entries.Where(entry => Same(entry, name) && (account is null || entry.Account == account))]
                    : [];

            private bool Same((string Namespace, Uri Service, string Account, string Secret) entry, Uri name) =>
                entry.Namespace == @namespace
                && string.Equals(entry.Service.Scheme, name.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.Service.Host, name.Host, StringComparison.OrdinalIgnoreCase)
                && entry.Service.Port == name.Port
                && string.Equals(entry.Service.AbsolutePath, name.AbsolutePath, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed record Credential(string Account, string Password) : ICredential;
}
