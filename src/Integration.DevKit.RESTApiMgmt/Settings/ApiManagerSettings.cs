/*
 * Copyright (c) 2026 AndrewM5
 * Licensed under the MIT License.
 * See LICENSE file in the project root for full license information.
 */

using System.Collections.Concurrent;

namespace Integration.DevKit.RESTApiMgmt.Settings;

/// <summary>
/// Represents the configuration for the <see cref="ApiManager"/>.
/// </summary>
public class ApiManagerSettings
{
    /// <summary>
    /// Gets or sets the global default timeout in seconds for HTTP requests.
    /// This value is used when a specific <see cref="ApiClientSettings.HttpTimeout_Seconds"/> is not provided.
    /// Default is 30 seconds.
    /// </summary>
    public int Default_HttpTimeout_Seconds { get; set; } = 30;

    /// <summary>
    /// Gets or sets the global default for the largest response body, in bytes, a client reads.
    /// Used when a specific <see cref="ApiClientSettings.MaxResponseContentBytes"/> is not provided.
    /// Default is 50 MB. Zero or negative means no limit (about 2 GB, the most <see cref="HttpClient"/> allows).
    /// </summary>
    /// <remarks>
    /// Every response is read fully into memory (and then into a string), so without a limit a huge response from a
    /// broken or hostile API, times every concurrent request, could run the app out of memory.
    /// </remarks>
    public long Default_MaxResponseContentBytes { get; set; } = 50 * 1024 * 1024; // 50 MB

    /// <summary>
    /// Gets or sets the registry of named <see cref="ApiClientSettings"/>.
    /// </summary>
    /// <value>
    /// A <see cref="ConcurrentDictionary{TKey, TValue}"/> where the key is the client name 
    /// and the value is the corresponding configuration.
    /// </value>
    public ConcurrentDictionary<string, ApiClientSettings> Clients { get; set; } = new ConcurrentDictionary<string, ApiClientSettings>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets whether this module logs through the logger factory supplied at registration.
    /// Defaults to <see langword="true"/>. Can be flipped at runtime via <see cref="ApiManager.RuntimeSettings"/>
    /// to silence/resume this module's logging without removing the app's logger.
    /// </summary>
    public bool EnableLogging { get; set; } = true;

    /// <summary>
    /// Gets or sets whether HTTP redirects (301, 302, 303, 307, 308) are followed when they stay on the same
    /// scheme, host, and port as the request. Redirects to any other origin are NEVER followed, the 3xx response
    /// comes back to the caller instead, so API keys and request bodies are not sent to another host.
    /// Defaults to <see langword="false"/> (no redirects are followed). Can be flipped at runtime via <see cref="ApiManager.RuntimeSettings"/>.
    /// </summary>
    public bool AllowSameOriginRedirects { get; set; } = false;

    /// <summary>
    /// Creates a new instance of <see cref="ApiManagerSettings"/> with a deep copy of the <see cref="Clients"/>
    /// collection, preserving <see cref="Default_HttpTimeout_Seconds"/>, <see cref="EnableLogging"/> and <see cref="AllowSameOriginRedirects"/>.
    /// </summary>
    /// <returns>A new <see cref="ApiManagerSettings"/> instance containing a copy of the current client definitions.</returns>
    public ApiManagerSettings Clone()
    {
        return new ApiManagerSettings {
            Default_HttpTimeout_Seconds = Default_HttpTimeout_Seconds,
            Default_MaxResponseContentBytes = Default_MaxResponseContentBytes,
            // Case-insensitive like the client cache, so "testclient" finds "TestClient"
            Clients = new ConcurrentDictionary<string, ApiClientSettings>(Clients, StringComparer.OrdinalIgnoreCase),
            EnableLogging = EnableLogging,
            AllowSameOriginRedirects = AllowSameOriginRedirects
        };
    }
}
