using System;
using System.Collections.Generic;

namespace RaccoonBlog.Web.Infrastructure.OAuth;

/// <summary>An MCP client that registered itself (RFC 7591). All clients are public, PKCE is what protects the code.</summary>
public class OAuthClient
{
    public string Id { get; set; }
    public string Name { get; set; }
    public List<string> RedirectUris { get; set; }
    public DateTimeOffset RegisteredAt { get; set; }
}
