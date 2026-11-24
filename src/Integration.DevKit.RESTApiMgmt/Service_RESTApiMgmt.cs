/*
 * Copyright (c) 2026 AndrewM5
 * Licensed under the MIT License.
 * See LICENSE file in the project root for full license information.
 */

using Integration.DevKit.RESTApiMgmt.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Integration.DevKit.RESTApiMgmt;

/// <summary>
/// Provides a static entry point to access the APIManagement module 
/// </summary>
/// <remarks>
/// This host acts as a static wrapper for services resolved from the Dependency Injection container. 
/// It must be registered and initialized during application startup (e.g., in Program.cs or Startup.cs)
/// </remarks>
public static class Service_RESTApiMgmt
{
    private const string NoInit = "Service_RESTApiMgmt has not been initialized.";

    private static ApiManager? _apiManager;

    /// <summary>
    /// Adds the API management infrastructure to the service collection
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection"/> to add services to.</param>
    /// <param name="configuration">The application configuration used to bind <see cref="ApiManagerSettings"/>.</param>
    /// <returns>The original <see cref="IServiceCollection"/> for chaining calls.</returns>
    public static IServiceCollection AddRESTApiMgmt(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ApiManagerSettings>(configuration.GetSection("Integration.DevKit:ApiClientManagement"));

        services.TryAddSingleton<ApiManager>();

        services.AddHttpClient();

        // Every ApiClient uses the "ApiClient" factory entry (see ApiManager.GetClient).
        // Automatic redirects are OFF: the platform follows them to any host and forwards custom headers like
        // X-Api-Key (and bodies on 307/308). SameOriginRedirectHandler follows same-origin ones if the setting allows it.
        // Cookies are OFF: every client shares this one pooled handler, so its cookie jar was shared too, and a session
        // cookie one client's credentials got was sent with every other client's requests to that host.
        services.AddHttpClient("ApiClient")
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            .AddHttpMessageHandler(sp => new SameOriginRedirectHandler(() => sp.GetRequiredService<ApiManager>().RuntimeSettings.AllowSameOriginRedirects));

        return services;
    }

    /// <summary>
    /// Initializes the static <see cref="ApiManager"/>.
    /// </summary>
    /// <param name="sp">The <see cref="IServiceProvider"/> containing the registered API management services.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="sp"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown if <see cref="ApiManager"/> has not been registered in the service collection.
    /// </exception>
    public static void Initialize(IServiceProvider sp)
    {
        if (sp == null)
        {
            throw new ArgumentNullException(nameof(sp));
        }

        _apiManager = sp.GetService<ApiManager>();
        if (_apiManager == null)
        {
            throw new InvalidOperationException($"{nameof(ApiManager)} is not registered, make sure to call {nameof(AddRESTApiMgmt)}() when configuring services.");
        }
    }

    /// <summary>
    /// Gets the globally accessible instance of the <see cref="ApiManager"/>.
    /// </summary>
    /// <value> The initialized <see cref="ApiManager"/> instance. </value>
    /// <exception cref="InvalidOperationException">
    /// Thrown if <see cref="Initialize"/> was not called prior to accessing this property.
    /// </exception>
    public static ApiManager ApiManager
    {
        get
        {
            if (_apiManager == null)
            {
                throw new InvalidOperationException(NoInit);
            }

            return _apiManager;
        }
    }
}
