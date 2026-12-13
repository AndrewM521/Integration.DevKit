# Integration.DevKit.CredentialMgmt

File-based secret storage encrypted at rest, plus helpers for layering secrets from configuration, environment variables, and your own sources.

## What it is

`Integration.DevKit.CredentialMgmt` ships:

- `FileSecretStore` — a read/write secret store that encrypts each container of secrets on disk using ASP.NET Core Data Protection.
- `ConfigurationSecretReader` — a read-only reader over `IConfiguration` (so env vars, User Secrets, and command-line args all work as secret sources).
- `CompositeSecretReader` — tries several readers in priority order.
- `ImportFrom` — seeds a store from any reader in one call.
- Config-driven registration that selects a backend by provider name, with a hook for registering your own.

The interfaces these implement (`ISecretReader`/`ISecretStore`) ship separately in [Integration.DevKit.CredentialMgmt.Contracts](../CredentialMgmt.Contracts/README.md).

## Why it exists

Secrets end up in many places — env vars, User Secrets, a cloud vault, a file on the server — and each needs its own glue code. This module doesn't try to replace every one of those. Instead it standardizes the *contract* other DevKit modules talk to (`ISecretReader`/`ISecretStore`), provides one concrete encrypted store for when you have nowhere better to put secrets, and gives you composition helpers so you can layer in whatever other sources a project needs without provider-specific code. It's the store you'd typically compose into a custom [REST API Management](../RESTApiMgmt/README.md#authenticate-with-iauthstrategy) `IAuthStrategy` to source OAuth2 client secrets, and that [SQL Management](../SQLMgmt/README.md#store-credentials-in-a-secret-store) can plug into via `SetSecretStore`.

## Requirements & installation

- `Microsoft.AspNetCore.DataProtection` (version matched to each target framework)
- [Integration.DevKit.CredentialMgmt.Contracts](../CredentialMgmt.Contracts/README.md) and [Integration.DevKit.ThreadLocks](../ThreadLocks/README.md) (pulled in automatically)

NuGet: [Integration.DevKit.CredentialMgmt](https://www.nuget.org/packages/Integration.DevKit.CredentialMgmt)

```bash
dotnet add package Integration.DevKit.CredentialMgmt
```

## Getting started

Registration is config-driven — `AddCredentialMgmt` reads the `Integration.DevKit:CredentialManagement` section and selects a backend by its `Provider` name (the built-in `"File"` provider, or a custom one — see [Configuration](#configuration) below):

```csharp
using Integration.DevKit.CredentialMgmt;
using Microsoft.Extensions.Configuration;

var configuration = new ConfigurationBuilder()
    .AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Integration.DevKit:CredentialManagement:Provider"] = "File",
        ["Integration.DevKit:CredentialManagement:Options:ApplicationName"] = "MyApp",
        ["Integration.DevKit:CredentialManagement:Options:SecretsFolder"] = @"C:\MyApp\Secrets",
        ["Integration.DevKit:CredentialManagement:Options:KeysFolder"] = @"C:\MyApp\Keys",
    })
    .Build();

services.AddCredentialMgmt(configuration);

// ... build the host ...
Service_CredentialMgmt.InitializeFileSecretStore(app.Services);

var store = Service_CredentialMgmt.FileSecretStore;

store.SetKey("Api", "ApiKey", "super-secret-value");
var apiKey = store.GetKey("Api", "ApiKey");

if (apiKey.MethodSuccess)
{
    Console.WriteLine(apiKey.Result);
}
```

Registering the `"File"` provider also registers `ThreadLocks` for you automatically (`FileSecretStore` needs a `ThreadLockManager` to serialize concurrent access to the same container's file) — you don't need to call `AddThreadLocks()` yourself unless you're also using that module directly.

## Configuration

`AddCredentialMgmt(configuration)` selects and registers a backend from the `Integration.DevKit:CredentialManagement` section, matching the binding convention used by `AddSQLMgmt` and `AddRESTApiMgmt`. Typically loaded from `appsettings.json`:

```json
{
  "Integration.DevKit": {
    "CredentialManagement": {
      "Provider": "File",
      "EnableLogging": true,
      "Options": {
        "ApplicationName": "MyApp",
        "SecretsFolder": "C:\\MyApp\\Secrets",
        "KeysFolder": "C:\\MyApp\\Keys"
      }
    }
  }
}
```

| Property | Default | Purpose |
| --- | --- | --- |
| `Provider` | `"File"` | Which secret-store backend to register: the built-in `"File"` provider, or the name of a custom provider added with `Service_CredentialMgmt.RegisterProvider`. An unknown name throws `NotSupportedException` at registration. |
| `EnableLogging` | `true` | Turns this module's logging on or off. Change it at runtime with `Service_CredentialMgmt.FileSecretStore.EnableLogging = false;`; see [Conditional logging](../Core/ConditionalLogging.md) for how this works. |
| `Options` | `{}` | Provider-specific settings. Keys are matched case-insensitively. The `"File"` provider's keys are listed below. |

`Options` keys for the `"File"` provider (all required; a missing key fails at registration):

| Property | Default | Purpose |
| --- | --- | --- |
| `ApplicationName` | none | Application name for ASP.NET Core Data Protection. Apps sharing a key ring must use the same name to read each other's secrets. |
| `SecretsFolder` | none | Folder where the encrypted secrets files are stored. A relative path is resolved against the app's folder (`AppContext.BaseDirectory`), not the working directory. |
| `KeysFolder` | none | Folder where the Data Protection key ring is stored. Back this up; secrets can't be decrypted without it. A relative path is resolved against the app's folder, like `SecretsFolder`. |

`Provider` currently only supports `"File"` out of the box, delegating to the built-in `"File"` provider registration under the hood using the bound `Options` values (`ApplicationName`, `SecretsFolder`, `KeysFolder`) — an unsupported value throws `NotSupportedException` at registration time. Register a custom provider (e.g. a cloud secrets vault) via `Service_CredentialMgmt.RegisterProvider` before calling `AddCredentialMgmt`, and it becomes selectable the same way by name.

## How to

### Understand containers and keys

Think of `fileName` as a **container name** — a logical grouping of related secrets (e.g. `"Api"`, `"Database"`) — and `key` as the individual secret's name within that container. `ISecretStore` implementations must encrypt data at rest and restrict access to the underlying storage; `FileSecretStore` is the one shipped implementation that satisfies this. `ISecretReader` carries no such guarantee itself — a config-backed reader is only as safe as the configuration source behind it (e.g. User Secrets are not encrypted at rest).

### How `FileSecretStore` stores secrets

- Each container (`fileName`) is written to its own file: `secretsDir/{ApplicationName}_{fileName}.secret` (invalid filename characters in `fileName` are replaced with `_`).
- All keys within a container are held as a single JSON dictionary, serialized, and then the **entire JSON blob is encrypted as one unit** using an ASP.NET Core Data Protection `IDataProtector` — only the resulting ciphertext is ever written to disk.
- Each container's ciphertext is bound to its file name. A `.secret` file copied over another container's file fails to decrypt (`CryptographicException`) instead of handing out the other container's secrets. Files in this format start with `v2:`.
- **Upgrading:** files written by older versions aren't bound to their container, and `GetKey`/`SetKey`/`DeleteKey` refuse them (`CryptographicException`) until they're converted. Convert them once after upgrading:

  ```csharp
  var convert = Service_CredentialMgmt.FileSecretStore.ConvertLegacyFiles();
  if (!convert.MethodSuccess)
  {
      logger.LogError(convert.Exception, "Some secret files could not be converted");
  }
  ```

  It converts every old-format file of this store and skips ones already converted, so it's safe to run again (e.g. at every startup). A file that fails doesn't stop the rest; the result's `AggregateException` names each one. Older package versions can't read converted files.
- Writes are atomic: content is written to a temporary file, flushed to disk, then moved into place, so a crash or power cut mid-write can't leave a corrupted secrets file.
- Several processes can share one `SecretsFolder` (scaled-out instances, a separate rotation tool). Every write holds a `<container>.secret.lock` file open exclusively for its whole read-change-write, so one process can't undo another's `DeleteKey` or rotation. The lock is released by the OS if a process dies. The `.lock` files are left in the folder on purpose. This works on local disks and SMB shares, but not reliably on NFS.
- **Not detected:** restoring an older copy of a `.secret` file (e.g. from a backup) brings back whatever it held, including keys deleted or rotated since. Keep write access to `SecretsFolder` limited to the service account, and treat restoring a backup as rolling the secrets back.
- `GetKey` decrypts and re-parses the file on every call — there's no in-memory cache, so reads always reflect the latest state on disk (and updating a value is always visible to subsequent reads without a restart).
- `DeleteKey` and `DeleteSecret` are idempotent — deleting a key or container that doesn't exist returns success rather than failing.
- Values are stored exactly as given; only the encrypted blob as a whole is trimmed.

### Protect the encryption keys

The `"File"` provider configures ASP.NET Core Data Protection to persist its key ring to `KeysFolder` as XML files (`PersistKeysToFileSystem`). This is what actually encrypts/decrypts your secrets — protect `KeysFolder` with the same care as the secrets themselves (file-system permissions, backup/rotation policy), since anyone with read access to the key ring plus the `.secret` files can decrypt them. Data Protection does not encrypt the key ring itself unless you additionally configure a key-ring protector (e.g. Windows DPAPI or a certificate) — this module doesn't configure one, so treat `KeysFolder` as sensitive, access-controlled storage.

> **Known quirk:** internally, the Data Protection "purpose" string used to create the protector is hardcoded to the literal `"FileSecretStore"` rather than your `applicationName` — `applicationName` only affects the Data Protection application discriminator (`SetApplicationName`), not the protector purpose itself. This doesn't weaken security, but it means the purpose string is the same across every application using this module rather than being application-specific. Each container then adds its own file name as a sub-purpose, which is what stops one container's file from decrypting as another's.

### Read secrets from configuration

`ConfigurationSecretReader` is a thin, read-only wrapper over `IConfiguration`. Because ASP.NET Core User Secrets, environment variables, and command-line arguments are all just `IConfiguration` providers, this one class makes all of them valid secret sources — there's no separate "User Secrets adapter" to write.

```csharp
var reader = new ConfigurationSecretReader(configuration);
var apiKey = reader.GetKey("Api", "ApiKey"); // looks up configuration["Api:ApiKey"]
```

`GetKey` reads `{fileName}:{key}` as a hierarchical configuration path. This matches both nested JSON (`"Api": { "ApiKey": "..." }`) and an environment variable named `Api__ApiKey`, since `IConfiguration` normalizes double underscores to colons for its environment variable provider.

### Layer several sources

`CompositeSecretReader` tries a prioritized list of `ISecretReader`s in order and returns the first successful result — the same layering model `IConfiguration` itself uses.

```csharp
var reader = new CompositeSecretReader(new ISecretReader[]
{
    new ConfigurationSecretReader(configuration), // e.g. env var / CI secret / User Secrets
    Service_CredentialMgmt.FileSecretStore,       // fall back to the encrypted store
});

var apiKey = reader.GetKey("Api", "ApiKey");
```

The order is entirely the consuming project's decision — DevKit only supplies the composition logic, not an opinion about which source should win.

### Seed the store with `ImportFrom`

Seeds an `ISecretStore` from any `ISecretReader`, in one call — the same code path regardless of where the plaintext originally came from:

```csharp
Service_CredentialMgmt.FileSecretStore.ImportFrom(
    new ConfigurationSecretReader(configuration), "Api", "ApiKey");
```

This is the recommended way to bootstrap the encrypted `FileSecretStore` from User Secrets (locally) or environment variables/CI secrets (in automated environments) without hand-rolling a one-off import script per source — the plaintext value only ever exists in memory for the duration of this call.

### Implement your own secret source

The shipped classes cover the common cases, but `ISecretReader`/`ISecretStore` are genuine extension points — implement them yourself for anything else (a cloud secrets vault, a database-backed store, a read-only wrapper over some other config system). See [Extending DevKit modules](../extending-modules.md) for the general pattern.

**A minimal custom `ISecretReader`** — read-only, mirrors `ConfigurationSecretReader`:

```csharp
using Integration.DevKit.Core;
using Integration.DevKit.CredentialMgmt.Contracts;

public class EnvironmentSecretReader : ISecretReader
{
    public string StoreName { get; } = "EnvironmentSecretReader";

    public OperationResult<string> GetKey(string fileName, string key)
    {
        var result = new OperationResult<string>();
        var value = Environment.GetEnvironmentVariable($"{fileName}_{key}");

        if (string.IsNullOrEmpty(value))
        {
            return result.SetMethodFailure(new KeyNotFoundException($"Secret '{key}' not found in container '{fileName}'"));
        }

        return result.SetMethodSuccess(value);
    }
}
```

**A minimal custom `ISecretStore`** — subclass `SecretStoreBase` rather than implementing `ISecretStore` directly; it already handles encryption via its `protected` `Encrypt`/`Decrypt` helpers, so a custom store only needs to implement the storage mechanism itself:

```csharp
using Integration.DevKit.Core;
using Integration.DevKit.CredentialMgmt.Abstractions;
using Microsoft.AspNetCore.DataProtection;

public class DatabaseSecretStore : SecretStoreBase
{
    public DatabaseSecretStore(IDataProtectionProvider provider, string storeName)
        : base(provider, purpose: "DatabaseSecretStore", storeName)
    {
    }

    public override NullOperationResult SetKey(string fileName, string key, string value)
    {
        var ciphertext = Encrypt(value);
        // ... persist ciphertext for (fileName, key) to your database ...
        return new NullOperationResult().SetMethodSuccess();
    }

    public override OperationResult<string> GetKey(string fileName, string key)
    {
        // ... load ciphertext for (fileName, key) from your database ...
        var ciphertext = /* ... */ "";
        return new OperationResult<string>().SetMethodSuccess(Decrypt(ciphertext));
    }

    public override NullOperationResult DeleteKey(string fileName, string key) => throw new NotImplementedException();
    public override NullOperationResult DeleteSecret(string fileName) => throw new NotImplementedException();
}
```

Neither example needs to live under `Integration.DevKit.CredentialMgmt.*` — `Implementations`/`Abstractions` are this library's own internal convention for the classes it ships, not a location imposed on consumers. Put your custom reader/store wherever the rest of your application's code lives, and register it the same way as the built-in `"File"` provider via `Service_CredentialMgmt.RegisterProvider` (see [Configuration](#configuration) above).

### Wire into `ApiClient`

`ApiClient` ([REST API Management](../RESTApiMgmt/README.md#authenticate-with-iauthstrategy)) has no direct secret-store attachment — it authenticates exclusively through `SetAuthStrategy(IAuthStrategy?)`. `IAuthStrategy` ships with no built-in implementation, so to source credentials from this module, read them from an `ISecretReader` (e.g. a `CompositeSecretReader` wrapping `Service_CredentialMgmt.FileSecretStore`) inside your own `IAuthStrategy` implementation.

### Wire into `SQLClient`

`SQLClient` ([SQL Management](../SQLMgmt/README.md#store-credentials-in-a-secret-store)) accepts a secret store directly via `SetSecretStore(ISecretStore secretStore)`, after which it reads/writes its connection string through it instead of the plain-text value in configuration:

```csharp
var sqlClient = Service_SQLMgmt.SQLManager.GetClient("my-client");
sqlClient.SetSecretStore(Service_CredentialMgmt.FileSecretStore);
sqlClient.SetSecretStoreCredentials("Server=...;Database=...;");
```

`SQLClient` stores its credentials under a container name derived internally (currently in the form `ApiClient({ClientName})` — a copy-paste artifact from the REST module that's harmless but worth knowing if you're inspecting `.secret` files directly on disk). This integration is entirely opt-in: `SQLClient` doesn't require a secret store to function, and calling `SetSecretStoreCredentials` before `SetSecretStore` throws (since there's nowhere to store the value yet).

## API reference

`SecretStoreBase` lives in `Integration.DevKit.CredentialMgmt.Abstractions`; `ConfigurationSecretReader`, `CompositeSecretReader`, and `FileSecretStore` live in `Integration.DevKit.CredentialMgmt.Implementations`. `ISecretReader`/`ISecretStore` are documented in [CredentialMgmt.Contracts](../CredentialMgmt.Contracts/README.md).

### `Service_CredentialMgmt` (static)

```csharp
public static IServiceCollection AddCredentialMgmt(this IServiceCollection services, IConfiguration configuration);
public static void RegisterProvider(string providerName, Action<IServiceCollection, Dictionary<string, object>, bool, IConfiguration> register);
public static void InitializeFileSecretStore(IServiceProvider sp);
public static FileSecretStore FileSecretStore { get; }   // throws InvalidOperationException before Initialize
```

### `FileSecretStore`

```csharp
namespace Integration.DevKit.CredentialMgmt.Implementations;

public class FileSecretStore : SecretStoreBase
{
    public FileSecretStore(
        IDataProtectionProvider provider,
        string applicationName,
        string secretsDir,
        ThreadLockManager threadLockManager,
        ILoggerFactory? loggerFactory = null,
        bool enableLogging = true);

    public bool EnableLogging { get; set; }   // mutate at runtime to silence/resume this store's logging

    public override NullOperationResult SetKey(string fileName, string key, string value);
    public override OperationResult<string> GetKey(string fileName, string key);
    public override NullOperationResult DeleteKey(string fileName, string key);
    public override NullOperationResult DeleteSecret(string fileName);
}
```

You don't normally construct this directly — `AddCredentialMgmt` registers and wires it up for you. Its base class `SecretStoreBase` has a `protected` constructor and `protected` `Encrypt`/`Decrypt` helpers, so `FileSecretStore` is the only concrete `ISecretStore` this module ships — see [Implement your own secret source](#implement-your-own-secret-source) for writing another one.

### `ConfigurationSecretReader` / `CompositeSecretReader`

```csharp
public class ConfigurationSecretReader : ISecretReader
{
    public ConfigurationSecretReader(IConfiguration configuration, string storeName = "ConfigurationSecretReader");
    public OperationResult<string> GetKey(string fileName, string key);
}

public class CompositeSecretReader : ISecretReader
{
    public CompositeSecretReader(IReadOnlyList<ISecretReader> readers, string storeName = "CompositeSecretReader");
    public OperationResult<string> GetKey(string fileName, string key);
}
```

### `CredentialMgmtUtils`

```csharp
public static NullOperationResult ImportFrom(this ISecretStore target, ISecretReader source, string fileName, string key);
```

## Error handling

Every `ISecretReader`/`ISecretStore` method returns `OperationResult<string>`/`NullOperationResult` rather than throwing — check `MethodSuccess` before trusting `Result`. `GetKey` on a missing key returns a failed result wrapping a `KeyNotFoundException` rather than throwing directly; `CompositeSecretReader` does the same once every configured reader has failed.

## Best practices

- Restrict file-system access to both `SecretsFolder` and `KeysFolder` to the accounts/processes that need them — losing either one alone is recoverable, losing both together is not.
- Use one container (`fileName`) per logical group of secrets (e.g. per integration or per environment) rather than one giant container for everything.
- Back up `KeysFolder` alongside your secrets — if the Data Protection key ring is lost, existing `.secret` files become permanently undecryptable.
- Prefer this module (or a managed secret store) over plain values in `appsettings.json`.

## Changelog

See [CHANGELOG.md](CHANGELOG.md).
