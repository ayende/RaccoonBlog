using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Newtonsoft.Json;
using RaccoonBlog.Web.Infrastructure.Common;
using RaccoonBlog.Web.Infrastructure.OAuth;
using RaccoonBlog.Web.Models;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;

namespace RaccoonBlog.Web.Controllers;

/// <summary>
/// The OAuth 2.1 authorization server for the MCP endpoint: open client registration, authorization code with PKCE,
/// and rotating refresh tokens. The user signs in with Google and approves each client.
/// </summary>
public class OAuthController : Controller
{
    private const string Scope = "blog";

    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan RefreshTokenLifetime = TimeSpan.FromDays(90);
    private static readonly TimeSpan UnusedClientLifetime = TimeSpan.FromDays(1);

    private readonly IDocumentSession _session;

    public OAuthController(IDocumentSession session)
    {
        _session = session;
    }

    [HttpGet(".well-known/oauth-protected-resource/{**path}")]
    public IActionResult ProtectedResourceMetadata() => Json(new
    {
        resource = OAuthUrls.McpEndpoint,
        authorization_servers = new[] { OAuthUrls.Issuer },
        scopes_supported = new[] { Scope },
        bearer_methods_supported = new[] { "header" }
    });

    [HttpGet(".well-known/oauth-authorization-server/{**path}")]
    public IActionResult AuthorizationServerMetadata() => Json(new
    {
        issuer = OAuthUrls.Issuer,
        authorization_endpoint = OAuthUrls.Issuer + "/oauth/authorize",
        token_endpoint = OAuthUrls.Issuer + "/oauth/token",
        registration_endpoint = OAuthUrls.Issuer + "/oauth/register",
        scopes_supported = new[] { Scope },
        response_types_supported = new[] { "code" },
        grant_types_supported = new[] { "authorization_code", "refresh_token" },
        code_challenge_methods_supported = new[] { "S256" },
        token_endpoint_auth_methods_supported = new[] { "none" }
    });

    [HttpPost("oauth/register")]
    public IActionResult Register([FromBody] ClientRegistration input)
    {
        var redirectUris = input?.RedirectUris ?? [];
        if (redirectUris.Count is 0 or > 10 || !redirectUris.All(IsAllowedRedirectUri))
            return Error("invalid_redirect_uri", "Use https, or http on a loopback address");

        var client = new OAuthClient
        {
            Id = "OAuthClients/" + Guid.NewGuid().ToString("N"),
            Name = string.IsNullOrWhiteSpace(input.ClientName) ? "Unnamed client" : input.ClientName.Trim()[..Math.Min(input.ClientName.Trim().Length, 100)],
            RedirectUris = redirectUris,
            RegisteredAt = DateTimeOffset.UtcNow
        };
        _session.Store(client);
        // registration is open to everyone, so a client that no user approves does not stay
        _session.Advanced.GetMetadataFor(client)["@expires"] = DateTime.UtcNow.Add(UnusedClientLifetime).ToString("o");
        _session.SaveChanges();

        return StatusCode(201, new
        {
            client_id = client.Id,
            client_name = client.Name,
            redirect_uris = client.RedirectUris,
            grant_types = new[] { "authorization_code", "refresh_token" },
            response_types = new[] { "code" },
            token_endpoint_auth_method = "none"
        });
    }

    [HttpGet("oauth/authorize")]
    public IActionResult Authorize(AuthorizationRequest input)
    {
        if (Validate(input, out var client) is { } invalid)
            return invalid;

        if (GetGoogleUser() == null)
            return RedirectToAction("Google", "Login", new { area = "Admin", returnUrl = Request.PathBase + Request.Path + Request.QueryString });

        return Consent(input, client);
    }

    [HttpPost("oauth/authorize")]
    [ValidateAntiForgeryToken]
    public IActionResult Authorize(AuthorizationRequest input, bool approve)
    {
        if (Validate(input, out var client) is { } invalid)
            return invalid;

        var user = GetGoogleUser();
        if (user == null)
            return Error("access_denied", "Sign in with Google first");

        if (!approve)
            return RedirectToClient(input, "error", "access_denied");

        var code = OAuthTicket.Create(_session, OAuthTicketKind.Code, client.Id, user.Id, CodeLifetime);
        code.RedirectUri = input.RedirectUri;
        code.CodeChallenge = input.CodeChallenge;
        _session.Advanced.GetMetadataFor(client).Remove("@expires");
        _session.SaveChanges();

        return RedirectToClient(input, "code", code.Value);
    }

    [HttpPost("oauth/token")]
    public IActionResult Token([FromForm] TokenRequest input)
    {
        Response.Headers.CacheControl = "no-store";

        OAuthTicket ticket;
        switch (input.GrantType)
        {
            case "authorization_code":
                ticket = OAuthTicket.Load(_session, OAuthTicketKind.Code, input.Code);
                if (ticket != null && (ticket.RedirectUri != input.RedirectUri || !IsValidVerifier(input.CodeVerifier, ticket.CodeChallenge)))
                    ticket = null;
                break;
            case "refresh_token":
                ticket = OAuthTicket.Load(_session, OAuthTicketKind.RefreshToken, input.RefreshToken);
                break;
            default:
                return Error("unsupported_grant_type", "Use authorization_code or refresh_token");
        }

        if (ticket == null || ticket.ClientId != input.ClientId)
            return Error("invalid_grant", "The code or token is not valid");

        var user = _session.Load<User>(ticket.UserId);
        if (user == null || !user.Enabled)
            return Error("invalid_grant", "The user is not enabled");

        // codes and refresh tokens work once. With two concurrent requests, one fails on the delete
        _session.Advanced.UseOptimisticConcurrency = true;
        _session.Delete(ticket);
        var access = OAuthTicket.Create(_session, OAuthTicketKind.AccessToken, ticket.ClientId, ticket.UserId, AccessTokenLifetime);
        var refresh = OAuthTicket.Create(_session, OAuthTicketKind.RefreshToken, ticket.ClientId, ticket.UserId, RefreshTokenLifetime);
        try
        {
            _session.SaveChanges();
        }
        catch (ConcurrencyException)
        {
            _session.Advanced.Clear();
            return Error("invalid_grant", "The code or token is not valid");
        }

        return Json(new
        {
            access_token = access.Value,
            token_type = "Bearer",
            expires_in = (int)AccessTokenLifetime.TotalSeconds,
            refresh_token = refresh.Value,
            scope = Scope
        });
    }

    private IActionResult Validate(AuthorizationRequest input, out OAuthClient client)
    {
        client = input.ClientId?.StartsWith("OAuthClients/") == true ? _session.Load<OAuthClient>(input.ClientId) : null;

        // without a trusted redirect URI the error must stay here
        if (client == null)
            return Error("invalid_client", "Unknown client. Remove the connector and add it again");
        if (!client.RedirectUris.Any(registered => IsSameRedirectUri(registered, input.RedirectUri)))
            return Error("invalid_request", "The redirect_uri is not registered for this client");

        if (input.ResponseType != "code")
            return RedirectToClient(input, "error", "unsupported_response_type");
        if (string.IsNullOrEmpty(input.CodeChallenge) || input.CodeChallengeMethod != "S256")
            return RedirectToClient(input, "error", "invalid_request");
        if (!string.IsNullOrEmpty(input.Resource) && input.Resource.TrimEnd('/') != OAuthUrls.McpEndpoint)
            return RedirectToClient(input, "error", "invalid_target");
        return null;
    }

    private User GetGoogleUser()
    {
        var user = GoogleLogin.IsGoogleLogin(User) ? _session.GetCurrentUser(User) : null;
        return user is { Enabled: true } ? user : null;
    }

    private IActionResult Consent(AuthorizationRequest input, OAuthClient client)
    {
        Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
        ViewBag.ClientName = client.Name;
        ViewBag.RedirectHost = new Uri(input.RedirectUri).Authority;
        return View("Authorize", input);
    }

    private IActionResult RedirectToClient(AuthorizationRequest input, string key, string value)
    {
        var parameters = new Dictionary<string, string> { [key] = value, ["iss"] = OAuthUrls.Issuer };
        if (!string.IsNullOrEmpty(input.State))
            parameters["state"] = input.State;
        return Redirect(QueryHelpers.AddQueryString(input.RedirectUri, parameters));
    }

    private IActionResult Error(string error, string description) =>
        BadRequest(new { error, error_description = description });

    private static bool IsAllowedRedirectUri(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Fragment.Length == 0 && uri.UserInfo.Length == 0 &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);

    // native clients listen on a random port, so the port is ignored on loopback (RFC 8252, 7.3)
    private static bool IsSameRedirectUri(string registered, string requested)
    {
        if (registered == requested)
            return true;
        if (!IsAllowedRedirectUri(requested))
            return false;

        var left = new Uri(registered);
        var right = new Uri(requested);
        return left.Scheme == Uri.UriSchemeHttp && right.Scheme == Uri.UriSchemeHttp &&
               left.Host == right.Host && left.PathAndQuery == right.PathAndQuery;
    }

    private static bool IsValidVerifier(string verifier, string challenge)
    {
        if (string.IsNullOrEmpty(verifier))
            return false;
        var computed = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return computed == challenge;
    }

    public class ClientRegistration
    {
        [JsonProperty("client_name")] public string ClientName { get; set; }
        [JsonProperty("redirect_uris")] public List<string> RedirectUris { get; set; }
    }

    public class AuthorizationRequest
    {
        [FromQuery(Name = "client_id")] public string ClientId { get; set; }
        [FromQuery(Name = "redirect_uri")] public string RedirectUri { get; set; }
        [FromQuery(Name = "response_type")] public string ResponseType { get; set; }
        [FromQuery(Name = "code_challenge")] public string CodeChallenge { get; set; }
        [FromQuery(Name = "code_challenge_method")] public string CodeChallengeMethod { get; set; }
        [FromQuery(Name = "state")] public string State { get; set; }
        [FromQuery(Name = "resource")] public string Resource { get; set; }
    }

    public class TokenRequest
    {
        [FromForm(Name = "grant_type")] public string GrantType { get; set; }
        [FromForm(Name = "client_id")] public string ClientId { get; set; }
        [FromForm(Name = "code")] public string Code { get; set; }
        [FromForm(Name = "code_verifier")] public string CodeVerifier { get; set; }
        [FromForm(Name = "redirect_uri")] public string RedirectUri { get; set; }
        [FromForm(Name = "refresh_token")] public string RefreshToken { get; set; }
    }
}
