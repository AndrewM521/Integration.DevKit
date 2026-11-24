using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Text;
using Integration.DevKit.Core;

namespace Integration.DevKit.ProcessLauncher;

/// <summary>
/// Managed process wrapper, providing mechanisms to start,
/// monitor, and terminate an external system process.
/// </summary>

public class ManagedProcess : IAsyncDisposable
{
    private readonly ILogger? _logger;

    internal readonly ProcessStartInfo _startInfo;
    // Lines arrive on background threads while GetOutput/GetError may be reading, so every access is locked
    private readonly Queue<string> _stdout = new Queue<string>();
    private readonly Queue<string> _stderr = new Queue<string>();
    private int _stdoutChars;
    private int _stderrChars;
    private readonly int _maxOutputLines;
    internal readonly int _maxOutputChars;
    internal readonly TimeSpan? _timeout;
    internal readonly CancellationTokenSource _cts = new CancellationTokenSource();
    private volatile bool _isDisposed;

    /// <summary>
    /// Set by the <see cref="ProcessManager"/> so disposing this instance also drops it from the manager's list.
    /// Without it the key stays "running" until the app restarts.
    /// </summary>
    internal Action? RemoveFromManager { get; set; }

    /// <summary>
    /// Gets a unique identifier associated with this managed process instance.
    /// </summary>
    /// <value>A string used to track or look up the process within a manager or collection.</value>
    public string ProcessKey { get; }

    /// <summary>
    /// Gets the underlying <see cref="System.Diagnostics.Process"/> instance.
    /// </summary>
    /// <value>The underlying <see cref="Process"/>; remains available until the instance is disposed.</value>
    public Process? Process { get; internal set; }

    /// <summary>
    /// Gets the task responsible for monitoring the process lifecycle.
    /// </summary>
    /// <remarks>
    /// This task runs for the duration of the process lifetime. It completes when the process
    /// exits naturally, times out, or is explicitly cancelled.
    /// </remarks>
    public Task? MonitorTask { get; internal set; }

    /// <summary>
    /// Gets the timestamp of when the process was officially started.
    /// </summary>
    public DateTime StartTime { get; internal set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="ManagedProcess"/> class.
    /// </summary>
    /// <param name="config">The configuration defining how the process should be launched.</param>
    /// <param name="logger">An optional logger for internal event tracking.</param>
    internal ManagedProcess(ManagedProcessConfig config, ILogger? logger = null)
    {
        _logger = logger;

        ProcessKey = config.ProcessKey;
        _timeout = config.TimeoutSeconds <= 0 ? null : TimeSpan.FromSeconds(config.TimeoutSeconds);
        _maxOutputLines = config.MaxOutputLines;
        _maxOutputChars = config.MaxOutputChars;

        // ShowWindow used to also turn on UseShellExecute. The shell looks for a bare Command in the WorkingDirectory
        // first, so a planted "cmd.exe" there would run instead of the real one. Now the shell is its own opt-in setting.
        bool captureOutput = true;

        if (config.ShowWindow == true || config.UseShellExecute == true)
        {
            captureOutput = false; // a visible window shows the output itself, and the shell can't redirect
        }

        _startInfo = new ProcessStartInfo
        {
            FileName = config.Command,
            Arguments = config.Arguments,
            UseShellExecute = config.UseShellExecute,
            RedirectStandardOutput = captureOutput,
            RedirectStandardError = captureOutput,
            CreateNoWindow = !config.ShowWindow,
            WorkingDirectory = config.WorkingDirectory
        };

        if (config.ShowWindow)
        {
            _startInfo.WindowStyle = ProcessWindowStyle.Normal;
        }
        else
        {
            _startInfo.WindowStyle = ProcessWindowStyle.Hidden;
        }
    }

    /// <summary>
    /// Cancels the running process.
    /// </summary>
    /// <param name="forceKill">
    /// If <see langword="true"/>, the process is terminated immediately via <see cref="Process.Kill()"/>;
    /// otherwise, a graceful shutdown is attempted (e.g., sending a close signal to the main window).
    /// </param>
    /// <returns>
    /// A <see cref="NullOperationResult"/> indicating the outcome of the cancellation request.
    /// </returns>
    /// <remarks>
    /// When <paramref name="forceKill"/> is <see langword="false"/>, the method attempts
    /// <see cref="Process.CloseMainWindow"/> and waits up to 3 seconds. If the process does
    /// not exit within that window, a recursive <see cref="Process.Kill(bool)"/> is performed.
    /// </remarks>
    public NullOperationResult Cancel(bool forceKill = false)
    {
        var result = new NullOperationResult();

        try
        {
            if (_isDisposed == true)
            {
                return result.SetMethodSuccess(); // DisposeAsync already stopped it
            }

            _cts.Cancel();

            if (Process == null || Process.HasExited)
            {
                return result.SetMethodSuccess();
            }

            if (forceKill)
            {
                Process.Kill(true);

                _logger?.LogWarning($"Process '{ProcessKey}' force killed.");
            }
            else
            {
                TimeSpan waitTime = TimeSpan.FromSeconds(3);
                Process.CloseMainWindow();

                try
                {
                    if (!Process.WaitForExit((int)waitTime.TotalMilliseconds))
                    {
                        Process.Kill(true);

                        _logger?.LogWarning($"Failure to close proccess after waiting {waitTime.Seconds} seconds. Process '{ProcessKey}' force killed.");
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Failed to gracefully cancel, forcing cancel now.");

                    Process.Kill(true);
                }
            }

            return result.SetMethodSuccess();
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
    }

    /// <summary>
    /// Captures and returns the standard output (STDOUT) produced by the process.
    /// </summary>
    /// <returns>An <see cref="OperationResult{String}"/> containing the full contents of the STDOUT buffer.</returns>
    public OperationResult<string> GetOutput()
    {
        var result = new OperationResult<string>();

        try
        {
            return result.SetMethodSuccess(ReadLines(_stdout));
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
    }

    /// <summary>
    /// Captures and returns the standard error (STDERR) produced by the process.
    /// </summary>
    /// <returns>An <see cref="OperationResult{String}"/> containing the full contents of the STDERR buffer.</returns>
    public OperationResult<string> GetError()
    {
        var result = new OperationResult<string>();

        try
        {
            return result.SetMethodSuccess(ReadLines(_stderr));
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
    }

    /// <summary>
    /// Adds a line of standard output, dropping the oldest line once <see cref="ManagedProcessConfig.MaxOutputLines"/> is reached.
    /// </summary>
    internal void AppendOutput(string line)
    {
        AppendLine(_stdout, ref _stdoutChars, line);
    }

    /// <summary>
    /// Adds a line of standard error, dropping the oldest line once <see cref="ManagedProcessConfig.MaxOutputLines"/> is reached.
    /// </summary>
    internal void AppendError(string line)
    {
        AppendLine(_stderr, ref _stderrChars, line);
    }

    private void AppendLine(Queue<string> lines, ref int totalChars, string line)
    {
        lock (lines)
        {
            lines.Enqueue(line);
            totalChars += line.Length;

            // Drop the oldest lines so a long-running process can't grow memory without limit.
            // Count > 1 keeps the newest line, the reader already cut it to MaxOutputChars.
            while (lines.Count > 1)
            {
                bool isOverLineLimit = false;
                bool isOverCharLimit = false;

                if (_maxOutputLines > 0 && lines.Count > _maxOutputLines)
                {
                    isOverLineLimit = true;
                }

                if (_maxOutputChars > 0 && totalChars > _maxOutputChars)
                {
                    isOverCharLimit = true;
                }

                if (isOverLineLimit == false && isOverCharLimit == false)
                {
                    break;
                }

                string droppedLine = lines.Dequeue();
                totalChars -= droppedLine.Length;
            }
        }
    }

    /// <summary>
    /// Reads a redirected stream to the end and hands each line to <paramref name="appendLine"/>. Replaces
    /// BeginOutputReadLine, which buffers a whole line no matter how long it is (a child that never writes a newline
    /// grew the host's memory without limit). Characters past <paramref name="maxLineChars"/> are read and thrown
    /// away, so the child never blocks on a full pipe.
    /// </summary>
    internal static async Task ReadLinesAsync(StreamReader reader, Action<string> appendLine, int maxLineChars, ILogger? logger)
    {
        char[] buffer = new char[4096];
        StringBuilder currentLine = new StringBuilder();

        try
        {
            while (true)
            {
                int readCount = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                if (readCount == 0)
                {
                    break; // end of stream, the child closed it or exited
                }

                for (int i = 0; i < readCount; i++)
                {
                    char c = buffer[i];

                    if (c == '\r')
                    {
                        continue; // dropped so "\r\n" ends a line like ReadLine does
                    }

                    if (c == '\n')
                    {
                        appendLine(currentLine.ToString());
                        currentLine.Clear();

                        continue;
                    }

                    // Past the limit the char is just thrown away, but the loop keeps reading so the pipe never fills up
                    if (maxLineChars <= 0 || currentLine.Length < maxLineChars)
                    {
                        currentLine.Append(c);
                    }
                }
            }

            // Last line without a newline at the end
            if (currentLine.Length > 0)
            {
                appendLine(currentLine.ToString());
            }
        }
        catch (Exception ex)
        {
            // The process was disposed or the pipe broke, the output read so far is kept
            logger?.LogDebug(ex, "Stopped reading process output.");
        }
    }

    private static string ReadLines(Queue<string> lines)
    {
        StringBuilder builder = new StringBuilder();

        lock (lines)
        {
            foreach (var line in lines)
            {
                builder.AppendLine(line);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Triggers cancellation, kills the process tree if it is still running, removes it from the
    /// <see cref="ProcessManager"/>, and disposes of process handles and stream buffers.
    /// </summary>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous disposal.</returns>
    public async ValueTask DisposeAsync()
    {
        if (_isDisposed == true)
        {
            return;
        }

        try
        {
            _cts.Cancel();

            if (MonitorTask != null)
            {
                await MonitorTask;
            }

            // The monitor only logs on cancel, it doesn't stop the child. Without this kill the child kept running
            // after dispose with nothing left that could stop it (no timeout, no shutdown cancel, key stuck as running).
            if (Process != null && Process.HasExited == false)
            {
                Process.Kill(true);

                _logger?.LogWarning($"Process '{ProcessKey}' was still running when disposed and was killed.");

                using CancellationTokenSource waitCTS = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await Process.WaitForExitAsync(waitCTS.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Do Nothing, this is expected
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error disposing process.");
        }
        finally
        {
            _isDisposed = true;

            RemoveFromManager?.Invoke();

            _cts.Dispose();
            Process?.Dispose();
        }
    }
}
