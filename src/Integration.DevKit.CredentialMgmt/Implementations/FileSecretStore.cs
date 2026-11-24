/*
 * Copyright (c) 2026 AndrewM5
 * Licensed under the MIT License.
 * See LICENSE file in the project root for full license information.
 */

using Integration.DevKit.Core;
using Integration.DevKit.Core.Logging;
using Integration.DevKit.CredentialMgmt.Abstractions;
using Integration.DevKit.ThreadLocks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Runtime.ExceptionServices;
using System.Text;

namespace Integration.DevKit.CredentialMgmt.Implementations;

/// <summary>
/// A file-based implementation of <see cref="SecretStoreBase"/> that persists encrypted JSON
/// dictionaries to the local file system.
/// </summary>
/// <remarks>
/// This store organizes secrets into ".secret" files. Each file contains a dictionary of keys and values,
/// all of which are encrypted as a single block, bound to that container's file name, so a file copied over
/// another container's file fails to decrypt instead of handing out the wrong secrets.
/// <para/>
/// Every public method locks around its full read-modify-write sequence, keyed on the container's file path, so
/// names that map to the same file share one lock. The lock is held at two levels: a <see cref="ThreadLockManager"/>
/// lock for threads in this process, and (for writes) a "&lt;container&gt;.secret.lock" file opened exclusively for OTHER processes
/// (several service instances, or a separate rotation tool) using the same SecretsFolder. Without this, two
/// concurrent calls against the same container could both read the same starting state and one would silently
/// overwrite the other's change on save, bringing back a deleted or rotated key.
/// </remarks>
public class FileSecretStore : SecretStoreBase
{
    private const int LockTimeoutMs = 5000;
    private const int LockRetryDelayMs = 25;

    // Files written in the container-bound format start with this. Data Protection output is base64url, which never
    // contains ':', so a file without it is always the old format.
    private const string BoundFormatPrefix = "v2:";

    private readonly string _secretsDir;
    private readonly ThreadLockManager _threadLockManager;
    private readonly ILogger? _logger;

    /// <summary>
    /// Gets or sets whether this store logs through the logger factory supplied at construction.
    /// Defaults to <see langword="true"/>. Can be flipped at runtime to silence/resume this store's
    /// logging without removing the app's logger.
    /// </summary>
    public bool EnableLogging { get; set; } = true;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSecretStore"/> class.
    /// </summary>
    /// <param name="provider">The <see cref="IDataProtectionProvider"/> used for cryptographic operations.</param>
    /// <param name="applicationName">The name of the application, used to identify the store and isolate its data.</param>
    /// <param name="secretsDir">The root directory path where the encrypted secret files will be saved.</param>
    /// <param name="threadLockManager">
    /// Used to serialize concurrent access to the same container's underlying file across all of
    /// <see cref="SetKey"/>/<see cref="GetKey"/>/<see cref="DeleteKey"/>/<see cref="DeleteSecret"/>.
    /// </param>
    /// <param name="loggerFactory">Optional factory to resolve the "FileSecretStore" logger.</param>
    /// <param name="enableLogging">The initial value of <see cref="EnableLogging"/>.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="threadLockManager"/> is null.</exception>
    public FileSecretStore(
        IDataProtectionProvider provider,
        string applicationName,
        string secretsDir,
        ThreadLockManager threadLockManager,
        ILoggerFactory? loggerFactory = null,
        bool enableLogging = true) : base(provider, "FileSecretStore", applicationName)
    {
        _secretsDir = secretsDir;
        _threadLockManager = threadLockManager ?? throw new ArgumentNullException(nameof(threadLockManager));

        EnableLogging = enableLogging;
        _logger = loggerFactory?.CreateConditionalLogger<FileSecretStore>(() => EnableLogging);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <b>Atomic Write Pattern:</b> To ensure data integrity, this method writes to a temporary file
    /// (<c>.tmp</c>) first. Once the write is successful, it replaces the original file. This prevents
    /// partial writes or file corruption in the event of an application crash or power loss.
    /// </remarks>
    public override NullOperationResult SetKey(string fileName, string key, string value)
    {
        var result = new NullOperationResult();
        // Lock on the file itself: names that clean up to the same file (e.g. "a/b" and "a_b") must share one lock
        var getPath = GetFilePath(fileName);
        if (!getPath.MethodSuccess)
        {
            return result.SetMethodFailure(getPath.Exception);
        }

        string lockKey = getPath.Result;

        var enterLock = _threadLockManager.TryEnterSyncLock(lockKey, LockTimeoutMs);
        if (!enterLock.MethodSuccess)
        {
            _logger?.LogWarning($"Timed out waiting for lock '{lockKey}' while setting key '{key}'.");

            return result.SetMethodFailure(enterLock.Exception);
        }

        try
        {
            var filePath = getPath.Result;

            using FileStream? fileLock = AcquireFileLock(filePath, createDirectory: true);

            var getDecryptedContent = Load(filePath);
            if (!getDecryptedContent.MethodSuccess)
            {
                ExceptionDispatchInfo.Throw(getDecryptedContent.Exception);
            }

            getDecryptedContent.Result[key] = value;

            Save(filePath, getDecryptedContent.Result);

            _logger?.LogDebug($"Set key '{key}' in secret '{fileName}'.");

            return result.SetMethodSuccess();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, $"Failed to set key '{key}' in secret '{fileName}'.");

            return result.SetMethodFailure(ex);
        }
        finally
        {
            _threadLockManager.TryExitSyncLock(lockKey);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// If the specified <paramref name="key"/> does not exist within the file, a failed
    /// <see cref="OperationResult{T}"/> wrapping a <see cref="KeyNotFoundException"/> is returned
    /// rather than thrown.
    /// </remarks>
    public override OperationResult<string> GetKey(string fileName, string key)
    {
        var result = new OperationResult<string>();
        // Lock on the file itself: names that clean up to the same file (e.g. "a/b" and "a_b") must share one lock
        var getPath = GetFilePath(fileName);
        if (!getPath.MethodSuccess)
        {
            return result.SetMethodFailure(getPath.Exception);
        }

        string lockKey = getPath.Result;

        var enterLock = _threadLockManager.TryEnterSyncLock(lockKey, LockTimeoutMs);
        if (!enterLock.MethodSuccess)
        {
            return result.SetMethodFailure(enterLock.Exception);
        }

        try
        {
            // No cross-process file lock for reads: saves replace the file atomically, so a read always sees a whole file
            var getDecryptedContent = Load(getPath.Result);
            if (!getDecryptedContent.MethodSuccess)
            {
                ExceptionDispatchInfo.Throw(getDecryptedContent.Exception);
            }

            if (!getDecryptedContent.Result.TryGetValue(key, out var raw))
            {
                throw new KeyNotFoundException($"Secret '{key}' not found");
            }

            var value = GetString(raw);

            return result.SetMethodSuccess(value);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, $"Failed to get key '{key}' from secret '{fileName}'.");

            return result.SetMethodFailure(ex);
        }
        finally
        {
            _threadLockManager.TryExitSyncLock(lockKey);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// This method is idempotent. If the file or the key does not exist, it returns a successful result.
    /// Changes are committed using the atomic write pattern.
    /// </remarks>
    public override NullOperationResult DeleteKey(string fileName, string key)
    {
        var result = new NullOperationResult();
        // Lock on the file itself: names that clean up to the same file (e.g. "a/b" and "a_b") must share one lock
        var getPath = GetFilePath(fileName);
        if (!getPath.MethodSuccess)
        {
            return result.SetMethodFailure(getPath.Exception);
        }

        string lockKey = getPath.Result;

        var enterLock = _threadLockManager.TryEnterSyncLock(lockKey, LockTimeoutMs);
        if (!enterLock.MethodSuccess)
        {
            return result.SetMethodFailure(enterLock.Exception);
        }

        try
        {
            var filePath = getPath.Result;

            using FileStream? fileLock = AcquireFileLock(filePath, createDirectory: false);

            if (!FileUtils.DoesFileExist(filePath))
            {
                // Nothing to delete — treat as success
                return result.SetMethodSuccess();
            }

            var getDecryptedContent = Load(filePath);
            if (!getDecryptedContent.MethodSuccess)
            {
                ExceptionDispatchInfo.Throw(getDecryptedContent.Exception);
            }

            if (!getDecryptedContent.Result.Remove(key))
            {
                // Key not found — your design choice:
                // Either treat as success or failure.
                // I recommend success for idempotency.
                return result.SetMethodSuccess();
            }

            Save(filePath, getDecryptedContent.Result);

            return result.SetMethodSuccess();
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
        finally
        {
            _threadLockManager.TryExitSyncLock(lockKey);
        }
    }

    /// <inheritdoc />
    public override NullOperationResult DeleteSecret(string fileName)
    {
        var result = new NullOperationResult();
        // Lock on the file itself: names that clean up to the same file (e.g. "a/b" and "a_b") must share one lock
        var getPath = GetFilePath(fileName);
        if (!getPath.MethodSuccess)
        {
            return result.SetMethodFailure(getPath.Exception);
        }

        string lockKey = getPath.Result;

        var enterLock = _threadLockManager.TryEnterSyncLock(lockKey, LockTimeoutMs);
        if (!enterLock.MethodSuccess)
        {
            return result.SetMethodFailure(enterLock.Exception);
        }

        try
        {
            using FileStream? fileLock = AcquireFileLock(getPath.Result, createDirectory: false);

            if (FileUtils.DoesFileExist(getPath.Result))
            {
                var deleteFile = FileUtils.DeleteFile(getPath.Result);
                if (!deleteFile.MethodSuccess)
                {
                    ExceptionDispatchInfo.Throw(deleteFile.Exception);
                }
            }

            // The .lock file is left on purpose: deleting it while another process waits on it would let two processes
            // each lock a different file under the same name

            return result.SetMethodSuccess();
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
        finally
        {
            _threadLockManager.TryExitSyncLock(lockKey);
        }
    }

    /// <summary>
    /// Converts every ".secret" file of this store that is still in the old format (encrypted without being bound to
    /// its container) to the container-bound format. Files already in the new format are left alone.
    /// </summary>
    /// <returns>
    /// An <see cref="OperationResult{T}"/> with the number of files converted. If any file fails (e.g. it can't be
    /// decrypted with this key ring), the others are still converted and the result fails with an
    /// <see cref="AggregateException"/> naming each failed file.
    /// </returns>
    /// <remarks>
    /// Run this once after upgrading from a version that wrote the old format. Until a file is converted, the regular
    /// methods refuse to read it. Safe to run again, and safe while other processes use the store.
    /// <para/>
    /// NOTE: an old-format file can't be checked against its container name (that's what the old format lacks), so an
    /// old file that was already copied over another container's file before converting is converted under the new name.
    /// </remarks>
    public OperationResult<int> ConvertLegacyFiles()
    {
        var result = new OperationResult<int>();
        int convertedCount = 0;
        List<Exception> errors = new List<Exception>();

        try
        {
            if (Directory.Exists(_secretsDir) == false)
            {
                return result.SetMethodSuccess(0); // nothing stored yet
            }

            string storePrefix = StoreName + "_";

            foreach (string filePath in Directory.GetFiles(_secretsDir, "*.secret"))
            {
                string fileNameStr = Path.GetFileName(filePath);

                // Only this store's containers, and never the .secret.tmp / .secret.lock files next to them
                if (fileNameStr.StartsWith(storePrefix, StringComparison.Ordinal) == false || fileNameStr.EndsWith(".secret", StringComparison.Ordinal) == false)
                {
                    continue;
                }

                var convertFile = ConvertLegacyFile(filePath);
                if (!convertFile.MethodSuccess)
                {
                    errors.Add(new InvalidOperationException($"Secret file '{fileNameStr}' could not be converted.", convertFile.Exception));
                    continue;
                }

                if (convertFile.Result == true)
                {
                    convertedCount++;
                }
            }

            _logger?.LogInformation($"Converted {convertedCount} secret file(s) to the container-bound format, {errors.Count} failed.");

            if (errors.Count > 0)
            {
                throw new AggregateException(errors);
            }

            return result.SetMethodSuccess(convertedCount);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to convert one or more secret files to the container-bound format.");

            return result.SetMethodFailure(ex);
        }
    }

    /// <summary>
    /// Converts one old-format file in place, under both locks. Returns <see langword="false"/> if it was already converted.
    /// </summary>
    private OperationResult<bool> ConvertLegacyFile(string filePath)
    {
        var result = new OperationResult<bool>();

        string lockKey = filePath;

        var enterLock = _threadLockManager.TryEnterSyncLock(lockKey, LockTimeoutMs);
        if (!enterLock.MethodSuccess)
        {
            return result.SetMethodFailure(enterLock.Exception);
        }

        try
        {
            using FileStream? fileLock = AcquireFileLock(filePath, createDirectory: false);

            if (!FileUtils.DoesFileExist(filePath))
            {
                return result.SetMethodSuccess(false); // deleted since the folder was listed
            }

            var getContent = FileUtils.ReadFileText(filePath);
            if (!getContent.MethodSuccess)
            {
                ExceptionDispatchInfo.Throw(getContent.Exception);
            }

            string content = getContent.Result.Trim();

            if (content.StartsWith(BoundFormatPrefix, StringComparison.Ordinal))
            {
                return result.SetMethodSuccess(false); // already in the new format
            }

            // Old format: the store-wide protector with no container binding
            var parseContent = ParseContainer(Decrypt(content));
            if (!parseContent.MethodSuccess)
            {
                ExceptionDispatchInfo.Throw(parseContent.Exception);
            }

            Save(filePath, parseContent.Result);

            _logger?.LogDebug($"Converted secret file '{Path.GetFileName(filePath)}' to the container-bound format.");

            return result.SetMethodSuccess(true);
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
        finally
        {
            _threadLockManager.TryExitSyncLock(lockKey);
        }
    }

    /// <summary>
    /// Opens "&lt;container&gt;.secret.lock" exclusively, so other processes using the same SecretsFolder wait for this one.
    /// The OS releases it when the stream is disposed or the process dies, so a crash never leaves it stuck.
    /// </summary>
    /// <param name="filePath">The container's .secret file path.</param>
    /// <param name="createDirectory">
    /// <see langword="true"/> to create SecretsFolder if it's missing. When <see langword="false"/> and the folder is
    /// missing, there's no file to protect, so no lock is taken and <see langword="null"/> is returned.
    /// </param>
    /// <returns>The open lock stream to dispose when done, or <see langword="null"/>.</returns>
    /// <exception cref="TimeoutException">Thrown if another process holds the lock for longer than the lock timeout.</exception>
    private FileStream? AcquireFileLock(string filePath, bool createDirectory)
    {
        if (Directory.Exists(_secretsDir) == false)
        {
            if (createDirectory == false)
            {
                return null; // nothing on disk yet
            }

            Directory.CreateDirectory(_secretsDir);
        }

        string lockPath = filePath + ".lock";
        Stopwatch timer = Stopwatch.StartNew();

        while (true)
        {
            try
            {
                // FileShare.None is an exclusive lock on Windows and a flock on Linux/macOS
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (DirectoryNotFoundException)
            {
                throw; // the folder was removed, waiting won't help
            }
            catch (IOException ex)
            {
                // Held by another process
                if (timer.ElapsedMilliseconds >= LockTimeoutMs)
                {
                    throw new TimeoutException($"Timed out after {LockTimeoutMs}ms waiting for another process to release '{lockPath}'.", ex);
                }

                Thread.Sleep(LockRetryDelayMs);
            }
        }
    }

    /// <summary>
    /// Loads the encrypted file from disk, decrypts it, and deserializes the JSON content.
    /// Only the container-bound format is read; an old-format file fails until <see cref="ConvertLegacyFiles"/> is run.
    /// </summary>
    /// <param name="path">The full path to the secret file.</param>
    /// <returns>A result containing a dictionary of secret keys and values. Returns an empty dictionary if the file does not exist.</returns>
    private OperationResult<Dictionary<string, object>> Load(string path)
    {
        var result = new OperationResult<Dictionary<string, object>>();

        try
        {
            if (!FileUtils.DoesFileExist(path))
            {
                return result.SetMethodSuccess(new Dictionary<string, object>());
            }

            var getContent = FileUtils.ReadFileText(path);
            if (!getContent.MethodSuccess)
            {
                ExceptionDispatchInfo.Throw(getContent.Exception);
            }

            string content = getContent.Result.Trim();

            if (content.StartsWith(BoundFormatPrefix, StringComparison.Ordinal) == false)
            {
                // NOTE: SetKey on such a file fails too, instead of overwriting the secrets it holds with a new container
                throw new CryptographicException($"Secret file '{Path.GetFileName(path)}' is in the old format, which isn't bound to its container. Call {nameof(ConvertLegacyFiles)}() once to convert it.");
            }

            string json;

            try
            {
                json = Decrypt(content.Substring(BoundFormatPrefix.Length), GetSubPurpose(path));
            }
            catch (CryptographicException ex)
            {
                throw new CryptographicException($"Secret file '{Path.GetFileName(path)}' could not be decrypted for this container. It may have been copied from another container's file, or the key ring changed.", ex);
            }

            var parseContent = ParseContainer(json);
            if (!parseContent.MethodSuccess)
            {
                ExceptionDispatchInfo.Throw(parseContent.Exception);
            }

            return result.SetMethodSuccess(parseContent.Result);
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
    }

    /// <summary>
    /// Deserializes a decrypted container's JSON into its key/value dictionary.
    /// </summary>
    private static OperationResult<Dictionary<string, object>> ParseContainer(string json)
    {
        var result = new OperationResult<Dictionary<string, object>>();

        try
        {
            var getParsedObj = JsonUtils.DeserializeJsonToObject(json);
            if (!getParsedObj.MethodSuccess)
            {
                ExceptionDispatchInfo.Throw(getParsedObj.Exception);
            }

            if (getParsedObj.Result is not Dictionary<string, object> parsedDictionary)
            {
                throw new Exception("Parsed object is not a Dictionary<string, object>");
            }

            return result.SetMethodSuccess(parsedDictionary);
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
    }

    /// <summary>
    /// Encrypts the container and replaces its file atomically. Must be called while holding both locks.
    /// </summary>
    private void Save(string filePath, Dictionary<string, object> content)
    {
        var getJson = JsonUtils.SerializeObjectToJson(content);
        if (!getJson.MethodSuccess)
        {
            ExceptionDispatchInfo.Throw(getJson.Exception);
        }

        byte[] encrypted = Encoding.UTF8.GetBytes(BoundFormatPrefix + Encrypt(getJson.Result, GetSubPurpose(filePath)));
        string tmpFilePath = filePath + ".tmp";

        Directory.CreateDirectory(_secretsDir);

        using (var stream = new FileStream(tmpFilePath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(encrypted);

            // Force the bytes to disk before the move, or a power cut can leave an empty file in place of the secrets
            stream.Flush(flushToDisk: true);
        }

        File.Move(tmpFilePath, filePath, overwrite: true);
    }

    /// <summary>
    /// The sub-purpose a container's ciphertext is bound to: its file name, lower-cased because Windows treats
    /// "SQLClient(Main)" and "SQLClient(main)" as the same file and both must decrypt it.
    /// </summary>
    private static string GetSubPurpose(string filePath)
    {
        return Path.GetFileName(filePath).ToLowerInvariant();
    }

    /// <summary>
    /// Generates a sanitized file path by replacing invalid characters with underscores.
    /// </summary>
    /// <param name="keyName">The requested name for the secret container.</param>
    /// <returns>The sanitized absolute path to the file.</returns>
    private OperationResult<string> GetFilePath(string keyName)
    {
        var result = new OperationResult<string>();

        try
        {
            foreach (var c in Path.GetInvalidFileNameChars())
            {
                keyName = keyName.Replace(c, '_');
            }

            string path = Path.Combine(_secretsDir, $"{StoreName}_{keyName}.secret");

            return result.SetMethodSuccess(path);
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
    }

    /// <summary>
    /// Handles extraction of strings from various types, including <see cref="JsonElement"/>
    /// types returned by the JSON deserializer.
    /// </summary>
    private static string GetString(object value)
    {
        return value switch
        {
            string s => s,
            JsonElement je when je.ValueKind == JsonValueKind.String => je.GetString()!,
            JsonElement je => je.ToString(),
            _ => value.ToString()!
        };
    }
}
