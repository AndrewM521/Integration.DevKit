using System.Globalization;
using Integration.DevKit.Core;

namespace Integration.DevKit.RESTApiMgmt;

/// <summary>
/// A utility class for constructing formatted endpoint URLs using various routing styles 
/// (Query String, Keyed Slashes, or Positional Slashes) based on a persistent base route.
/// </summary>
public class ApiEndpoint
{
    private string _route;

    /// <summary>
    /// Initializes a new instance of the <see cref="ApiEndpoint"/> class.
    /// </summary>
    /// <param name="route">The base route or path for the endpoint (e.g., "users" or "api/v1/orders").</param>
    public ApiEndpoint(string route)
    {
        _route = route.TrimEnd('/');
    }

    #region Asyncronous Methods
    /// <summary>
    /// Asynchronously constructs a URL with a standard query string appended (e.g., "route?key=value").
    /// </summary>
    /// <param name="queryParams">A dictionary of key-value pairs to include in the query string.</param>
    /// <returns>An <see cref="OperationResult{T}"/> containing the formatted URL string.</returns>
    /// <example>
    /// Base Route: "users/search"
    /// Params: { name = "John Doe", age = 30 }
    /// Result: "users/search?name=John%20Doe&amp;age=30"
    /// </example>
    public Task<OperationResult<string>> BuildQueryUrlAsync(Dictionary<string, object> queryParams)
    {
        // Nothing here waits on I/O; kept for callers that already use the async form
        return Task.FromResult(BuildQueryUrl(queryParams));
    }
    #endregion

    #region Syncronous Methods
    /// <summary>
    /// Returns the base route string provided during initialization.
    /// </summary>
    /// <returns>The unformatted base route.</returns>
    public string BuildUrl()
    {
        return _route;
    }

    /// <summary>
    /// Synchronously constructs a URL with a standard query string.
    /// </summary>
    /// <param name="queryParams">A dictionary of key-value pairs to include in the query string.</param>
    /// <returns>An <see cref="OperationResult{T}"/> containing the formatted URL string.</returns>
    /// <example>
    /// Base Route: "users/search"
    /// Params: { name = "John Doe", age = 30 }
    /// Result: "users/search?name=John%20Doe&amp;age=30"
    /// </example>
    public OperationResult<string> BuildQueryUrl(Dictionary<string, object> queryParams)
    {
        var result = new OperationResult<string>();

        try
        {
            string url = _route;

            if (queryParams == null || queryParams.Count == 0)
            {
                return result.SetMethodSuccess(url);
            }

            System.Text.StringBuilder queryStr = new System.Text.StringBuilder();
            foreach (var kvp in queryParams)
            {
                if (kvp.Value == null)
                {
                    continue;
                }

                if (queryStr.Length > 0)
                {
                    queryStr.Append('&');
                }

                queryStr.Append(Uri.EscapeDataString(kvp.Key));
                queryStr.Append('=');
                queryStr.Append(Uri.EscapeDataString(FormatValue(kvp.Value)));
            }

            // A route like "search?type=all" already has a query, so add to it instead of starting a second one
            string separator = "?";

            if (url.Contains('?'))
            {
                separator = "&";
            }

            url += separator + queryStr;

            return result.SetMethodSuccess(url);
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
    }

    /// <summary>
    /// Synchronously constructs a "Slash" style URL where keys and values are paired as path segments.
    /// </summary>
    /// <param name="queryParams">The dictionary of parameters to append as path segments.</param>
    /// <returns>An <see cref="OperationResult{T}"/> containing the formatted URL string.</returns>
    /// <example>
    /// Base Route: "products/filter"
    /// Params: { category = "Laptops" }
    /// Result: "products/filter/category/Laptops"
    /// </example>
    public OperationResult<string> BuildSlashUrl(Dictionary<string, object> queryParams)
    {
        var result = new OperationResult<string>();

        try
        {
            string url = _route;

            foreach (var kvp in queryParams)
            {
                if (kvp.Value != null)
                {
                    string keyStr = kvp.Key;
                    string valueStr = FormatValue(kvp.Value);

                    ThrowIfDotSegment(keyStr);
                    ThrowIfDotSegment(valueStr);

                    url += $"/{Uri.EscapeDataString(keyStr)}/{Uri.EscapeDataString(valueStr)}";
                }
            }

            return result.SetMethodSuccess(url);
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
    }

    /// <summary>
    /// Synchronously constructs a "Positional" style URL where only values are appended as path segments.
    /// </summary>
    /// <param name="queryParams">The ordered list of values to append to the path.</param>
    /// <returns>An <see cref="OperationResult{T}"/> containing the formatted URL string.</returns>
    /// <example>
    /// Base Route: "orders/details"
    /// Params: [ 12345, "full" ]
    /// Result: "orders/details/12345/full"
    /// </example>
    public OperationResult<string> BuildPositionalUrl(List<object> queryParams)
    {
        var result = new OperationResult<string>();

        try
        {
            string url = _route;

            foreach (var val in queryParams)
            {
                if (val != null)
                {
                    string valueStr = FormatValue(val);

                    ThrowIfDotSegment(valueStr);

                    url += $"/{Uri.EscapeDataString(valueStr)}";
                }
            }

            return result.SetMethodSuccess(url);
        }
        catch (Exception ex)
        {
            return result.SetMethodFailure(ex);
        }
    }
    #endregion

    /// <summary>
    /// Throws when a path segment is exactly "." or "..". EscapeDataString leaves dots alone, so these would
    /// move the request to the parent route ("users/5/notes/.." becomes "users/5/"). Escaping them as %2E is NOT
    /// a fix because servers and Uri can decode it back, so they are rejected instead. "file.txt" or "1.5" are fine.
    /// </summary>
    private static void ThrowIfDotSegment(string segment)
    {
        if (segment == "." || segment == "..")
        {
            throw new ArgumentException($"Path segment '{segment}' is not allowed, it would change the route instead of naming a resource.");
        }
    }

    /// <summary>
    /// Formats a URL value the same way on every machine: dates as ISO 8601 (round-trip <c>"o"</c>),
    /// everything else with <see cref="CultureInfo.InvariantCulture"/> (so <c>1.5</c> never becomes <c>1,5</c>).
    /// </summary>
    private static string FormatValue(object value)
    {
        if (value is DateTime dt)
        {
            return dt.ToString("o", CultureInfo.InvariantCulture);
        }
        else if (value is DateTimeOffset dto)
        {
            return dto.ToString("o", CultureInfo.InvariantCulture);
        }

        string? valueStr = Convert.ToString(value, CultureInfo.InvariantCulture);
        if (valueStr == null)
        {
            return string.Empty;
        }

        return valueStr;
    }
}

/// <summary>
/// Defines the supported styles for constructing endpoint URLs.
/// </summary>
public enum EndpointUrlStyle
{
    /// <summary> Standard query string format</summary>
    Query,
    /// <summary> Key-Value path segment format</summary>
    Slash,
    /// <summary> Value-only path segment format</summary>
    Positional
}