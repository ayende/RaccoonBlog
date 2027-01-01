using RaccoonBlog.Web.Helpers;

namespace RaccoonBlog.Web.Infrastructure.OAuth;

/// <summary>
/// Public URLs, from AppSettings:MainUrl. The request cannot be used for these: TLS ends at the proxy, so the
/// application sees http.
/// </summary>
public static class OAuthUrls
{
    public static string Issuer => ConfigurationHelper.MainBlogUrl.TrimEnd('/');
    public static string McpEndpoint => Issuer + "/mcp";
    public static string ProtectedResourceMetadata => Issuer + "/.well-known/oauth-protected-resource";
}
