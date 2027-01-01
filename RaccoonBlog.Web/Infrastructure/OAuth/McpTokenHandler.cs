using System;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RaccoonBlog.Web.Models;
using Raven.Client.Documents.Session;

namespace RaccoonBlog.Web.Infrastructure.OAuth;

/// <summary>Authenticates /mcp requests by the access token. No other endpoint accepts these tokens.</summary>
public class McpTokenHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "McpToken";

    private readonly IDocumentSession _session;

    public McpTokenHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IDocumentSession session) : base(options, logger, encoder)
    {
        _session = session;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        const string prefix = "Bearer ";
        string header = Request.Headers.Authorization;
        if (header == null || !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(AuthenticateResult.NoResult());

        var ticket = OAuthTicket.Load(_session, OAuthTicketKind.AccessToken, header[prefix.Length..].Trim());
        if (ticket == null)
            return Task.FromResult(AuthenticateResult.Fail("Unknown or expired token"));

        var user = _session.Load<User>(ticket.UserId);
        if (user == null || !user.Enabled)
            return Task.FromResult(AuthenticateResult.Fail("The user is not enabled"));

        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, user.Id),
            new Claim(ClaimTypes.Email, user.Email),
            new Claim(ClaimTypes.Name, user.Email)
        ], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{OAuthUrls.ProtectedResourceMetadata(Request)}\"";
        // a 401 without a body is replaced by the HTML error page (UseStatusCodePagesWithReExecute)
        return Response.WriteAsJsonAsync(new { error = "invalid_token" });
    }
}
