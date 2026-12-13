# Getting Started

This guide goes from an empty folder to a working app that uses Integration.DevKit modules. Follow the steps in order. Each module's own README has the full details; this page covers only what you need to get running.

## 1. Create the project

```bash
dotnet new console -n MyIntegrationApp
cd MyIntegrationApp
dotnet add package Microsoft.Extensions.Hosting
```

`Microsoft.Extensions.Hosting` gives you the DI container, configuration and logging the modules plug into. If you can't use a generic host, see [On-demand hosting](Core/OnDemandHosting.md) instead.

## 2. Install the modules you need

Only install what you'll use. Core is pulled in automatically by every module.

```bash
dotnet add package Integration.DevKit.RESTApiMgmt      # REST API clients
dotnet add package Integration.DevKit.SQLMgmt          # SQL Server clients
dotnet add package Integration.DevKit.CredentialMgmt   # encrypted secret storage
dotnet add package Integration.DevKit.TaskMgmt         # background / recurring tasks
dotnet add package Integration.DevKit.ProcessLauncher  # start and supervise external processes
dotnet add package Integration.DevKit.ThreadSafeItems  # file reads/writes serialized per path
dotnet add package Integration.DevKit.ThreadLocks      # named sync/async locks
```

## 3. Add `appsettings.json`

Create `appsettings.json` in the project folder. Every module reads its own section under `Integration.DevKit`. Delete the sections for modules you didn't install.

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information"
    }
  },
  "Integration.DevKit": {
    "ApiClientManagement": {
      "Clients": {
        "MyApi": {
          "BaseUrl": "https://jsonplaceholder.typicode.com/",
          "MaxConcurrentRequests": 5,
          "HttpTimeout_Seconds": 25
        }
      }
    },
    "SQLManagement": {
      "Clients": {
        "MyDb": {
          "ConnectionString": "Server=...;Database=...;",
          "UseSingleConnection": false
        }
      }
    },
    "TaskManagement": {
      "MaxConcurrentTasks": -1
    },
    "CredentialManagement": {
      "Provider": "File",
      "Options": {
        "ApplicationName": "MyIntegrationApp",
        "SecretsFolder": "Secrets",
        "KeysFolder": "Keys"
      }
    }
  }
}
```

The names under `Clients` (`MyApi`, `MyDb`) are what you pass to `GetClient(...)` in code.

Then make sure the file is copied next to the built app. Add this to your `.csproj`:

```xml
<ItemGroup>
  <None Update="appsettings.json">
    <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>
  </None>
</ItemGroup>
```

## 4. Wire up `Program.cs`

Every module needs the same three steps:

1. **Register**: call `services.Add<Module>(configuration)` while configuring services.
2. **Build**: build the host.
3. **Initialize**: call `Service_<Module>.Initialize(app.Services)` once. After that, use the module through its static `Service_<Module>` class from anywhere.

The order of the `Add*` calls doesn't matter, and neither does the order of the `Initialize` calls. What matters is that **every module you use gets both calls**. ThreadSafeItems and CredentialMgmt register ThreadLocks for you, so you only need `AddThreadLocks` if you use locks directly.

Replace `Program.cs` with:

```csharp
using Integration.DevKit.CredentialMgmt;
using Integration.DevKit.ProcessLauncher;
using Integration.DevKit.RESTApiMgmt;
using Integration.DevKit.SQLMgmt;
using Integration.DevKit.TaskMgmt;
using Integration.DevKit.ThreadLocks;
using Integration.DevKit.ThreadSafeItems;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var configuration = new ConfigurationBuilder()
    .AddJsonFile("appsettings.json", optional: false)
    .Build();

// 1. Register: keep only the modules you installed
var app = Host.CreateDefaultBuilder(args)
    .ConfigureServices((context, services) =>
    {
        services.AddRESTApiMgmt(configuration);
        services.AddSQLMgmt(configuration);
        services.AddCredentialMgmt(configuration);
        services.AddTaskMgmt(configuration);
        services.AddProcessLauncher(configuration);
        services.AddThreadSafeItems(configuration);
        services.AddThreadLocks(configuration);
    })
    // 2. Build
    .Build();

// 3. Initialize: one call per module registered above
Service_RESTApiMgmt.Initialize(app.Services);
Service_SQLMgmt.Initialize(app.Services);
Service_CredentialMgmt.InitializeFileSecretStore(app.Services);   // note: not "Initialize"
Service_TaskMgmt.Initialize(app.Services);
Service_ProcessLauncher.Initialize(app.Services);
Service_ThreadSafeItems.Initialize(app.Services);
Service_ThreadLocks.Initialize(app.Services);

await app.StartAsync();

// ---- Your code goes here (see section 6) ----

await app.StopAsync();
```

## 5. Run it

```bash
dotnet run
```

If it starts and exits cleanly, setup is done. If you see an error, check [Troubleshooting](#7-troubleshooting).

## 6. Use the modules

### The one pattern to know

Module methods don't throw for expected failures. They return a result object. Always check `MethodSuccess` first:

```csharp
var result = await someOperation();
if (!result.MethodSuccess)
{
    Console.WriteLine(result.Exception.Message);   // what went wrong
    return;
}

Console.WriteLine(result.Result);                  // the value on success
```

Every snippet below follows this pattern. More detail: [Result types](Core/ResultTypes.md).

### REST API

```csharp
using Integration.DevKit.Core;
using Integration.DevKit.RESTApiMgmt;

var client = Service_RESTApiMgmt.ApiManager.GetClient("MyApi");   // name from appsettings.json
var posts = new ApiEndpoint("/posts");

// GET
var getResult = await client.GetAsync(posts.BuildUrl());
if (!getResult.MethodSuccess)
{
    Console.WriteLine(getResult.Exception.Message);
    return;
}

Console.WriteLine(getResult.Result);

// POST a JSON body
var json = JsonUtils.SerializeObjectToJson(new Dictionary<string, object> { ["title"] = "foo", ["userId"] = 1 });
if (!json.MethodSuccess)
{
    Console.WriteLine(json.Exception.Message);
    return;
}

var content = client.CreateHttpContent(RESTApiMediaTypes.Json, json.Result);
if (!content.MethodSuccess)
{
    Console.WriteLine(content.Exception.Message);
    return;
}

var postResult = await client.PostAsync(posts.BuildUrl(), content.Result);
```

Full docs: [REST API Management](RESTApiMgmt/README.md)

### SQL

```csharp
using System.Data;
using Integration.DevKit.SQLMgmt;

var sqlClient = Service_SQLMgmt.SQLManager.GetClient("MyDb");     // name from appsettings.json

var ping = await sqlClient.TestSqlConnectionAsync();
if (!ping.MethodSuccess)
{
    Console.WriteLine(ping.Exception.Message);
    return;
}

var insert = await sqlClient.RunNonQueryCommandAsync(
    "INSERT INTO Orders (Id, Name) VALUES (@id, @name)",
    CommandType.Text,
    parameters =>
    {
        parameters.AddWithValue("@id", 42);
        parameters.AddWithValue("@name", "Widget");
    });

var read = await sqlClient.RunDataReaderAsync("SELECT * FROM Orders", CommandType.Text, async reader =>
{
    var rows = await reader.ToListDictionaryAsync();
    foreach (var row in rows)
    {
        Console.WriteLine(row["Name"]);
    }
});
```

Full docs: [SQL Management](SQLMgmt/README.md)

### Credentials (secrets)

```csharp
using Integration.DevKit.CredentialMgmt;

var store = Service_CredentialMgmt.FileSecretStore;

var set = store.SetKey("MyApi", "ApiKey", "super-secret-value");   // encrypted on disk
var get = store.GetKey("MyApi", "ApiKey");
if (get.MethodSuccess)
{
    Console.WriteLine(get.Result);
}
```

To keep a SQL connection string out of `appsettings.json`, attach the store to the client once, then store the value:

```csharp
var sqlClient = Service_SQLMgmt.SQLManager.GetClient("MyDb");
sqlClient.SetSecretStore(Service_CredentialMgmt.FileSecretStore);   // must come first
sqlClient.SetSecretStoreCredentials("Server=...;Database=...;");
```

Full docs: [Credential Management](CredentialMgmt/README.md)

### Background tasks

Write a task by subclassing `ManagedTask`:

```csharp
using Integration.DevKit.TaskMgmt.Abstractions;
using Integration.DevKit.TaskMgmt.Models;

internal class MyTask : ManagedTask
{
    public MyTask() : base("MyTask") {}

    public override async Task DoTaskWork(ManagedTaskIterationHandle iterationHandle)
    {
        Console.WriteLine($"Iteration {iterationHandle.IterationNumber}");

        // Pass the token so the task stops when cancelled
        await Task.Delay(1000, iterationHandle.CancelationToken);
    }
}
```

Then start it:

```csharp
using Integration.DevKit.TaskMgmt;
using Integration.DevKit.TaskMgmt.Models;

var start = await Service_TaskMgmt.TaskManager.StartTask(new MyTask(), TaskExecutionMode.Asyncronous, new ManagedTaskSettings());
if (!start.MethodSuccess)
{
    Console.WriteLine(start.Exception.Message);
    return;
}

// Later: stop it and wait for it to finish
start.Result.Cancel();
await start.Result.RunningTask!;
```

`ManagedTaskSettings` controls timeouts, retries and how often iterations run. See the full docs.

Full docs: [Task Management](TaskMgmt/README.md)

### External processes

```csharp
using Integration.DevKit.ProcessLauncher;

var config = new ManagedProcessConfig
{
    ProcessKey = "Ping",
    Command = "cmd.exe",
    Arguments = "/c ping 127.0.0.1 -n 4",
    TimeoutSeconds = 10,
    WorkingDirectory = Environment.CurrentDirectory
};

var started = Service_ProcessLauncher.ProcessManager.StartProcess(config);
if (!started.MethodSuccess)
{
    Console.WriteLine(started.Exception.Message);
    return;
}

await Service_ProcessLauncher.ProcessManager.WaitForExitAsync(started.Result.Process);
// or stop it early: started.Result.Cancel();
```

Full docs: [Process Launcher](ProcessLauncher/README.md)

### Thread-safe file reads/writes

Use this when several threads or tasks write the same file.

```csharp
using Integration.DevKit.ThreadSafeItems;

var fileIO = Service_ThreadSafeItems.ThreadSafeFileIO;
string path = Path.Combine(AppContext.BaseDirectory, "output.txt");

var write = await fileIO.WriteToFileAsync(path, "a line of text", append: true);
var read = await fileIO.ReadFileLinesAsync(path);
if (read.MethodSuccess)
{
    Console.WriteLine(string.Join(Environment.NewLine, read.Result));
}
```

Pick either the sync or the async methods for a given file and stick with that choice. Mixing them on the same path isn't safe.

Full docs: [Thread-Safe File I/O](ThreadSafeItems/README.md)

### Named locks

```csharp
using Integration.DevKit.ThreadLocks;

var locks = Service_ThreadLocks.ThreadLockManager;

var entered = await locks.TryEnterAsyncLock("customer-42", timeoutMilliseconds: 5000);
if (!entered.MethodSuccess)
{
    return;   // timed out: don't continue as if you hold the lock
}

try
{
    // only one caller at a time gets here for "customer-42"
}
finally
{
    locks.TryExitAsyncLock("customer-42");
}
```

Full docs: [Thread Locks](ThreadLocks/README.md)

### Change settings at runtime

`appsettings.json` only sets the starting values. Most modules expose their settings through a `RuntimeSettings` property, so you can change them while the app is running:

```csharp
Service_RESTApiMgmt.ApiManager.RuntimeSettings.EnableLogging = false;
Service_SQLMgmt.SQLManager.RuntimeSettings.EnableLogging = false;
Service_ProcessLauncher.ProcessManager.RuntimeSettings.EnableLogging = false;
Service_ThreadSafeItems.ThreadSafeFileIO.RuntimeSettings.EnableLogging = false;
Service_ThreadLocks.ThreadLockManager.RuntimeSettings.EnableLogging = false;
```

| Where | Property |
| --- | --- |
| REST | `ApiManager.RuntimeSettings`, and each `ApiClient.RuntimeSettings` |
| SQL | `SQLManager.RuntimeSettings`, and each `SQLClient.RuntimeSettings` |
| Task Management | `TaskManager.RuntimeSettings` |
| Process Launcher | `ProcessManager.RuntimeSettings` |
| Thread-Safe File I/O | `ThreadSafeFileIO.RuntimeSettings` |
| Thread Locks | `ThreadLockManager.RuntimeSettings` |
| Credential Management | No `RuntimeSettings`. Use `Service_CredentialMgmt.FileSecretStore.EnableLogging` instead. |

`EnableLogging` takes effect right away everywhere (see [Conditional logging](Core/ConditionalLogging.md)). Some values are only read when a client is first created. For example, an `ApiClient` reads its `BaseUrl`, timeout and `MaxConcurrentRequests` once, so changing them afterwards does nothing. Check the module's README before relying on a change to a value other than `EnableLogging`.

## 7. Troubleshooting

| Error | Cause | Fix |
| --- | --- | --- |
| `InvalidOperationException: Service_X has not been initialized.` | You used a module without calling its `Initialize`. | Add `Service_X.Initialize(app.Services)` after `Build()`. For credentials it's `Service_CredentialMgmt.InitializeFileSecretStore`. |
| `InvalidOperationException` from `Initialize`, saying something isn't registered | `Initialize` was called but `Add<Module>` wasn't. | Add the matching `services.Add<Module>(configuration)` call. |
| `KeyNotFoundException` from `GetClient("...")` | The name isn't under `Clients` in `appsettings.json`. | Check the spelling (matching ignores case) and the section path. |
| `FileNotFoundException: appsettings.json` | The file wasn't copied to the output folder. | Add the `CopyToOutputDirectory` snippet from step 3. |
| Credential Management fails at startup about a missing option | `ApplicationName`, `SecretsFolder` or `KeysFolder` is missing under `Options`. | Add all three. Relative folders resolve against the app's folder. |
| Writes to the same file collide | Sync and async file methods (or locks) were mixed on the same path or key. | Use one style per file or key. |

## 8. Next steps

- [Logging](logging.md): plug in your own logger, and turn module logging on or off.
- [Extending DevKit modules](extending-modules.md): custom auth strategies, secret stores and more.
- [`samples/TestApp`](../samples/TestApp): a runnable demo for every module (`Program.cs` lets you pick one).
- [SDK overview](README.md): module list, config sections, and conventions.
