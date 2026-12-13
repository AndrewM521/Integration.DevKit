# Integration.DevKit.RESTApiMgmt

Named, configuration-driven REST clients over `HttpClient` that return typed results instead of throwing, with built-in metrics and a pluggable authentication hook.

## What it is

`Integration.DevKit.RESTApiMgmt` provides a named-client abstraction over `HttpClient`: you configure one or more clients by name (base URL, headers, timeout, concurrency limit), resolve them through a manager, and call `GetAsync`/`PostAsync`/`PutAsync`/`DeleteAsync`, all of which return the SDK's shared `ApiOperationResult<string>` result type instead of throwing on HTTP failures.

## Why it exists

Integration apps usually talk to several downstream APIs, and each one ends up with the same hand-written plumbing: a base URL and default headers, a timeout, a cap on concurrent requests, a way to attach a token, request counters for health checks, and `try`/`catch` around every call to turn network errors and non-2xx responses into something the caller can branch on. This module does that once:

- Clients are defined in configuration and looked up by name, so adding or repointing an API is a config change.
- Every failure — network, timeout, non-2xx — comes back as a failed `ApiOperationResult<string>` carrying the status code and response body, never as a thrown exception.
- All clients share one `IHttpClientFactory` connection pool, avoiding socket exhaustion from creating `HttpClient`s by hand.
- Authentication is a single extension point (`IAuthStrategy`) with a safe side-channel (`IAuthClient`) for fetching tokens without recursion or deadlocks.

## Requirements & installation

- `Microsoft.Extensions.Http` (for `IHttpClientFactory`)
- [Integration.DevKit.Core](../Core/README.md) (for `ApiOperationResult<T>` and the other result types)

NuGet: [Integration.DevKit.RESTApiMgmt](https://www.nuget.org/packages/Integration.DevKit.RESTApiMgmt)

```bash
dotnet add package Integration.DevKit.RESTApiMgmt
```

## Getting started

```csharp
using Integration.DevKit.RESTApiMgmt;

var builder = Host.CreateDefaultBuilder(args)
    .ConfigureServices((context, services) =>
    {
        services.AddRESTApiMgmt(configuration);
    });

var app = builder.Build();
Service_RESTApiMgmt.Initialize(app.Services);

var client = Service_RESTApiMgmt.ApiManager.GetClient("my-client");
var result = await client.GetAsync("items");

if (result.MethodSuccess)
{
    Console.WriteLine(result.Result);          // response body, deserialized as a string
}
else
{
    Console.WriteLine($"{result.StatusCode}: {result.Exception.Message}");
}
```

## Configuration

`AddRESTApiMgmt` binds the config section `Integration.DevKit:ApiClientManagement` to `ApiManagerSettings`:

```json
{
  "Integration.DevKit": {
    "ApiClientManagement": {
      "Default_HttpTimeout_Seconds": 30,
      "EnableLogging": true,
      "Clients": {
        "my-client": {
          "BaseUrl": "https://api.example.com/",
          "MaxConcurrentRequests": 10,
          "HttpTimeout_Seconds": 15,
          "DefaultHeaders": {
            "Accept": "application/json"
          }
        }
      }
    }
  }
}
```

| Property | Default | Purpose |
| --- | --- | --- |
| `Default_HttpTimeout_Seconds` | `30` | Request timeout used by any client that doesn't set its own `HttpTimeout_Seconds`. Same rules as `HttpTimeout_Seconds`: `0` or a negative value means no timeout. |
| `Default_MaxResponseContentBytes` | `52428800` (50 MB) | Largest response body read by any client that doesn't set its own `MaxResponseContentBytes`. A bigger response fails instead of being read into memory. `0` or negative means no limit (~2 GB). |
| `EnableLogging` | `true` | Turns this module's logging on or off, including every `ApiClient` it hands out. Change it at runtime with `apiManager.RuntimeSettings.EnableLogging = false;`; see [Conditional logging](../Core/ConditionalLogging.md) for how this works. |
| `AllowSameOriginRedirects` | `false` | Follow 301/302/303/307/308 redirects that stay on the same scheme, host and port. Redirects to another origin are **never** followed (they'd carry `X-Api-Key`-style headers and, on 307/308, the body to that host); the 3xx comes back as a failed result. Can be changed at runtime. |
| `Clients` | `{}` | Named client settings, keyed by client name. Each entry uses the `ApiClientSettings` properties below. Names are matched case-insensitively. `GetClient` throws `KeyNotFoundException` for a name that isn't listed. |

### `ApiClientSettings` (per named client)

| Property | Default | Purpose |
| --- | --- | --- |
| `BaseUrl` | `"https://example.com"` | Base address for this client. Relative URLs passed to `GetAsync`/etc. are resolved against this, and must stay on its host and under its path: one that would leave it (`"/https://other/x"`, `"../../admin"`, backslashes) fails with `400 BadRequest` without sending. Pass an explicit absolute `https://` URL to call somewhere else. |
| `MaxConcurrentRequests` | `int.MaxValue` | Maximum requests this client sends at once; extra calls wait. Zero or negative values are coerced to `int.MaxValue` (no limit). |
| `HttpTimeout_Seconds` | `null` | `null` falls back to the manager's `Default_HttpTimeout_Seconds`. **`0` means no timeout** (mapped to `Timeout.InfiniteTimeSpan`), not "time out immediately" — negative values are coerced to `0`. |
| `MaxResponseContentBytes` | `null` | `null` falls back to the manager's `Default_MaxResponseContentBytes`. `0` or negative means no limit. |
| `DefaultHeaders` | `{}` | Headers applied to every request from this client. A header `HttpClient` won't take as a default (e.g. `Content-Type`, which belongs on the request content) is skipped and logged as a warning. |

All named clients share a single `IHttpClientFactory`-managed connection pool internally (they're all created via the fixed factory name `"ApiClient"`); per-client `BaseUrl`, headers, timeout and response limit are applied on top of that shared handler when each `ApiClient` is constructed. Because the handler is shared, cookies are turned off: a shared cookie jar would send one client's session cookie with every other client's requests. An API that needs cookie sessions should use its own `HttpClient`.

## How to

### Make requests

`ApiClient`, `ApiManager`, and `ApiClientMetrics` are plain classes directly under `Integration.DevKit.RESTApiMgmt`. The module's only real extension point is `IAuthStrategy`, in `Integration.DevKit.RESTApiMgmt.Interfaces`; `ApiClientSettings`/`ApiManagerSettings` live in `Integration.DevKit.RESTApiMgmt.Settings`. See [Extending DevKit modules](../extending-modules.md) for the general pattern.

```csharp
public class ApiClient : IAsyncDisposable
{
    ApiClientSettings RuntimeSettings { get; }
    ApiClientMetrics ClientMetrics { get; }
    string ClientName { get; }

    NullOperationResult Initialize();

    Task<ApiOperationResult<string>> GetAsync(string endpointUrl, HttpContent? httpContent = null, Dictionary<string, string>? requestHeaders = null);
    Task<ApiOperationResult<string>> PostAsync(string endpointUrl, HttpContent? httpContent = null, Dictionary<string, string>? requestHeaders = null);
    Task<ApiOperationResult<string>> PutAsync(string endpointUrl, HttpContent httpContent, Dictionary<string, string>? requestHeaders = null);
    Task<ApiOperationResult<string>> DeleteAsync(string endpointUrl, HttpContent? httpContent = null, Dictionary<string, string>? requestHeaders = null);

    // Get / Post / Put / Delete: synchronous equivalents of the four methods above

    OperationResult<HttpContent> CreateHttpContent(RESTApiMediaTypes mediaType, string data, Encoding? encoding = null);
    NullOperationResult AddDefaultHeader(string key, string value);

    void SetAuthStrategy(IAuthStrategy? authStrategy);
}
```

```csharp
var payload = client.CreateHttpContent(RESTApiMediaTypes.Json, "{\"id\":42}");
var result = await client.PostAsync("orders", payload.Result);
```

`RESTApiMediaTypes` is `Json | Xml | PlainText | WWW_UrlEncoded`, mapping to the corresponding standard MIME type.

`GetAsync` and `DeleteAsync` both accept an optional `HttpContent` body — this sets an actual `HttpContent` on the underlying `HttpRequestMessage` for a GET/DELETE request. That's non-standard HTTP usage (most servers ignore a GET body, and some client stacks strip it), so only rely on it against an API you know supports it.

### Build endpoint URLs with `ApiEndpoint`

A small helper for building endpoint URLs against a persistent base route, in one of three styles:

```csharp
var endpoint = new ApiEndpoint("users/search");

var queryUrl = endpoint.BuildQueryUrl(new() { ["name"] = "John Doe", ["age"] = 30 });
// "users/search?name=John%20Doe&age=30"

var slashUrl = new ApiEndpoint("products/filter").BuildSlashUrl(new() { ["category"] = "Laptops" });
// "products/filter/category/Laptops"

var positionalUrl = new ApiEndpoint("orders/details").BuildPositionalUrl(new() { 12345, "full" });
// "orders/details/12345/full"
```

`ApiEndpoint` only builds the string — pass the result straight into `ApiClient.GetAsync`/etc. as `endpointUrl`. See [`ApiEndpoint`](#apiendpoint) in the API reference for the full signature.

### Re-initialize after changing `RuntimeSettings`

`ApiClient` caches several things derived from `RuntimeSettings` at construction time: the underlying `HttpClient`'s base address, timeout, and default headers, plus a `SemaphoreSlim` sized from `MaxConcurrentRequests`. Mutating `RuntimeSettings` in place has no effect until you call `Initialize()`, which re-derives all of it. You can call it at any point in the app's lifetime:

```csharp
var client = Service_RESTApiMgmt.ApiManager.GetClient("my-client");
client.RuntimeSettings.BaseUrl = "https://api2.example.com/";
client.RuntimeSettings.MaxConcurrentRequests = 20;
client.RuntimeSettings.DefaultHeaders.Remove("X-Old-Header");
var init = client.Initialize();
```

What `Initialize()` does with each setting:

- **`MaxConcurrentRequests`:** a new rate limiter is created. Requests already in flight finish against the old one; new requests use the new limit.
- **`DefaultHeaders`:** headers are added or updated to match, and headers that came from `DefaultHeaders` but were removed since are no longer sent. Headers you added yourself with `AddDefaultHeader` are left alone.
- **`BaseUrl` / `HttpTimeout_Seconds`:** if the client hasn't sent a request yet, its `HttpClient` is updated in place. After that, `HttpClient` refuses these changes, so `Initialize()` switches the client to a new `HttpClient` from `IHttpClientFactory` (which shares the same connection pool) and carries over every default header. Requests already in flight finish on the old `HttpClient`.

### Authenticate with `IAuthStrategy`

For downstream APIs that require an OAuth2 bearer token, a static API key, or any other credential scheme, attach an `IAuthStrategy`:

```csharp
public interface IAuthStrategy
{
    Task<NullOperationResult> ApplyAsync(HttpRequestMessage request, IAuthClient authClient);
}
```

`SetAuthStrategy` is the only credential/auth mechanism `ApiClient` has — there's no separate Basic-auth or secret-store attachment on the client itself; everything goes through an `IAuthStrategy`. When set, the strategy runs on every outgoing request (`GetAsync`/`PostAsync`/`PutAsync`/`DeleteAsync`, sync or async) just before it's sent, and any failure it returns short-circuits the call as a failed `ApiOperationResult<string>` (HTTP 401) rather than hitting the network.

This module ships **no built-in `IAuthStrategy` implementation** — `IAuthStrategy` is a pure extension point, and you're expected to write your own (an OAuth2 client-credentials flow, a static API key, a signed-request scheme, mTLS header injection). If your downstream API needs OAuth2, compose your own strategy with the [Credential Management](../CredentialMgmt/README.md) module's `ISecretReader`/`ISecretStore` to source the client secret.

### Implement your own `IAuthStrategy`

See [Extending DevKit modules](../extending-modules.md) for how a custom `IAuthStrategy` fits into the module's `Interfaces/`/`Settings/` layout in general. A minimal example:

```csharp
using Integration.DevKit.Core;
using Integration.DevKit.RESTApiMgmt.Interfaces;

public class ApiKeyAuthStrategy : IAuthStrategy
{
    private readonly string _headerName;
    private readonly string _apiKey;

    public ApiKeyAuthStrategy(string headerName, string apiKey)
    {
        _headerName = headerName;
        _apiKey = apiKey;
    }

    public Task<NullOperationResult> ApplyAsync(HttpRequestMessage request, IAuthClient authClient)
    {
        request.Headers.Add(_headerName, _apiKey);
        return Task.FromResult(new NullOperationResult().SetMethodSuccess());
    }
}
```

```csharp
client.SetAuthStrategy(new ApiKeyAuthStrategy("X-Api-Key", apiKey));
```

There's no requirement about where a custom strategy like this lives — `Implementations/` is this library's own internal convention for the classes it ships, not something imposed on consumers. Put `ApiKeyAuthStrategy` wherever the rest of your application's code lives.

### Fetch a token with `IAuthClient`

A strategy that has to fetch a credential (an OAuth2 token, for example) usually calls an authentication endpoint that lives on the same API service as everything else. If it made that call through the same `ApiClient`, the call would run the strategy again — infinite recursion — and, with a low `MaxConcurrentRequests`, could also wait forever for a concurrency slot the outer request is still holding.

To avoid both, `ApiClient` passes the strategy an `IAuthClient` on every `ApplyAsync` call. You don't create it or wire it into your strategy's constructor; use the one you're given:

```csharp
public interface IAuthClient
{
    Task<ApiOperationResult<string>> GetAsync(string endpointUrl, HttpContent? httpContent = null, Dictionary<string, string>? requestHeaders = null);
    Task<ApiOperationResult<string>> PostAsync(string endpointUrl, HttpContent? httpContent = null, Dictionary<string, string>? requestHeaders = null);
    Task<ApiOperationResult<string>> PutAsync(string endpointUrl, HttpContent httpContent, Dictionary<string, string>? requestHeaders = null);
    Task<ApiOperationResult<string>> DeleteAsync(string endpointUrl, HttpContent? httpContent = null, Dictionary<string, string>? requestHeaders = null);
    OperationResult<HttpContent> CreateHttpContent(RESTApiMediaTypes mediaType, string data, Encoding? encoding = null);
}
```

Requests made through it never apply an `IAuthStrategy`, don't take a concurrency slot from the owning client, and aren't counted in its `ClientMetrics`.

```csharp
public class ClientCredentialsStrategy : IAuthStrategy
{
    private readonly string _clientId;
    private readonly string _clientSecret;
    private string? _token;
    private DateTime _expiresUtc;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    public ClientCredentialsStrategy(string clientId, string clientSecret)
    {
        _clientId = clientId;
        _clientSecret = clientSecret;
    }

    public async Task<NullOperationResult> ApplyAsync(HttpRequestMessage request, IAuthClient authClient)
    {
        // ApiClient calls ApplyAsync concurrently and does no caching, so cache and lock here.
        await _refreshLock.WaitAsync();
        try
        {
            if (_token == null || DateTime.UtcNow >= _expiresUtc)
            {
                var body = authClient.CreateHttpContent(
                    RESTApiMediaTypes.WWW_UrlEncoded,
                    $"grant_type=client_credentials&client_id={Uri.EscapeDataString(_clientId)}&client_secret={Uri.EscapeDataString(_clientSecret)}");

                var response = await authClient.PostAsync("/oauth/token", body.Result);
                if (!response.MethodSuccess)
                {
                    return new NullOperationResult().SetMethodFailure(
                        new InvalidOperationException("Token request failed", response.Exception));
                }

                // Parse response.Result for the token and its lifetime (JsonUtils or System.Text.Json).
                _token = /* access_token */ response.Result;
                _expiresUtc = DateTime.UtcNow.AddMinutes(5);
            }

            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            return new NullOperationResult().SetMethodSuccess();
        }
        finally
        {
            _refreshLock.Release();
        }
    }
}
```

**Same host or a different host.** `IAuthClient` resolves the endpoint the same way `ApiClient` does:

- A **relative** endpoint (`"/oauth/token"`) is resolved against the owning client's `BaseUrl`, and the client's `DefaultHeaders` are sent, exactly as for any other request to that API.
- An **absolute** URL on a different scheme, host, or port (`"https://login.example.com/oauth/token"`) goes to that host instead. It is sent through a separate `HttpClient` that has none of the owning client's default headers, so an API key or tenant header meant for your API isn't sent to a third-party identity provider. Add any headers that host needs with the `requestHeaders` argument.
- An absolute URL that points at the same host as `BaseUrl` is treated as same-host.

If you call `ApiRequest` directly with an `IAuthStrategy` and no `IAuthClient`, a client over the `HttpClient` you passed is supplied. It has no separate header-free client, so absolute URLs on another host share that `HttpClient`'s default headers.

### Read client metrics

```csharp
public class ApiClientMetrics
{
    long TotalRequests { get; }   // GetCount + PostCount + PutCount + DeleteCount + OtherCount
    long SuccessCount { get; }    // TotalRequests - FailureCount
    long FailureCount { get; }
    long GetCount { get; }
    long PostCount { get; }
    long PutCount { get; }
    long DeleteCount { get; }
    long OtherCount { get; }      // includes PATCH/HEAD/OPTIONS — there is no dedicated counter for those
}
```

Access via `client.ClientMetrics`; counters are `long` (to avoid overflow on long-lived clients) and are updated atomically on every call made through that client, so they're safe to read from other threads.

## API reference

### `Service_RESTApiMgmt` (static)

```csharp
public static IServiceCollection AddRESTApiMgmt(this IServiceCollection services, IConfiguration configuration);
public static void Initialize(IServiceProvider sp);
public static ApiManager ApiManager { get; }   // throws InvalidOperationException before Initialize
```

### `ApiManager`

```csharp
public class ApiManager : IAsyncDisposable
{
    ApiManagerSettings RuntimeSettings { get; set; }
    ApiClient GetClient(string clientName);
}
```

`GetClient` caches and reuses one `ApiClient` per name (case-insensitive) — calling it twice with the same name returns the same instance. It throws if the client's settings can't be applied (e.g. an invalid `BaseUrl`). Names are matched case-insensitively against the configured `Clients` (so `testclient` finds `TestClient`). A name that isn't configured throws `KeyNotFoundException` instead of falling back to defaults, so a typo can't send requests, and any credentials an auth strategy adds, to the default `https://example.com` base URL.

`ApiManager` is a plain concrete class with no interface — nothing in this SDK substitutes or mocks a different `ApiManager` implementation, so an interface would be pure ceremony. See [Extending DevKit modules](../extending-modules.md).

### `ApiClient`

See [Make requests](#make-requests) above.

### `ApiOperationResult<T>` (from [Integration.DevKit.Core](../Core/ResultTypes.md))

```csharp
public string RequestUrl { get; }
public HttpStatusCode StatusCode { get; }
public string? ResponseBody { get; }
public string? DisplaySummary { get; }
// plus MethodSuccess, Result, Exception inherited from NullableOperationResult<T>
```

Every REST call in this module returns `ApiOperationResult<string>` — there is no built-in JSON-deserializing overload. Deserialize `Result`/`ResponseBody` yourself (e.g. with `JsonUtils` from Core, or `System.Text.Json` directly).

### `IAuthStrategy`

```csharp
public interface IAuthStrategy
{
    Task<NullOperationResult> ApplyAsync(HttpRequestMessage request, IAuthClient authClient);
}
```

No implementation of `IAuthStrategy` ships with this module — see [Authenticate with `IAuthStrategy`](#authenticate-with-iauthstrategy) above. `IAuthClient` is the client handed to `ApplyAsync` for calling an authentication endpoint — see [Fetch a token with `IAuthClient`](#fetch-a-token-with-iauthclient).

### `ApiEndpoint`

```csharp
public class ApiEndpoint
{
    public ApiEndpoint(string route);

    public string BuildUrl();

    public Task<OperationResult<string>> BuildQueryUrlAsync(Dictionary<string, object> queryParams);
    public OperationResult<string> BuildQueryUrl(Dictionary<string, object> queryParams);

    public OperationResult<string> BuildSlashUrl(Dictionary<string, object> queryParams);
    public OperationResult<string> BuildPositionalUrl(List<object> queryParams);
}

public enum EndpointUrlStyle { Query, Slash, Positional }
```

All four builders encode with `Uri.EscapeDataString` (RFC 3986): a space becomes `%20`, never `+`, so it reads as a space on every server and in signed requests (e.g. AWS Signature V4, OAuth 1.0). `BuildQueryUrl`/`BuildQueryUrlAsync` add to a query the route already has (`search?type=all` becomes `search?type=all&q=x`). Values are formatted the same on every machine: numbers with the invariant culture (`1.5`, never `1,5`) and `DateTime`/`DateTimeOffset` as ISO 8601 round-trip (`2026-11-16T10:00:00.0000000Z`). All four return a failed `OperationResult<string>` (rather than throwing) if encoding fails.

### `ApiRequest`

The internal static class `ApiClient` delegates to for the actual HTTP send. You don't normally call it directly — `ApiClient.GetAsync`/`PostAsync`/`PutAsync`/`DeleteAsync` are thin wrappers around `ApiRequest.GetAsync`/etc. — but it's worth knowing about since the header-handling and error-wrapping behavior `ApiClient` exposes actually lives here:

- Header handling normalizes a few well-known header names case-insensitively: `Content-Type` is set on `request.Content.Headers` (throwing if there's no content to attach it to), `Authorization` recognizes `basic`/`bearer` prefixes (falling back to treating a bare token as `Bearer`, or splitting on the first space for any other scheme), and `User-Agent` is parsed via `HttpHeaders.UserAgent.ParseAdd`. Any other header is added as-is (replacing an existing header of the same name).
- If an `IAuthStrategy` is supplied and its `ApplyAsync` fails, the request is never sent — `ApiRequest` returns a failed `ApiOperationResult<string>` with `HttpStatusCode.Unauthorized` immediately. Each `*Async` method takes an optional `IAuthClient` to hand to the strategy; `ApiClient` supplies its own, and direct callers get a default over the `HttpClient` they passed.
- `SendRequestAsync` wraps the actual `HttpClient.SendAsync` call, translating a non-2xx response into a failed `ApiOperationResult<string>` (carrying the response body and status code) and a network/protocol-level `HttpRequestException` into `HttpStatusCode.ServiceUnavailable`.

## Error handling

HTTP failures, network errors, and non-2xx responses are all captured as a failed `ApiOperationResult<string>` rather than a thrown exception — check `MethodSuccess` first, then use `StatusCode`, `ResponseBody`, and `Exception` to decide how to react:

```csharp
var result = await client.PostAsync("orders", payload.Result);

if (!result.MethodSuccess)
{
    if (result.StatusCode == HttpStatusCode.ServiceUnavailable)
    {
        // likely a network/DNS/connection failure rather than an HTTP error response
    }

    logger.LogError(result.Exception, "Request to {Url} failed: {Summary}", result.RequestUrl, result.DisplaySummary);
    return;
}
```

## Best practices

- Use one named client per logical downstream API rather than one client per call — this keeps connection pooling, headers, and metrics scoped sensibly.
- Set an explicit `HttpTimeout_Seconds` per client rather than relying on the manager-wide default, especially for calls with different latency expectations.
- Treat GET/DELETE bodies as an advanced feature — confirm the target API actually reads them before depending on it.
- Inspect `ClientMetrics` in health checks or diagnostics endpoints rather than adding your own request counters.

## Changelog

See [CHANGELOG.md](CHANGELOG.md).
