using GitCredentialManager;

namespace DacDeploy.Cli;

/// <summary>Where <c>dacdeploy login</c> saves logins: one per server, and a read-only one apart.</summary>
public interface ILoginStore
{
    Login? Get(string server, bool readOnly);

    void Save(string server, bool readOnly, Login login);
}

/// <summary>
/// The OS credential store, through Git Credential Manager's implementation: Keychain on macOS, Credential Manager on
/// Windows, Secret Service on Linux. Entries are named <c>dacdeploy://login/&lt;server&gt;</c> and
/// <c>dacdeploy://login/&lt;server&gt;/read-only</c>: a login belongs to the server, so every environment on it finds it.
/// </summary>
public sealed class OsLoginStore : ILoginStore
{
    // Opened on first use, so commands that read no login never touch the store.
    private readonly Lazy<ICredentialStore> store;

    public OsLoginStore() => store = new(() => CredentialManager.Create("dacdeploy"));

    /// <summary>Logins kept in <paramref name="store"/> instead of the OS credential store.</summary>
    public OsLoginStore(ICredentialStore store) => this.store = new(store);

    public Login? Get(string server, bool readOnly) =>
        store.Value.Get(Service(server, readOnly), account: null) is { } credential
            ? new Login(credential.Account, credential.Password)
            : null;

    public void Save(string server, bool readOnly, Login login)
    {
        var service = Service(server, readOnly);
        // The store keys entries by user name too: drop the ones saved before, so only this login is found.
        foreach (var account in store.Value.GetAccounts(service).Where(account => account != login.User))
        {
            store.Value.Remove(service, account);
        }

        store.Value.AddOrUpdate(service, login.User, login.Password);
    }

    // Absolute URIs, which Credential Manager requires on Windows. It matches entries by scheme, host, port and path, so
    // the server goes in the path, escaped, and the read-only login one segment further: "db/read-only" never answers
    // for "db".
    private static string Service(string server, bool readOnly) =>
        $"dacdeploy://login/{Uri.EscapeDataString(server)}{(readOnly ? "/read-only" : "")}";
}
