# Integration.DevKit.ProcessLauncher

Start and supervise external processes with output capture, cancellation, and timeouts, using result objects instead of raw `Process` exception handling.

## What it is

`Integration.DevKit.ProcessLauncher` starts and supervises external processes (`cmd.exe`, a CLI tool, another executable). Each process is tracked by a key, can be given a wall-clock timeout, can be cancelled gracefully or force-killed, and can have its stdout/stderr captured — all through a `ProcessManager` that returns the SDK's result-object types.

> **Security warning — only launch applications you trust.** `ManagedProcessConfig.Command`/`Arguments` are executed directly via `System.Diagnostics.Process` with no sandboxing, code signing check, or validation of any kind. This module provides supervision (timeout, cancellation, output capture) — it does **not** provide isolation or safety. Treat it the same as any direct call to `Process.Start`:
>
> - Never pass `Command` or `Arguments` built from untrusted input (user-supplied text, data from an external API, an uploaded file's contents/path, etc.) without strict validation — this is a command-injection risk, not just a reliability concern.
> - A launched process runs with the same OS-level privileges and user account as your application, and has full access to anything that account can reach (the file system, network, other local processes). It is not contained in any way by this SDK.
> - Only launch binaries/scripts from a trusted, ideally pinned/verified source (e.g. bundled with your app, or fetched from a location you control with integrity checks) — not something downloaded or referenced dynamically at runtime from an untrusted source.
> - `ShowWindow = false` captures stdout/stderr into memory (see below) but still does not limit what the child process can do; it only affects window visibility and stream redirection.
> - `UseShellExecute = true` launches through the OS shell, which looks for a bare `Command` (e.g. `cmd.exe`) in `WorkingDirectory` **first**. Anyone who can write a file there can replace the program. Use a fully qualified `Command` path whenever you turn it on. `ShowWindow` no longer turns the shell on.

## Why it exists

`System.Diagnostics.Process` is low-level: timeouts, killing the whole process tree, async output capture, and tracking which processes you've started are all left to the caller, and mistakes lead to orphaned processes or deadlocked output streams. This module wraps those concerns so that launching a tool from an integration job is a config object and one call, with failures (empty command, duplicate key, already exited) reported as results rather than exceptions.

## Requirements & installation

- [Integration.DevKit.Core](../Core/README.md)

NuGet: [Integration.DevKit.ProcessLauncher](https://www.nuget.org/packages/Integration.DevKit.ProcessLauncher)

```bash
dotnet add package Integration.DevKit.ProcessLauncher
```

## Getting started

```csharp
using Integration.DevKit.ProcessLauncher;

services.AddProcessLauncher(configuration);
// ... build the host ...
Service_ProcessLauncher.Initialize(app.Services);

var processManager = Service_ProcessLauncher.ProcessManager;

var config = new ManagedProcessConfig
{
    ProcessKey = "PingTest",
    Command = "cmd.exe",
    Arguments = "/c ping 127.0.0.1 -n 4",
    ShowWindow = true,
    TimeoutSeconds = 10,   // 0 or negative (including the -1 default) means no timeout
    WorkingDirectory = Environment.CurrentDirectory
};

var started = processManager.StartProcess(config);
if (started.MethodSuccess)
{
    await processManager.WaitForExitAsync(started.Result.Process!);
}
```

There's no ordering dependency on any other DevKit module: logging goes through the standard `ILoggerFactory`/`ILogger` abstractions and is optional.

## Configuration

`AddProcessLauncher(configuration)` binds the `Integration.DevKit:ProcessLauncher` section. Each process is configured per call through `ManagedProcessConfig` (below), not through `appsettings.json`.

```json
{
  "Integration.DevKit": {
    "ProcessLauncher": {
      "EnableLogging": true
    }
  }
}
```

| Property | Default | Purpose |
| --- | --- | --- |
| `EnableLogging` | `true` | Turns this module's logging on or off. Change it at runtime with `processManager.RuntimeSettings.EnableLogging = false;`; see [Conditional logging](../Core/ConditionalLogging.md) for how this works. |

### `ManagedProcessConfig`

```csharp
public class ManagedProcessConfig
{
    public string ProcessKey { get; init; } = Guid.NewGuid().ToString();
    public string Command { get; init; } = string.Empty;
    public string Arguments { get; init; } = string.Empty;
    public bool ShowWindow { get; init; } = false;
    public string? WorkingDirectory { get; init; } = Environment.CurrentDirectory;
    public int TimeoutSeconds { get; set; } = -1;
    public int MaxOutputLines { get; set; } = 10_000;
    public int MaxOutputChars { get; set; } = 4 * 1024 * 1024;
    public bool UseShellExecute { get; init; } = false;
}
```

| Property | Notes |
| --- | --- |
| `ProcessKey` | Must be unique among currently-running processes tracked by the same `ProcessManager` — starting a second process with a key already in use fails. |
| `ShowWindow` | Also controls whether stdout/stderr are captured — see the warning below. |
| `WorkingDirectory` | Defaults to the current directory **at the moment this config instance is constructed**, not re-evaluated later. |
| `TimeoutSeconds` | `0` or a negative value (including the `-1` default) means no timeout; a positive value is the wall-clock limit in seconds before the process is force-killed. |
| `MaxOutputLines` | Most lines kept for each of stdout and stderr (default `10_000`). Older lines are dropped once the limit is reached. `0` or less keeps every line. |
| `MaxOutputChars` | Most characters kept for each of stdout and stderr (default 4M chars, about 8 MB per stream). This is the real memory bound: older lines are dropped once it's reached, and a single line longer than the limit is cut off. The rest of the output is still read and thrown away, so the child never blocks on a full pipe. `0` or less keeps everything. |
| `UseShellExecute` | Default `false`. Launches through the OS shell (to open a document or URL with its associated app, or use shell verbs). Output is never captured when this is on. See the security warning above about bare commands. |

> **stdout/stderr are only captured when `ShowWindow == false` and `UseShellExecute == false`.** Otherwise `GetOutput()`/`GetError()` always return empty strings. `ShowWindow = true` shows the window without going through the shell.

## How to

### Start a process and wait for it

`StartProcess` fails (as a failed `OperationResult`, not a thrown exception) for an empty `Command` or a `ProcessKey` that's already running. `WaitForExitAsync` wraps .NET's `Process.WaitForExitAsync`, so it returns as soon as the process exits. To be sure all captured output has been read too, await the `ManagedProcess.MonitorTask` instead.

Disposing a `ManagedProcess` (e.g. `await using`) kills its process tree if it's still running and frees its `ProcessKey`.

### Capture output

Set `ShowWindow = false`, then read `GetOutput()`/`GetError()` on the `ManagedProcess` returned by `StartProcess`. Both are safe to call while the process is still writing. Only the newest `MaxOutputLines` lines (and at most `MaxOutputChars` characters) of each stream are kept. After `await managedProcess.MonitorTask`, the output is complete.

### Shutdown

When the host provides `IHostApplicationLifetime` (a generic host or `OnDemandHost`), `ProcessManager` cancels every running process on `ApplicationStopping`, so child processes don't outlive the app. Disposing the `ProcessManager` does the same. `CancelAllProcesses` cancels processes in parallel, so the graceful 3-second wait per process doesn't add up.

### Cancel a process

`Cancel(forceKill: false)` (the default) attempts a graceful shutdown first — `CloseMainWindow()`, then waits up to 3 seconds — before force-killing the process tree if it's still running. `Cancel(forceKill: true)` kills immediately.

```csharp
var cancelResult = processManager.CancelProcess("PingTest", forceKill: false);
if (!cancelResult.MethodSuccess)
{
    logger.LogWarning(cancelResult.Exception, "Could not cancel process (it may have already exited)");
}
```

> **A process that exits on its own removes itself from tracking immediately.** `ProcessManager` listens for `Process.Exited` and un-tracks the process (by `ProcessKey`) as soon as it fires — which happens before any external code gets a chance to call `CancelProcess` on it. If you call `CancelProcess("SomeKey")` after the process has already exited naturally, it will fail because the key is no longer tracked; check `IsRunning` first if that distinction matters to your caller.

## API reference

This module has no pluggable extension point, so there's no `Interfaces/`/`Abstractions/`/`Implementations/` split — `ManagedProcessConfig`, `ManagedProcess`, and `ProcessManager` are all plain classes directly under `Integration.DevKit.ProcessLauncher` (settings live in `Integration.DevKit.ProcessLauncher.Settings`).

### `Service_ProcessLauncher` (static)

```csharp
public static IServiceCollection AddProcessLauncher(this IServiceCollection services, IConfiguration config);
public static void Initialize(IServiceProvider sp);
public static ProcessManager ProcessManager { get; }   // throws InvalidOperationException before Initialize
```

### `ProcessManager`

```csharp
public class ProcessManager : IAsyncDisposable
{
    public ProcessManager(IOptions<ProcessLauncherSettings> settings, ILoggerFactory? loggerFactory = null, IHostApplicationLifetime? appLifetime = null);

    public ProcessLauncherSettings RuntimeSettings { get; set; }   // mutate in place to change EnableLogging at runtime

    OperationResult<ManagedProcess> StartProcess(ManagedProcessConfig config);
    NullOperationResult CancelProcess(string processKey, bool forceKill = false);
    NullOperationResult CancelAllProcesses(bool forceKill = false);
    OperationResult<bool> IsRunning(string processKey);
    Task WaitForExitAsync(Process? process, CancellationToken token = default);
    ValueTask DisposeAsync();   // cancels every running process
}
```

### `ManagedProcess`

```csharp
public class ManagedProcess : IAsyncDisposable
{
    string ProcessKey { get; }
    Process? Process { get; }
    Task? MonitorTask { get; }
    DateTime StartTime { get; }

    NullOperationResult Cancel(bool forceKill = false);
    OperationResult<string> GetOutput();
    OperationResult<string> GetError();
}
```

`ManagedProcess` instances are only obtainable through `ProcessManager.StartProcess` — its constructor is internal.

## Error handling

Every public method on `ProcessManager`/`ManagedProcess` returns an `OperationResult<T>`/`NullOperationResult` for expected failure modes (missing process, duplicate key, empty command) rather than throwing.

## Best practices

- Set an explicit `TimeoutSeconds` for anything that shouldn't be allowed to run forever — the `-1` default means no timeout.
- Set `ShowWindow = false` whenever you need to read `GetOutput()`/`GetError()`.
- Call `IsRunning(processKey)` before `CancelProcess(processKey)` if the process might have already exited on its own.
- Dispose of (`await using`) or explicitly cancel processes you start — `DisposeAsync()` cancels the internal monitor and cleans up the underlying `Process` object.

## Changelog

See [CHANGELOG.md](CHANGELOG.md).
