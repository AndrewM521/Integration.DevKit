/*
 * Copyright (c) 2026 AndrewM5
 * Licensed under the MIT License.
 * See LICENSE file in the project root for full license information.
 */

using System.Net;

namespace Integration.DevKit.RESTApiMgmt;

/// <summary>
/// Follows redirects ONLY when they stay on the same scheme, host, and port, and only when
/// <see cref="Settings.ApiManagerSettings.AllowSameOriginRedirects"/> is on. Any other 3xx is handed back to the caller as-is.
/// </summary>
/// <remarks>
/// The primary handler has automatic redirects turned off, because the platform's redirect follows to ANY host and
/// carries custom headers (X-Api-Key etc) and, on 307/308, the request body along with it.
/// </remarks>
internal sealed class SameOriginRedirectHandler : DelegatingHandler
{
    private const int MaxRedirects = 10; // same limit HttpClientHandler uses by default

    private readonly Func<bool> _isEnabled;

    /// <param name="isEnabled">Read on every request so the setting can be flipped at runtime.</param>
    internal SameOriginRedirectHandler(Func<bool> isEnabled)
    {
        _isEnabled = isEnabled;
    }

    /// <summary>
    /// Sends the request, then follows same-origin redirects (up to 10) when the setting is on.
    /// </summary>
    /// <param name="request">The request to send. On a followed redirect its URI (and on 303, its method) is updated.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>The final response. A redirect that wasn't followed is returned as-is.</returns>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (_isEnabled() == false)
        {
            return response;
        }

        int redirectCount = 0;

        while (redirectCount < MaxRedirects)
        {
            if (IsRedirect(response.StatusCode) == false || response.Headers.Location == null)
            {
                break; // not a redirect, nothing to follow
            }

            Uri target = response.Headers.Location;

            if (target.IsAbsoluteUri == false)
            {
                target = new Uri(request.RequestUri!, target);
            }

            bool isSameOrigin = string.Equals(target.GetLeftPart(UriPartial.Authority), request.RequestUri!.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);

            if (isSameOrigin == false)
            {
                return response; // other host, caller gets the 3xx and decides
            }

            // 303 always, and 301/302 on a POST, switch to a GET with no body. Same rule the platform handler uses.
            bool switchToGet = false;

            if (response.StatusCode == HttpStatusCode.SeeOther && request.Method != HttpMethod.Head)
            {
                switchToGet = true;
            }
            else if ((response.StatusCode == HttpStatusCode.Moved || response.StatusCode == HttpStatusCode.Found) && request.Method == HttpMethod.Post)
            {
                switchToGet = true;
            }

            if (switchToGet == true)
            {
                request.Method = HttpMethod.Get;
                request.Content = null;
            }

            request.RequestUri = target;

            response.Dispose();

            // NOTE: 307/308 resend the same content. StringContent (what CreateHttpContent makes) can be sent again,
            // a one-shot StreamContent can't and the send will fail, which comes back as a failed result.
            response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

            redirectCount++;
        }

        return response;
    }

    private static bool IsRedirect(HttpStatusCode statusCode)
    {
        if (statusCode == HttpStatusCode.Moved
            || statusCode == HttpStatusCode.Found
            || statusCode == HttpStatusCode.SeeOther
            || statusCode == HttpStatusCode.TemporaryRedirect
            || statusCode == HttpStatusCode.PermanentRedirect)
        {
            return true;
        }

        return false;
    }
}
