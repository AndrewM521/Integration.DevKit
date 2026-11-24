/*
 * Copyright (c) 2026 AndrewM5
 * Licensed under the MIT License.
 * See LICENSE file in the project root for full license information.
 */

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using System.Data;
using Integration.DevKit.Core;
using Integration.DevKit.CredentialMgmt.Contracts;
using Integration.DevKit.SQLMgmt.Settings;
using System.Runtime.ExceptionServices;

namespace Integration.DevKit.SQLMgmt;

/// <summary>
/// SQL Database Client capable of executing commands,
/// managing credentials, and testing connectivity both synchronously and asynchronously.
/// </summary>
public class SQLClient : IDisposable
{
    /// <summary>
    /// Gets or sets the configuration settings used by the client at runtime.
    /// </summary>
    public SQLClientSettings RuntimeSettings { get; set; }

    /// <summary>
    /// Gets or sets the unique name or identifier for this client instance.
    /// </summary>
    /// <value>A string representing the name of the client, used for logging or identification.</value>
    public string ClientName { get; set; }

    private readonly ILogger? _logger;

    private const string NoSecretStore = "SecretStore has not been set. Call SetSecretStore()";
    private const string ConnectionStringKey = "ConnectionString";

    private readonly string _secretStoreFileName;
    private ISecretStore? _secretStore;
     
    private SqlConnection? _mainSqlConnection;

    // Connection string read from the secret store; cleared whenever the store or its value changes through this client
    private string? _cachedConnectionString;
    private readonly SemaphoreSlim _connectionLock = new SemaphoreSlim(1, 1);

    // Bumped every time the credentials or the store change through this client. A query that read the store under an
    // older version doesn't cache what it read, and a single connection opened under an older version is replaced.
    private int _credentialVersion;
    private int _mainConnectionVersion;
    private readonly object _cacheLock = new object();

    /// <summary>
    /// Initializes a new instance of the <see cref="SQLClient"/> class.
    /// </summary>
    /// <param name="clientName">The unique name identifying this specific client instance.</param>
    /// <param name="settings">The configuration and connectivity settings.</param>
    /// <param name="logger">An optional logger instance for diagnostic reporting.</param>
    internal SQLClient(string clientName, SQLClientSettings settings, ILogger? logger = null)
    {
        ClientName = clientName;

        _secretStoreFileName = $"SQLClient({ClientName})";
        _logger = logger;

        RuntimeSettings = settings;
    }

    /// <summary>
    /// Injects a secret store implementation to be used for secure credential retrieval.
    /// </summary>
    /// <param name="secretStore">The implementation of <see cref="ISecretStore"/> to use.</param>
    public void SetSecretStore(ISecretStore secretStore)
    {
        _secretStore = secretStore;

        InvalidateCredentials();
    }

    #region Asyncronous Methods
    /// <summary>
    /// Asynchronously tests the connection to the SQL server using the current <see cref="RuntimeSettings"/>.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>An <see cref="OperationResult{T}"/> indicating success and containing a boolean result where <see langword="true"/> means the connection is valid.</returns>
    public async Task<OperationResult<bool>> TestSqlConnectionAsync(CancellationToken cancellationToken = default)
    {
        var result = new OperationResult<bool>();

        // A tiny query proves the server is actually responding, not just that a pooled connection exists
        var run = await ExecuteAsync("SELECT 1;", CommandType.Text, 30, cmd => cmd.ExecuteScalarAsync(cancellationToken), null, cancellationToken).ConfigureAwait(false);
        if (!run.MethodSuccess)
        {
            return result.SetMethodFailure(run.Exception);
        }

        return result.SetMethodSuccess(true);
    }

    /// <summary>
    /// Asynchronously executes a Custom SQL statement, providing direct access to the <see cref="SqlCommand"/> for custom processing.
    /// </summary>
    /// <param name="sqlStatement">The SQL text or stored procedure name to execute.</param>
    /// <param name="commandType">Specifies how the <paramref name="sqlStatement"/> is interpreted.</param>
    /// <param name="processCommand">An asynchronous function to process the <see cref="SqlCommand"/> before or during execution.</param>
    /// <param name="commandTimeoutSeconds">An optional command timeout in seconds. Defaults to 30 seconds</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <see cref="NullOperationResult"/> indicating the success or failure of the operation.</returns>
    public Task<NullOperationResult> RunCustomCommandAsync(string sqlStatement, CommandType commandType, Func<SqlCommand, Task> processCommand,
            int commandTimeoutSeconds = 30, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(sqlStatement, commandType, commandTimeoutSeconds, processCommand, "SQL Custom Command", cancellationToken);
    }

    /// <summary>
    /// Asynchronously executes a Non-Query SQL statement and returns the number of rows affected.
    /// </summary>
    /// <param name="sqlStatement">The SQL text or stored procedure name to execute.</param>
    /// <param name="commandType">Specifies how the <paramref name="sqlStatement"/> is interpreted (e.g., Text or StoredProcedure).</param>
    /// <param name="configureParameters">An optional action to populate the <see cref="SqlParameterCollection"/> before execution.</param>
    /// <param name="commandTimeoutSeconds">An optional command timeout in seconds. Defaults to 30 seconds</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>An <see cref="OperationResult{T}"/> containing the number of rows affected.</returns>
    public async Task<OperationResult<int>> RunNonQueryCommandAsync(string sqlStatement, CommandType commandType,
        Action<SqlParameterCollection>? configureParameters = null, int commandTimeoutSeconds = 30, CancellationToken cancellationToken = default)
    {
        var result = new OperationResult<int>();
        int count = 0;

        var run = await ExecuteAsync(sqlStatement, commandType, commandTimeoutSeconds, async cmd =>
        {
            configureParameters?.Invoke(cmd.Parameters);

            count = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, "SQL NonQuery Command", cancellationToken).ConfigureAwait(false);

        if (!run.MethodSuccess)
        {
            return result.SetMethodFailure(run.Exception);
        }

        return result.SetMethodSuccess(count);
    }

    /// <summary>
    /// Asynchronously executes a query and provides a <see cref="SqlDataReader"/> to a callback for processing results.
    /// </summary>
    /// <param name="sqlStatement">The SQL query to execute.</param>
    /// <param name="commandType">Specifies how the <paramref name="sqlStatement"/> is interpreted.</param>
    /// <param name="processReader">An asynchronous function to handle the data reading logic using the provided <see cref="SqlDataReader"/>.</param>
    /// <param name="configureParameters">An optional action to populate the <see cref="SqlParameterCollection"/>.</param>
    /// <param name="commandTimeoutSeconds">An optional command timeout in seconds. Defaults to 30 seconds</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <see cref="NullOperationResult"/> indicating the success or failure of the operation.</returns>
    public Task<NullOperationResult> RunDataReaderAsync(string sqlStatement, CommandType commandType, Func<SqlDataReader, Task> processReader,
        Action<SqlParameterCollection>? configureParameters = null, int commandTimeoutSeconds = 30, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(sqlStatement, commandType, commandTimeoutSeconds, async cmd =>
        {
            configureParameters?.Invoke(cmd.Parameters);

            // The caller gets access to the reader but not ownership of it, so it is always disposed here
            var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using var readerScope = reader.ConfigureAwait(false);

            await processReader(reader).ConfigureAwait(false);
        }, "SQL Data Reader", cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="work"/> against an open command: takes the shared-connection lock when
    /// <see cref="SQLClientSettings.UseSingleConnection"/> is on, opens the connection, and always cleans up.
    /// </summary>
    /// <remarks><c>gcLabel</c> names the forced garbage collection after the call; <see langword="null"/> skips it.</remarks>
    /// <returns>A failed result for any error, including a canceled wait for the lock; it never throws.</returns>
    private async Task<NullOperationResult> ExecuteAsync(string sqlStatement, CommandType commandType, int commandTimeoutSeconds,
        Func<SqlCommand, Task> work, string? gcLabel, CancellationToken cancellationToken)
    {
        var result = new NullOperationResult();

        bool lockAcquired = false;
        SqlConnection? conn = null;

        try
        {
            // Take the lock before touching the shared connection, or another caller can dispose it under us.
            if (RuntimeSettings.UseSingleConnection)
            {
                await _connectionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                lockAcquired = true;
            }

            var getConnection = GetConnection();
            if (!getConnection.MethodSuccess)
            {
                ExceptionDispatchInfo.Throw(getConnection.Exception);
            }

            conn = getConnection.Result;

            SqlCommand cmd = new SqlCommand(sqlStatement, conn)
            {
                CommandType = commandType,
                CommandTimeout = commandTimeoutSeconds
            };
            await using var cmdScope = cmd.ConfigureAwait(false);

            try
            {
                if (conn.State != ConnectionState.Open)
                {
                    await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                }

                await work(cmd).ConfigureAwait(false);
            }
            finally
            {
                cmd.Parameters.Clear();
            }

            return result.SetMethodSuccess();
        }
        catch (Exception ex)
        {
            // A failed or canceled call can leave an open transaction or session state on the shared connection.
            // Drop it (we hold the lock) so the next caller never inherits it.
            if (RuntimeSettings.UseSingleConnection == true && conn != null && conn == _mainSqlConnection)
            {
                _mainSqlConnection = null;
                await conn.DisposeAsync().ConfigureAwait(false);
            }

            return result.SetMethodFailure(ex);
        }
        finally
        {
            if (conn != null && !RuntimeSettings.UseSingleConnection)
            {
                await conn.DisposeAsync().ConfigureAwait(false);
            }

            if (lockAcquired)
            {
                _connectionLock.Release();
            }

            if (gcLabel != null)
            {
                await GCManager.CallGC_Collect(gcLabel).ConfigureAwait(false);
            }
        }
    }
    #endregion

    #region Syncronous Methods
    /// <summary>
    /// Synchronously tests the connection to the SQL server.
    /// </summary>
    /// <returns>An <see cref="OperationResult{T}"/> containing a boolean indicating if the connection was successful.</returns>
    public OperationResult<bool> TestSqlConnection()
    {
        return TestSqlConnectionAsync().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Synchronously executes a custom SQL statement, providing direct access to the <see cref="SqlCommand"/> via a callback.
    /// </summary>
    /// <param name="sqlStatement">The SQL text or stored procedure name to execute.</param>
    /// <param name="commandType">Specifies how the <paramref name="sqlStatement"/> is interpreted.</param>
    /// <param name="processCommand">An asynchronous function (invoked synchronously) to process the <see cref="SqlCommand"/>.</param>
    /// <param name="commandTimeoutSeconds">An optional command timeout in seconds. Defaults to 30 seconds</param>
    /// <returns>A <see cref="NullOperationResult"/> indicating success or failure.</returns>
    public NullOperationResult RunCustomCommand(string sqlStatement, CommandType commandType,
        Func<SqlCommand, Task> processCommand, int commandTimeoutSeconds = 30)
    {
        return RunCustomCommandAsync(sqlStatement, commandType, command => processCommand(command), commandTimeoutSeconds).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Synchronously executes a Non-Query SQL statement and returns the number of rows affected.
    /// </summary>
    /// <param name="sqlStatement">The SQL text or stored procedure name to execute.</param>
    /// <param name="commandType">Specifies how the <paramref name="sqlStatement"/> is interpreted.</param>
    /// <param name="configureParameters">An optional action to populate the <see cref="SqlParameterCollection"/>.</param>
    /// <param name="commandTimeoutSeconds">An optional command timeout in seconds. Defaults to 30 seconds</param>
    /// <returns>An <see cref="OperationResult{T}"/> containing the number of rows affected.</returns>
    public OperationResult<int> RunNonQueryCommand(string sqlStatement, CommandType commandType,
        Action<SqlParameterCollection>? configureParameters = null, int commandTimeoutSeconds = 30)
    {
        return RunNonQueryCommandAsync(sqlStatement, commandType, configureParameters, commandTimeoutSeconds).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Synchronously executes a query and provides a <see cref="SqlDataReader"/> to a callback for processing.
    /// </summary>
    /// <param name="sqlStatement">The SQL query to execute.</param>
    /// <param name="commandType">Specifies how the <paramref name="sqlStatement"/> is interpreted.</param>
    /// <param name="processReader">An asynchronous function (invoked synchronously) to handle the data reading logic.</param>
    /// <param name="configureParameters">An optional action to populate the <see cref="SqlParameterCollection"/>.</param>
    /// <param name="commandTimeoutSeconds">An optional command timeout in seconds. Defaults to 30 seconds</param>
    /// <returns>A <see cref="NullOperationResult"/> indicating success or failure.</returns>
    public NullOperationResult RunDataReader(string sqlStatement, CommandType commandType, Func<SqlDataReader, Task> processReader,
        Action<SqlParameterCollection>? configureParameters = null, int commandTimeoutSeconds = 30)
    {
        return RunDataReaderAsync(sqlStatement, commandType, 
            reader => processReader(reader), configureParameters, commandTimeoutSeconds).GetAwaiter().GetResult();
    }
    #endregion

    #region Credentials
    /// <summary>
    /// Manually sets the connection string for the client.
    /// </summary>
    /// <param name="connectionString">The full SQL connection string.</param>
    /// <returns>A <see cref="NullOperationResult"/> indicating if the connection string was successfully applied.</returns>
    public NullOperationResult SetSecretStoreCredentials(string connectionString)
    {
        var result = new NullOperationResult();

        try
        {
            if (_secretStore == null)
            {
                throw new ArgumentNullException(NoSecretStore);
            }

            var setServerKey = _secretStore.SetKey(_secretStoreFileName, ConnectionStringKey, connectionString);

            // Even on failure: the store may have half-changed, and re-reading it is always safe
            InvalidateCredentials();

            if (!setServerKey.MethodSuccess)
            {
                ExceptionDispatchInfo.Throw(setServerKey.Exception);
            }

            return result.SetMethodSuccess();
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
    }

    /// <summary>
    /// Deletes a specific credential from the store based on the provided key.
    /// </summary>
    /// <param name="key">The key identifying the credential to remove.</param>
    /// <returns>A <see cref="NullOperationResult"/> indicating the result of the deletion.</returns>
    public NullOperationResult DeleteCredential(string key)
    {
        var result = new NullOperationResult();

        try
        {
            if (_secretStore == null)
            {
                throw new ArgumentNullException(NoSecretStore);
            }

            var deleteKey = _secretStore.DeleteKey(_secretStoreFileName, key);

            // AFTER the delete: clearing first let a query running in between re-cache the value being deleted
            InvalidateCredentials();

            return deleteKey;
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
    }

    /// <summary>
    /// Removes all stored credentials associated with this client instance.
    /// </summary>
    /// <returns>A <see cref="NullOperationResult"/> indicating the result of the deletion.</returns>
    public NullOperationResult DeleteAllCredentials()
    {
        var result = new NullOperationResult();

        try
        {
            if (_secretStore == null)
            {
                throw new ArgumentNullException(NoSecretStore);
            }

            var deleteSecret = _secretStore.DeleteSecret(_secretStoreFileName);

            // AFTER the delete: clearing first let a query running in between re-cache the value being deleted
            InvalidateCredentials();

            return deleteSecret;
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
    }

    /// <summary>
    /// Internal helper to resolve a specific credential key from the secret store.
    /// </summary>
    /// <param name="key">The specific key to retrieve.</param>
    /// <param name="defaultStr">The fallback value if the secret store is not available.</param>
    /// <returns>An <see cref="OperationResult{T}"/> containing the resolved string.</returns>
    private OperationResult<string> GetCredentials(string key, string defaultStr)
    {
        var result = new OperationResult<string>();

        try
        {
            if (_secretStore != null)
            {
                var getKey = _secretStore.GetKey(_secretStoreFileName, key);
                if (!getKey.MethodSuccess)
                {
                    ExceptionDispatchInfo.Throw(getKey.Exception);
                }

                return result.SetMethodSuccess(getKey.Result);
            }
            else
            {
                return result.SetMethodSuccess(defaultStr);
            }
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
    }

    /// <summary>
    /// Clears the cached connection string and bumps <see cref="_credentialVersion"/>, so the next query reads the
    /// store again and a shared connection opened with the old credentials is replaced.
    /// Called AFTER the store changes, so no query can read the old value and cache it once this returns.
    /// </summary>
    private void InvalidateCredentials()
    {
        lock (_cacheLock)
        {
            _credentialVersion++;
            _cachedConnectionString = null;
        }
    }
    #endregion

    /// <summary>
    /// Retrieves a SQL connection instance.
    /// Depending on <see cref="SQLClientSettings.UseSingleConnection"/>, this either returns a 
    /// cached instance or a new connection object.
    /// </summary>
    /// <returns>An <see cref="OperationResult{T}"/> containing the <see cref="SqlConnection"/>.</returns>
    private OperationResult<SqlConnection> GetConnection()
    {
        var result = new OperationResult<SqlConnection>();

        try
        {
            if (RuntimeSettings.UseSingleConnection)
            {
                int currentVersion = Volatile.Read(ref _credentialVersion);

                // An open connection stays logged in with whatever credentials it opened with. Without the version check,
                // queries kept running as the old login even after the credentials were rotated or deleted.
                bool isStale = false;

                if (_mainSqlConnection != null)
                {
                    if (_mainSqlConnection.State == ConnectionState.Broken || _mainSqlConnection.State == ConnectionState.Closed || _mainConnectionVersion != currentVersion)
                    {
                        isStale = true;
                    }
                }

                if (isStale == true)
                {
                    _mainSqlConnection!.Dispose();
                    _mainSqlConnection = null;
                }

                if (_mainSqlConnection == null)
                {
                    var getConnectionStr = GetConnectionString();
                    if (!getConnectionStr.MethodSuccess)
                    {
                        ExceptionDispatchInfo.Throw(getConnectionStr.Exception);
                    }

                    _mainSqlConnection = new SqlConnection(getConnectionStr.Result);
                    _mainConnectionVersion = currentVersion; // if it changed meanwhile, the next call sees the mismatch and replaces it
                }

                return result.SetMethodSuccess(_mainSqlConnection);
            }
            else
            {
                var getConnectionStr = GetConnectionString();
                if (!getConnectionStr.MethodSuccess)
                {
                    ExceptionDispatchInfo.Throw(getConnectionStr.Exception);
                }

                return result.SetMethodSuccess(new SqlConnection(getConnectionStr.Result));
            }
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
    }

    /// <summary>
    /// Generates the final connection string by prioritizing the <see cref="_secretStore"/> 
    /// over the hardcoded <see cref="RuntimeSettings"/>.
    /// </summary>
    /// <returns>An <see cref="OperationResult{T}"/> containing the resolved connection string.</returns>
    private OperationResult<string> GetConnectionString()
    {
        var result = new OperationResult<string>();

        try
        {
            // Read the secret store once: otherwise every query reads and decrypts the secret file first
            string? cached = _cachedConnectionString;
            if (cached != null)
            {
                return result.SetMethodSuccess(cached);
            }

            int versionBeforeRead = Volatile.Read(ref _credentialVersion);

            var getConnectionString = GetCredentials(ConnectionStringKey, RuntimeSettings.ConnectionString);
            if (!getConnectionString.MethodSuccess)
            {
                ExceptionDispatchInfo.Throw(getConnectionString.Exception);
            }

            if (_secretStore != null)
            {
                lock (_cacheLock)
                {
                    // If the credentials changed while we were reading, what we read may be the deleted or old value.
                    // Use it for this one call but don't cache it, or every later query would keep using it.
                    if (_credentialVersion == versionBeforeRead)
                    {
                        _cachedConnectionString = getConnectionString.Result;
                    }
                }
            }

            return result.SetMethodSuccess(getConnectionString.Result);
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
    }

    /// <summary>
    /// Disposes of any persistent database connections managed by this client.
    /// </summary>
    public void Dispose()
    {
        _mainSqlConnection?.Dispose();
        _connectionLock?.Dispose();
    }
}
