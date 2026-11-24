using System.Net;
using Integration.DevKit.RESTApiMgmt.Tests.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Integration.DevKit.RESTApiMgmt.Tests;

public class SameOriginRedirectHandlerTests
{
    private static HttpResponseMessage RedirectTo(HttpStatusCode statusCode, string location)
    {
        var response = new HttpResponseMessage(statusCode);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);

        return response;
    }

    private static (HttpClient client, FakeHttpMessageHandler inner) CreateClient(bool isEnabled)
    {
        var inner = new FakeHttpMessageHandler();
        var redirectHandler = new SameOriginRedirectHandler(() => isEnabled) { InnerHandler = inner };
        var client = new HttpClient(redirectHandler) { BaseAddress = new Uri("https://api.example.test/") };
        client.DefaultRequestHeaders.Add("X-Api-Key", "DUMMY-KEY");

        return (client, inner);
    }

    [Theory]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    public async Task CrossOriginRedirect_IsNeverFollowed_EvenWhenEnabled(HttpStatusCode statusCode)
    {
        // The platform redirect used to forward X-Api-Key (and the body on 307) to the other host
        var (client, inner) = CreateClient(isEnabled: true);
        inner.Responder = _ => RedirectTo(statusCode, "https://evil.test/landed");

        using var content = new StringContent("client_secret=DUMMY");
        var response = await client.PostAsync("token", content);

        Assert.Equal(statusCode, response.StatusCode);
        var request = Assert.Single(inner.Requests);
        Assert.Equal("api.example.test", request.RequestUri!.Host);
    }

    [Fact]
    public async Task SameOriginRedirect_IsFollowed_OnlyWhenEnabled()
    {
        var (enabledClient, enabledInner) = CreateClient(isEnabled: true);
        enabledInner.Responder = r =>
        {
            if (r.RequestUri!.AbsolutePath == "/old")
            {
                return RedirectTo(HttpStatusCode.Found, "/new");
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        var (disabledClient, disabledInner) = CreateClient(isEnabled: false);
        disabledInner.Responder = enabledInner.Responder;

        var enabledResponse = await enabledClient.GetAsync("old");
        var disabledResponse = await disabledClient.GetAsync("old");

        Assert.Equal(HttpStatusCode.OK, enabledResponse.StatusCode);
        Assert.Equal(2, enabledInner.Requests.Count);
        Assert.Equal(HttpStatusCode.Found, disabledResponse.StatusCode);
        Assert.Single(disabledInner.Requests);
    }

    [Fact]
    public async Task SameOriginRedirect_303_SwitchesToGetWithoutBody()
    {
        var (client, inner) = CreateClient(isEnabled: true);
        inner.Responder = r =>
        {
            if (r.Method == HttpMethod.Post)
            {
                return RedirectTo(HttpStatusCode.SeeOther, "/result");
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        using var content = new StringContent("x");
        var response = await client.PostAsync("submit", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var last = inner.Requests.Last();
        Assert.Equal(HttpMethod.Get, last.Method);
        Assert.Null(last.Content);
    }

    [Fact]
    public void AddRESTApiMgmt_ApiClientFactoryEntry_HasAutomaticRedirectsAndCookiesTurnedOff()
    {
        var services = new ServiceCollection();
        services.AddRESTApiMgmt(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();

        var handlerFactory = provider.GetRequiredService<IHttpMessageHandlerFactory>();
        HttpMessageHandler? handler = handlerFactory.CreateHandler("ApiClient");

        bool foundRedirectHandler = false;
        HttpClientHandler? primaryHandler = null;

        while (handler is DelegatingHandler delegatingHandler)
        {
            if (delegatingHandler is SameOriginRedirectHandler)
            {
                foundRedirectHandler = true;
            }

            handler = delegatingHandler.InnerHandler;
        }

        primaryHandler = handler as HttpClientHandler;

        Assert.True(foundRedirectHandler);
        Assert.NotNull(primaryHandler);
        Assert.False(primaryHandler!.AllowAutoRedirect);
        Assert.False(primaryHandler.UseCookies); // shared handler, a shared cookie jar would mix sessions across clients
    }
}
