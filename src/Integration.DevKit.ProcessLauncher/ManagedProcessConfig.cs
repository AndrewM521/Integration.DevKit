/*
 * Copyright (c) 2026 AndrewM5
 * Licensed under the MIT License.
 * See LICENSE file in the project root for full license information.
 */

namespace Integration.DevKit.ProcessLauncher;


/// <summary>
/// Configuration settings required to initialize and manage an external process.
/// </summary>
public class ManagedProcessConfig
{
    /// <summary>
    /// Gets a unique identifier used to track and reference the managed process instance.
    /// </summary>
    /// <value>
    /// A unique string identifier. If not explicitly provided, a new <see cref="Guid"/>
    /// is generated automatically.
    /// </value>
    public string ProcessKey { get; init; } = Guid.NewGuid().ToString();

    /// <summary>
    /// Gets the file path to the executable or the command to be executed.
    /// </summary>
    /// <value>
    /// The executable name or full path. Defaults to <see cref="string.Empty"/>.
    /// </value>
    public string Command { get; init; } = string.Empty;

    /// <summary>
    /// Gets the command-line arguments to be passed to the process at startup.
    /// </summary>
    /// <value>
    /// The string of arguments passed to the executable. Defaults to <see cref="string.Empty"/>.
    /// </value>
    public string Arguments { get; init; } = string.Empty;

    /// <summary>
    /// Gets a value indicating whether a visible window should be created for the process.
    /// </summary>
    /// <value>
    /// <see langword="true"/> to display a window; otherwise <see langword="false"/>.
    /// Defaults to <see langword="false"/> (background execution).
    /// </value>
    public bool ShowWindow { get; init; } = false;

    /// <summary>
    /// Gets the full path to the directory where the process will be executed.
    /// </summary>
    /// <value>
    /// The execution directory. Defaults to <see cref="Environment.CurrentDirectory"/>.
    /// </value>
    public string? WorkingDirectory { get; init; } = Environment.CurrentDirectory;

    /// <summary>
    /// Gets the maximum duration, in seconds, allowed for the process to run before being considered timed out.
    /// </summary>
    /// <value>
    /// Total seconds allowed for execution. Defaults to -1 (no timeout).
    /// </value>
    /// <remarks>
    /// Depending on implementation, exceeding this duration may trigger an automatic
    /// <see cref="ManagedProcess.Cancel(bool)"/> call.
    /// </remarks>
    public int TimeoutSeconds { get; set; } = -1;

    /// <summary>
    /// Gets the maximum number of lines kept for each of standard output and standard error.
    /// </summary>
    /// <value>
    /// Defaults to 10,000. When the limit is reached the oldest lines are dropped.
    /// Zero or negative keeps every line, which grows without limit for long-running, chatty processes.
    /// </value>
    public int MaxOutputLines { get; set; } = 10_000;

    /// <summary>
    /// Gets the maximum number of characters kept for each of standard output and standard error.
    /// </summary>
    /// <value>
    /// Defaults to 4,194,304 (4M chars, about 8 MB per stream). When the limit is reached the oldest lines are dropped,
    /// and a single line longer than the limit is cut off at the limit. Zero or negative keeps everything.
    /// </value>
    /// <remarks>
    /// <see cref="MaxOutputLines"/> alone does not bound memory, a child that writes one huge line (or never writes a
    /// newline) would be buffered in full. The output is still read to the end so the child never blocks on a full pipe.
    /// </remarks>
    public int MaxOutputChars { get; set; } = 4 * 1024 * 1024; // 4M chars

    /// <summary>
    /// Gets a value indicating whether the process is launched through the operating system shell.
    /// </summary>
    /// <value>
    /// Defaults to <see langword="false"/>. Only set this when shell features are needed (opening a document or URL
    /// with its associated app, shell verbs). Output is never captured when this is <see langword="true"/>.
    /// </value>
    /// <remarks>
    /// NOTE: with the shell, a bare <see cref="Command"/> like "cmd.exe" is looked up in <see cref="WorkingDirectory"/>
    /// FIRST, so anyone who can write a file into that directory can replace the program. Use a fully qualified
    /// <see cref="Command"/> path when this is on. <see cref="ShowWindow"/> does not need this setting.
    /// </remarks>
    public bool UseShellExecute { get; init; } = false;
}
