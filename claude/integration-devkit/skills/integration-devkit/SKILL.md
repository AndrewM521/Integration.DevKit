---
name: integration-devkit
description: Use when writing, reviewing or debugging .NET code that uses the Integration.DevKit NuGet packages (Integration.DevKit.Core, RESTApiMgmt, SQLMgmt, TaskMgmt, ProcessLauncher, CredentialMgmt, ThreadLocks, ThreadSafeItems), when a project has an Integration.DevKit PackageReference or `using Integration.DevKit...`, or when the user asks how to do something with Integration.DevKit.
---

# Using Integration.DevKit

Integration.DevKit is a .NET SDK made of small modules, each its own NuGet package. This skill is
for code that *uses* the packages. The full documentation for every module is in `references/`,
with the same layout as the repo's `docs/` folder.

## Before writing code

1. **Check which modules the project uses.** Look for `Integration.DevKit.*` PackageReferences in
   the .csproj files. Only use modules the project references. To add one:
   `dotnet add package Integration.DevKit.<Module>`.
2. **Read the module's reference file** (table below) before using an API you haven't checked.
   Don't guess method names, parameters or overloads.
3. **The references describe the latest release.** If the project pins an older version and an
   API in the docs doesn't compile, the compiler is right: work from the API the project actually
   has.

## The three conventions every module follows

### 1. Result objects instead of exceptions

Public methods return a result object instead of throwing for expected failures. Check
`MethodSuccess` first, then read `Result` or `Exception`:

```csharp
var written = FileUtils.WriteToFile(path, content);
if (!written.MethodSuccess)
{
    _logger?.LogError(written.Exception, "Failed to write {Path}", path);
    return;
}
```

- Check `MethodSuccess` on **every** call, including writes. A failed call doesn't throw, so an
  unchecked result fails silently.
- Don't wrap DevKit calls in `try`/`catch` to detect failure. Check the result.
- `Exception` is never null (it defaults to `new Exception("No Error")`), so don't use
  `Exception != null` to detect failure.
- Don't read `Result` after a failure unless that method's docs promise a usable value.
- Pick the right type when returning results from your own methods:
  - `OperationResult<T>`: always has a value on success. Passing `null` to `SetMethodSuccess` turns it into a failure.
  - `NullableOperationResult<T>`: "no value" is a valid success.
  - `NullOperationResult`: no payload, only success or failure (`SetMethodSuccess()` takes no argument).
  - `ApiOperationResult<T>`: HTTP calls; adds `RequestUrl`, `StatusCode`, `ResponseBody`, `DisplaySummary`.
- Details: `references/Core/ResultTypes.md`.

### 2. Register, build, initialize

Every module except Core needs two calls, in any order between modules:

```csharp
services.Add<Module>(configuration);            // while configuring services
// ...build the host...
Service_<Module>.Initialize(app.Services);      // once, after building
```

- Every module the app uses needs **both** calls. A missing `Initialize` gives
  `InvalidOperationException: Service_X has not been initialized.`
- Credential Management is different: `Service_CredentialMgmt.InitializeFileSecretStore(app.Services)`.
- Core has no register or initialize step. Its types are used directly.
- After that, use a module through its static `Service_<Module>` class.
- Apps without a generic host use `OnDemandHost` (`references/Core/OnDemandHosting.md`). After the
  host restarts, call every `Initialize` again because the old provider was disposed.

### 3. Named clients from a manager

REST clients, SQL clients and locks are looked up by name or key, never constructed directly:

```csharp
var api = Service_RESTApiMgmt.ApiManager.GetClient("MyApi");   // name from appsettings.json
var db = Service_SQLMgmt.SQLManager.GetClient("MyDb");
```

Names come from the `Clients` section of each module's config (matching ignores case). An unknown
name throws `KeyNotFoundException`.

## Configuration

Every module reads a section under `Integration.DevKit` in `IConfiguration`:

| Module | Section |
|---|---|
| REST API Management | `Integration.DevKit:ApiClientManagement` |
| SQL Management | `Integration.DevKit:SQLManagement` |
| Task Management | `Integration.DevKit:TaskManagement` |
| Thread Locks | `Integration.DevKit:ThreadLocks` |
| Thread-Safe File I/O | `Integration.DevKit:ThreadSafeItems` |
| Process Launcher | `Integration.DevKit:ProcessLauncher` |
| Credential Management | `Integration.DevKit:CredentialManagement` |

Config only sets starting values. Most managers and clients expose `RuntimeSettings` for changes at
runtime. `EnableLogging` takes effect immediately, but some values are read only once: for example,
after changing an `ApiClient`'s `BaseUrl`, timeout or `MaxConcurrentRequests` you must call
`client.Initialize()`. Check the module's reference file before relying on a runtime change.

## Mistakes to avoid

- **Use the exact identifiers.** Some public names have unusual spellings, such as
  `iterationHandle.CancelationToken` and `TaskExecutionMode.Asyncronous`. Use them as they are;
  "correcting" them won't compile.
- **Shared files:** if a file can be used from more than one thread or task, use
  `Service_ThreadSafeItems.ThreadSafeFileIO`, not `FileUtils`. Don't put your own locks around `FileUtils`.
- **Sync vs async:** for a given file path or lock key, use either the sync or the async methods,
  never both.
- **Locks:** pair every `TryEnter...Lock` with `TryExit...Lock` in a `try`/`finally`, use a bounded
  timeout, and don't continue as if you hold the lock when entering failed (a timeout is a failed
  result wrapping `TimeoutException`).
- **Tasks:** subclass `ManagedTask` and override `DoTaskWork(ManagedTaskIterationHandle)`. Pass
  `iterationHandle.CancelationToken` to every `Task.Delay` and I/O call. Set `MaxIterations` and
  `Timeout` explicitly for anything that shouldn't run forever. Keep `DoTaskWork` safe to re-run.
- **Processes:** `TimeoutSeconds` defaults to `-1` (no timeout); set it. Set `ShowWindow = false`
  to read output. Dispose or cancel processes you start.
- **HTTP:** build URLs with `ApiEndpoint`, bodies with `client.CreateHttpContent(...)`. Non-2xx
  responses and network errors come back as a failed `ApiOperationResult`; use `StatusCode`,
  `ResponseBody` and `DisplaySummary` to decide what to do.
- **Secrets:** keep credentials out of `appsettings.json`; use Credential Management. On a client,
  call `SetSecretStore(...)` **before** `SetSecretStoreCredentials(...)`.
- **Logging:** modules use the `ILoggerFactory` registered in DI. For your own classes, use
  `loggerFactory.CreateConditionalLogger<T>(() => EnableLogging)` and log with `_logger?.`,
  because it returns `null` when no factory is supplied.

## Reference files

| Topic | File |
|---|---|
| Overview, modules, config sections | `references/README.md` |
| Step-by-step setup and a snippet for every module | `references/GettingStarted.md` |
| Result types | `references/Core/ResultTypes.md` |
| File and directory utilities | `references/Core/FileAndDirectoryUtils.md` |
| JSON extraction | `references/Core/JsonUtils.md` |
| Dictionary trees from JSON | `references/Core/DictionaryUtils.md` |
| Runtime on/off logging | `references/Core/ConditionalLogging.md`, `references/logging.md` |
| Hosting without a generic host | `references/Core/OnDemandHosting.md` |
| `GCManager`, `MiscUtils` | `references/Core/MiscHelpers.md` |
| REST clients, auth, metrics | `references/RESTApiMgmt/README.md` |
| SQL clients and data readers | `references/SQLMgmt/README.md` |
| Background and recurring tasks | `references/TaskMgmt/README.md` |
| External processes | `references/ProcessLauncher/README.md` |
| Secret storage | `references/CredentialMgmt/README.md` |
| Secret interfaces only | `references/CredentialMgmt.Contracts/README.md` |
| Named locks | `references/ThreadLocks/README.md` |
| Thread-safe file I/O | `references/ThreadSafeItems/README.md`, `references/ThreadSafeItems/ThreadSafeFileIO.md` |
| Custom auth, iteration strategies, secret sources | `references/extending-modules.md` |
