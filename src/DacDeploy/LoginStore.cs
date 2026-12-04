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
/// Windows, Secret Service on Linux. A login is saved under its server's URL, <c>sqlserver://host:port/instance</c>, so
/// every environment on that server finds it: in the <c>dacdeploy</c> namespace, and the read-only login in
/// <c>dacdeploy-read-only</c>.
/// </summary>
/// <param name="open">Opens the credential store's namespace with the given name.</param>
public sealed class OsLoginStore(Func<string, ICredentialStore> open) : ILoginStore
{
    // Opened on first use, so commands that read no login never touch the store.
    private readonly Lazy<ICredentialStore> logins = new(() => open("dacdeploy"));
    private readonly Lazy<ICredentialStore> readOnlyLogins = new(() => open("dacdeploy-read-only"));

    public OsLoginStore() : this(CredentialManager.Create) { }

    public Login? Get(string server, bool readOnly) =>
        ServerName.Url(server) is { } url && Store(readOnly).Get(Service(url), account: null) is { } credential
            ? new Login(credential.Account, credential.Password)
            : null;

    /// <exception cref="ToolException">The server's name has no network address to save the login under.</exception>
    public void Save(string server, bool readOnly, Login login)
    {
        var url = ServerName.Url(server) ?? throw new ToolException(
            $"Can't save a login for {server}: name the server by its network address, such as localhost, or configure the environment's {(readOnly ? "ReadOnlyUser and ReadOnlyPassword" : "User and Password")}.");
        var store = Store(readOnly);
        var service = Service(url);
        // The store keys entries by user name too: drop the ones saved before, so only this login is found.
        foreach (var account in store.GetAccounts(service).Where(account => account != login.User))
        {
            store.Remove(service, account);
        }

        store.AddOrUpdate(service, login.User, login.Password);
    }

    private ICredentialStore Store(bool readOnly) => (readOnly ? readOnlyLogins : logins).Value;

    // Without the empty path's slash, as the URL is written: sqlserver://localhost:1433.
    private static string Service(Uri url) => url.AbsoluteUri.TrimEnd('/');
}
