using System;
using Microsoft.AspNetCore.Http;
using RaccoonBlog.Web.Helpers;

namespace RaccoonBlog.Web.Infrastructure.OAuth;

/// <summary>
/// Public URLs, from AppSettings:MainUrl. The request cannot give the scheme: TLS ends at the proxy, so the
/// application sees http. Sign-in happens only on the main host, but the MCP endpoint also works on its www twin,
/// and there its URL must be the one that the client used.
/// </summary>
public static class OAuthUrls
{
    public static string Issuer => ConfigurationHelper.MainBlogUrl.TrimEnd('/');

    public static string McpEndpoint(HttpRequest request) => BaseUrl(request) + "/mcp";

    public static string ProtectedResourceMetadata(HttpRequest request) => BaseUrl(request) + "/.well-known/oauth-protected-resource";

    public static bool IsMcpEndpoint(string url)
    {
        url = url.TrimEnd('/');
        return url == Issuer + "/mcp" || url == WwwTwin + "/mcp";
    }

    // any other host name is not ours, so it must not get into the metadata
    private static string BaseUrl(HttpRequest request) =>
        string.Equals(request.Host.Host, new Uri(WwwTwin).Host, StringComparison.OrdinalIgnoreCase) ? WwwTwin : Issuer;

    private static string WwwTwin
    {
        get
        {
            var main = new UriBuilder(Issuer);
            main.Host = main.Host.StartsWith("www.") ? main.Host[4..] : "www." + main.Host;
            return main.Uri.ToString().TrimEnd('/');
        }
    }
}
