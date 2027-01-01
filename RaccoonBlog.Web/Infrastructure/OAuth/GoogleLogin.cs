using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RaccoonBlog.Web.Infrastructure.Common;
using Raven.Client.Documents.Session;

namespace RaccoonBlog.Web.Infrastructure.OAuth;

/// <summary>Google sign-in for blog users. It never creates a user: the verified Google email must match an enabled one.</summary>
public static class GoogleLogin
{
    public const string CallbackPath = "/signin-google";

    private const string IdentityProviderClaim = "idp";
    private const string EmailVerifiedClaim = "email_verified";

    public static bool IsConfigured(IConfiguration configuration) =>
        !string.IsNullOrEmpty(configuration["Google:ClientId"]) && !string.IsNullOrEmpty(configuration["Google:ClientSecret"]);

    public static bool IsGoogleLogin(ClaimsPrincipal user) =>
        user.HasClaim(IdentityProviderClaim, GoogleDefaults.AuthenticationScheme);

    public static void Configure(GoogleOptions options, IConfiguration configuration)
    {
        options.ClientId = configuration["Google:ClientId"];
        options.ClientSecret = configuration["Google:ClientSecret"];
        options.CallbackPath = CallbackPath;
        options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.ClaimActions.MapJsonKey(EmailVerifiedClaim, EmailVerifiedClaim);
        options.Events.OnTicketReceived = OnTicketReceived;
        options.Events.OnRemoteFailure = context =>
        {
            RedirectToLogin(context.HttpContext);
            context.HandleResponse();
            return Task.CompletedTask;
        };
    }

    private static Task OnTicketReceived(TicketReceivedContext context)
    {
        var email = context.Principal.FindFirstValue(ClaimTypes.Email);
        var verified = bool.TryParse(context.Principal.FindFirstValue(EmailVerifiedClaim), out var value) && value;

        var session = context.HttpContext.RequestServices.GetRequiredService<IDocumentSession>();
        var user = verified && !string.IsNullOrEmpty(email) ? session.GetUserByEmail(email) : null;
        if (user == null || !user.Enabled)
        {
            RedirectToLogin(context.HttpContext);
            context.HandleResponse();
            return Task.CompletedTask;
        }

        context.Principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Email, user.Email),
            new Claim(ClaimTypes.Name, user.Email),
            new Claim(IdentityProviderClaim, GoogleDefaults.AuthenticationScheme)
        ], CookieAuthenticationDefaults.AuthenticationScheme));
        return Task.CompletedTask;
    }

    private static void RedirectToLogin(HttpContext context) =>
        context.Response.Redirect(context.Request.PathBase + "/admin/login?googleFailed=true");
}
