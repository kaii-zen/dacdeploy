# dacdeploy

Plans and applies a SQL Server database project (`.sqlproj`) to a database, with DacFx. `dacdeploy plan` shows what
applying would change and can save that plan for review. `dacdeploy apply` then applies exactly the plan you reviewed,
and refuses it if the database or the project changed since.

On top of what a plain DacFx publish does:

- **Saved plans are checked.** A saved plan holds the SQL and a fingerprint of DacFx's deployment plan. `apply` plans
  again and stops before running anything unless the fingerprint matches. A plan edited after it was saved, or made for
  another database, is refused.
- **Nothing outside the project is dropped by accident.** Objects and columns the database has and the project doesn't
  are kept and listed in every plan. A kept `NOT NULL` column without a default is made nullable, so inserts that leave
  it out keep working. `--prune` drops them, in a plan of its own once nothing else is pending.
- **Data scripts run in the same deployment.** `Data/*.sql` (reference data) runs again whenever the file changes;
  `Migrations/*.sql` (one-offs) runs once. A one-off can split into a part that runs before the schema changes
  (`--# pre`) and one that runs after (`--# post`), and hold parts that wait for a later moment of the release, which
  the project declares as its own hooks. Each run is recorded on the database, so the plan lists only the scripts still
  to run.
- **All or nothing.** Schema changes and data scripts run in one transaction: a failure leaves the database as it was.
- **Logins stay out of files.** `dacdeploy login` saves them in your OS credential store (Keychain, Windows Credential
  Manager, Secret Service).

## Install

```sh
dotnet tool install --global dacdeploy
```

Or pin it per repository with a [local tool manifest](https://learn.microsoft.com/dotnet/core/tools/local-tools-how-to-use),
or with [mise](https://mise.jdx.dev): `mise use dotnet:dacdeploy`.

dacdeploy needs .NET 8 or later, and the .NET SDK to build your project.

## Set up a project

Put a `dacdeploy.json` next to your `.sqlproj`, naming the databases you deploy to:

```json
{
  "Environments": {
    "prod": { "Server": "db.example.com", "Database": "Shop" },
    "test": { "Server": "db-test.example.com", "Database": "ShopTest", "Variables": { "OtherDb": "OtherTest" } }
  }
}
```

dacdeploy works on the `dacdeploy.json` in the current folder or the nearest folder above it. It also reads:

| Setting          | Default                                  |
| ---------------- | ---------------------------------------- |
| `Project`        | the one `.sqlproj` next to dacdeploy.json |
| `PublishProfile` | the project's name with `.publish.xml`    |
| `Hooks`          | none (see [Hooks](#hooks))                |

Paths are relative to `dacdeploy.json`. An environment's `Variables` are the SQLCMD variables to deploy with.

The publish profile holds how the project deploys. dacdeploy adds its own deployment contributors to it, and needs it
to set `IncludeTransactionalScripts`, so data scripts run in the deployment's transaction:

```xml
<Project ToolsVersion="Current" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
  <PropertyGroup>
    <IncludeTransactionalScripts>True</IncludeTransactionalScripts>
  </PropertyGroup>
</Project>
```

Data scripts are reference data, run again whenever a file changes, and one-offs, run once. They're `Data/*.sql` and
`Migrations/*.sql` next to the project, unless the project declares its own as `ReferenceData` and `Migration` items.
Name one-offs after the date they're written, `20261120-backfill-totals.sql`, so they run in order. An SDK-style
project builds every `.sql` file under its folder, so leave the data scripts out of the build, and the plans you save
there too:

```xml
<ItemGroup>
  <Build Remove="Data/**;Migrations/**;**/*.plan.sql" />
  <ReferenceData Include="Data/**/*.sql" />
  <Migration Include="Migrations/*.sql" />
</ItemGroup>
```

Each script's record on the database names its kind and its path under the item's wildcard
(`dacdeploy:data:lookups/Countries.sql`), so moving a folder changes no record. A record named the way dacdeploy 0.1
named them (`DataScripts:Data/Countries.sql`) is renamed by the next deploy, which lists it in its plan.

A script runs, and its record holds its SHA-256, with its `\r\n` line endings read as `\n`, so a checkout on Windows
and one on macOS or Linux agree. dacdeploy 0.2.1 and earlier hashed the file's bytes, line endings included; the next
deploy rehashes such a record, and lists it in its plan, without running its script again.

### Hooks

A one-off's `pre` and `post` parts run inside `apply`, around the schema changes. Some data changes have to wait for a
later moment of the release, one only the release knows, such as once the new version of an application is live
everywhere. When a deploy doesn't stop the application, the previous version keeps running on the new database until
then, and undoes a repair run by `apply` for every row it writes in the meantime.

Declare those moments in `dacdeploy.json` as the project's own hooks, in the order a release reaches them. Their names
are ASCII letters, digits, `-`, `_` and `.`:

```json
{
  "Hooks": ["after-release", "stable"]
}
```

A one-off's part for a hook waits for it:

```sql
-- Totals were stored without tax until this release.

--# after-release
UPDATE dbo.[Order] SET Total = Subtotal + Tax WHERE Total <> Subtotal + Tax;
```

`plan` and `apply` leave it pending, and list it under the migrations waiting for their hook. Once the moment comes,
run the hook:

```sh
dacdeploy plan -E prod --hook after-release --out after-release.plan.sql
dacdeploy apply -E prod --plan after-release.plan.sql
```

A hook's plan runs every part still waiting for that hook, by file name, in one transaction, and records each one as it
records a `pre` or `post` part. It's refused while anything else is pending, other hooks' parts aside, so it can't run
ahead of the release's own `apply`.

- A one-off holds each part at most once: `pre`, then `post`, then its hooks' parts. It may hold only a hook's part.
- A part for a hook the project doesn't declare stops the plan, so a typo can't leave a part waiting for a hook nobody
  runs. So does a hook named like one of dacdeploy's own (`pre`, `post`), so a hook never changes meaning when a later
  dacdeploy adds one of its own.
- By the time a hook runs, the new version may have been live for a while. Write its parts to find what needs fixing
  from the data, and to leave alone what the new version wrote.
- `--hook` runs every part waiting for that hook, whichever release brought it: roll releases out one at a time, so a
  release's parts don't run before that release is live.

An application that knows when a hook's moment has come can run it itself, with the `DacDeploy.Core` package (see
[In tests](#in-tests)): `deployer.Apply(target, deployer.Plan(target, hook: "after-release"))`, the deployer's
`DeploymentFiles` declaring the project's hooks.

### Your own environments, and environment variables

Each source overrides the one before: `dacdeploy.json`, then your user secrets, then environment variables prefixed
`DACDEPLOY_`. User secrets work as in any .NET project: give the project a `<UserSecretsId>` once, then add a local
database to yours:

```sh
dotnet user-secrets init --project <project folder>
dotnet user-secrets set "Environments:dev:Server" "localhost,1433" --project <project folder>
dotnet user-secrets set "Environments:dev:Database" "Shop" --project <project folder>
```

`dacdeploy environments` lists every environment, whichever source defines it, with its server, database and
variables, the sources that set it, and whether each of its logins is configured, saved or missing; it never shows a
password.

In CI, configure one with variables: `DACDEPLOY_Environments__ci__Server`, `DACDEPLOY_Environments__ci__User`,
`DACDEPLOY_Environments__ci__Password`.

### Logins

An environment's login comes from its `User` and `Password`, or from your OS credential store:

```sh
dacdeploy login -E prod --read-only   # used by plan and extract
dacdeploy login -E prod               # the login that can write, used by apply
```

Logins are saved per server, so every environment on that server uses them. `plan` and `extract` prefer the read-only
login and fall back to the one that can write. A login is saved under its server's network address, so a server named
`(local)` or `(localdb)\…` needs its address instead, such as `localhost`, or a configured `User` and `Password`.

## Use

```sh
dacdeploy plan -E prod --out release.plan.sql   # build the project, show the plan, save it
dacdeploy apply -E prod --plan release.plan.sql # apply the reviewed plan
```

Without `--plan`, `apply` plans, shows the plan and asks before applying; `--yes` applies without asking.

| Command   | Options                                                                        |
| --------- | ------------------------------------------------------------------------------ |
| `plan`    | `--out <file>`, `--exit-code` (exit 2 when there are changes), `--prune`, `--hook <name>`, `--verbose` |
| `apply`   | `--plan <file>`, `--yes`, `--prune`, `--hook <name>`, `--verbose`              |
| `extract` | `--write` (replace the project's `Schema/dbo` with the database's schema), `--verbose` |
| `login`   | `--read-only`                                                                  |
| `environments` | lists the environments, where each is defined, and which logins it has, without connecting |

Every command but `environments` takes `-E <environment>`. `dacdeploy <command> --help` describes each one.

## In tests

The `DacDeploy.Core` package holds what dacdeploy deploys with, for test fixtures that deploy a project the way
dacdeploy does:

```csharp
var deployer = new Deployer(new DeploymentFiles(dacpacPath, profilePath, projectDirectory));
deployer.Deploy(new DeploymentTarget("test", server, database, variables, user, password));
```

For a project with hooks, declare them, and include their parts to get the database in its final state at once:

```csharp
var deployer = new Deployer(new DeploymentFiles(dacpacPath, profilePath, projectDirectory) { Hooks = ["after-release", "stable"] });
deployer.Deploy(target, includeHooks: true); // every hook's parts run last, hook by hook
```

## Releases

Commit messages follow [Conventional Commits](https://www.conventionalcommits.org): a `fix:` releases a patch version,
a `feat:` a minor one, and a breaking change (`feat!:`, or a `BREAKING CHANGE:` footer) a major one. To release, run
the CI workflow on `main` from the Actions tab (`gh workflow run ci.yml --ref main`): it tests, then semantic-release
tags the version, publishes both packages to nuget.org and writes the GitHub release.
