using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using RaccoonBlog.IntegrationTests.Infrastructure;
using RaccoonBlog.Web.Infrastructure.OAuth;
using RaccoonBlog.Web.Models;
using Xunit;

namespace RaccoonBlog.IntegrationTests.Mcp;

/// <summary>Runs as Production, because the error pages that could hide a 401 are only active there.</summary>
public class McpWebApplicationFactory : TestWebApplicationFactory
{
    public readonly FakeGoogle Google = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("Google:ClientId", "test-client");
        builder.UseSetting("Google:ClientSecret", "test-secret");
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services => services.PostConfigure<GoogleOptions>(
            GoogleDefaults.AuthenticationScheme, options => options.Backchannel = new HttpClient(Google)));
    }

    public class FakeGoogle : HttpMessageHandler
    {
        public string Email = "oren@test.com";
        public bool EmailVerified = true;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            object body = request.Method == HttpMethod.Post
                ? new { access_token = "google-token", token_type = "Bearer", expires_in = 3600 }
                : new { sub = "1", name = "Oren", email = Email, email_verified = EmailVerified };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) });
        }
    }
}

public class McpTests : IClassFixture<McpWebApplicationFactory>
{
    private const string Callback = "https://claude.ai/api/mcp/auth_callback";
    private const string Verifier = "a-verifier-that-is-long-enough-for-the-specification-0123456789";
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];

    private readonly McpWebApplicationFactory _factory;

    public McpTests(McpWebApplicationFactory factory)
    {
        _factory = factory;
        _ = factory.Services;
        factory.Google.Email = "oren@test.com";
        factory.Google.EmailVerified = true;
        factory.SetupData(session =>
        {
            session.Store(new BlogConfig { Id = BlogConfig.Key, Title = "Test Blog", CustomCss = "hibernatingrhinos" });
            session.Store(new User { Id = "users/1", FullName = "Oren", Email = "oren@test.com", Enabled = true });
            session.Store(new User { Id = "users/2", FullName = "Disabled", Email = "disabled@test.com", Enabled = false });
        });
    }

    [Theory]
    [InlineData("https://www.ayende.com")]
    [InlineData("https://ayende.com")]
    public async Task Discovery_StartsFromThe401_AndEndsAtTheEndpoints(string host)
    {
        var client = CreateClient(host);
        var response = await client.PostAsJsonAsync("/blog/mcp", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains($"resource_metadata=\"{host}/blog/.well-known/oauth-protected-resource\"", response.Headers.WwwAuthenticate.ToString());

        foreach (var url in new[] { "/blog/.well-known/oauth-protected-resource", "/.well-known/oauth-protected-resource/blog/mcp" })
        {
            var resource = await GetJson(client, url);
            Assert.Equal($"{host}/blog/mcp", resource.GetProperty("resource").GetString());
            Assert.Equal("https://ayende.com/blog", resource.GetProperty("authorization_servers")[0].GetString());
        }

        var server = await GetJson(client, "/.well-known/oauth-authorization-server/blog");
        Assert.Equal("https://ayende.com/blog", server.GetProperty("issuer").GetString());
        Assert.Equal("https://ayende.com/blog/oauth/token", server.GetProperty("token_endpoint").GetString());
    }

    [Fact]
    public async Task Discovery_IgnoresAForeignHost()
    {
        var resource = await GetJson(CreateClient("https://evil.example"), "/blog/.well-known/oauth-protected-resource");
        Assert.Equal("https://ayende.com/blog/mcp", resource.GetProperty("resource").GetString());
    }

    [Fact]
    public async Task McpErrors_AreNotRedirectedToTheErrorPage()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/blog/mcp");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetToken());
        request.Headers.Accept.ParseAdd("text/event-stream");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await CreateClient().SendAsync(request)).StatusCode);
    }

    [Theory]
    [InlineData("https://www.ayende.com")]
    [InlineData("https://ayende.com")]
    public async Task FullFlow_IssuesTokens_ThatRotate(string connectorHost)
    {
        var client = CreateClient();
        var clientId = await Register(client);
        var code = await Approve(client, clientId, connectorHost);

        Assert.Equal("invalid_grant", (await Exchange(client, clientId, code, "wrong-verifier")).GetProperty("error").GetString());
        var tokens = await Exchange(client, clientId, code);
        Assert.Equal("invalid_grant", (await Exchange(client, clientId, code)).GetProperty("error").GetString());

        var refresh = tokens.GetProperty("refresh_token").GetString();
        Assert.Equal("invalid_grant", (await Refresh(client, "OAuthClients/other", refresh)).GetProperty("error").GetString());
        var second = await Refresh(client, clientId, refresh);
        Assert.NotEqual(refresh, second.GetProperty("refresh_token").GetString());
        Assert.Equal("invalid_grant", (await Refresh(client, clientId, refresh)).GetProperty("error").GetString());

        // a refresh token is not an access token
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallRaw(second.GetProperty("refresh_token").GetString(), "list_tags", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await CallRaw(second.GetProperty("access_token").GetString(), "list_tags", new { })).StatusCode);
    }

    [Theory]
    [InlineData("disabled@test.com", true)]
    [InlineData("stranger@test.com", true)]
    [InlineData("oren@test.com", false)]
    public async Task GoogleLogin_RejectsOtherAccounts(string email, bool verified)
    {
        _factory.Google.Email = email;
        _factory.Google.EmailVerified = verified;
        var client = CreateClient();
        var response = await SignIn(client, "/blog/admin/posts");
        Assert.Equal("/blog/admin/login?googleFailed=true", response.Headers.Location.ToString());
        Assert.Contains("/admin/login", (await client.GetAsync("/blog/admin/posts")).Headers.Location.ToString());
    }

    [Fact]
    public async Task GoogleLogin_MovesFromWwwToTheMainHost()
    {
        var response = await CreateClient("https://www.ayende.com").GetAsync("/blog/admin/login/google?returnUrl=%2Fblog%2Fadmin");
        Assert.Equal("https://ayende.com/blog/admin/login/google?returnUrl=%2Fblog%2Fadmin", response.Headers.Location.ToString());
    }

    [Fact]
    public async Task GoogleLogin_OpensTheAdmin_ButATokenDoesNot()
    {
        var client = CreateClient();
        Assert.Contains("Sign in with Google", await client.GetStringAsync("/blog/admin/login"));
        Assert.Equal("/blog/admin/posts", (await SignIn(client, "/blog/admin/posts")).Headers.Location.ToString());
        Assert.NotEqual(HttpStatusCode.Redirect, (await client.GetAsync("/blog/admin/posts")).StatusCode);

        var request = new HttpRequestMessage(HttpMethod.Get, "/blog/admin/posts");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetToken());
        Assert.Equal(HttpStatusCode.Redirect, (await CreateClient().SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Authorize_RejectsAForeignRedirect_AndNeedsApproval()
    {
        var client = CreateClient();
        var clientId = await Register(client);
        var foreign = await client.GetAsync(AuthorizeUrl(clientId, "https://evil.example/callback"));
        Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);

        await SignIn(client, "/blog/");
        var withoutForm = await client.PostAsync(AuthorizeUrl(clientId), new FormUrlEncodedContent(new Dictionary<string, string> { ["approve"] = "true" }));
        AssertErrorPage(withoutForm);

        var bad = await client.PostAsJsonAsync("/blog/oauth/register", new { redirect_uris = new[] { "http://evil.example/callback" } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task PasswordSession_CannotApproveAClient()
    {
        _factory.SetupData(session => session.Store(new User { Id = "users/3", FullName = "P", Email = "password@test.com", Enabled = true }.SetPassword("secret-1")));
        var client = CreateClient();
        var page = await client.GetStringAsync("/blog/admin/login");
        await client.PostAsync("/blog/admin/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Login"] = "password@test.com", ["Password"] = "secret-1", ["__RequestVerificationToken"] = FormToken(page)
        }));
        Assert.NotEqual(HttpStatusCode.Redirect, (await client.GetAsync("/blog/admin/posts")).StatusCode);

        var response = await client.GetAsync(AuthorizeUrl(await Register(client)));
        Assert.Contains("/admin/login/google", response.Headers.Location.ToString());
    }

    [Fact]
    public async Task Publish_UsesTheQueue_SendsAnEmail_AndThePreviewWorks()
    {
        var token = await GetToken();
        const string html = "<style>.x{color:red}</style><div class=\"x\"><script>var demo = 1;</script>Hello</div>";
        var post = await Call(token, "publish_post", new { title = "My <first> post", html, tags = new[] { "raven" } });
        var id = post.GetProperty("postId").GetString();
        var url = post.GetProperty("url").GetString();
        Assert.True(post.GetProperty("publishAt").GetDateTimeOffset() > DateTimeOffset.Now);

        using (var session = _factory.GetDocumentStore().OpenSession())
        {
            var stored = session.Load<Post>(id);
            Assert.Equal("users/1", stored.AuthorId);
            Assert.Equal(html, stored.Body);
            Assert.False(stored.SkipAutoReschedule);
            Assert.Equal(stored.PublishAt, session.Load<PostComments>(stored.CommentsId).Post.PublishAt);
            var email = Assert.Single(session.Advanced.LoadStartingWith<SendEmailCommand>("EmailCommands/post-"), x => x.PostId == id);
            Assert.Equal(url, email.PostUrl);
        }

        var anonymous = CreateClient();
        var path = new Uri(url).PathAndQuery;
        Assert.Contains("<script>var demo = 1;</script>", await anonymous.GetStringAsync(path));
        AssertErrorPage(await anonymous.GetAsync(path.Split('?')[0]));

        var edited = await Call(token, "edit_post", new { post_id = id, tags = new[] { "raven", "design" } });
        Assert.Equal(2, edited.GetProperty("tags").GetArrayLength());
        var content = await Call(token, "get_post", new { post_id = id });
        Assert.Equal(html, content.GetProperty("html").GetString());
    }

    [Fact]
    public async Task SpecificDate_IsUsed_ButNotWithLessThanOneDay()
    {
        var token = await GetToken();
        var date = DateTimeOffset.Now.AddDays(40);
        var post = await Call(token, "publish_post", new { title = "Dated", html = "x", tags = Array.Empty<string>(), publish_at = date });
        Assert.Equal(date, post.GetProperty("publishAt").GetDateTimeOffset());

        var early = new { title = "Too early", html = "x", tags = Array.Empty<string>(), publish_at = DateTimeOffset.Now.AddHours(20) };
        Assert.Contains("at least one day", await CallError(token, "publish_post", early));

        // the failed call changes the title first, and nothing of it is saved
        var id = post.GetProperty("postId").GetString();
        Assert.Contains("at least one day", await CallError(token, "edit_post", new { post_id = id, title = "Partial", publish_at = DateTimeOffset.Now }));
        using var session = _factory.GetDocumentStore().OpenSession();
        Assert.Equal("Dated", session.Load<Post>(id).Title);
    }

    [Fact]
    public async Task PublishedPost_CanBeEdited_AndSendsAnEmail_ButNotATweet()
    {
        SeedPublished("posts/900", "Live");
        var token = await GetToken();
        await Call(token, "edit_post", new { post_id = "posts/900", title = "Changed" });

        using var session = _factory.GetDocumentStore().OpenSession();
        var post = session.Load<Post>("posts/900");
        Assert.Equal("Changed", post.Title);
        Assert.True(post.Social.DisableAutoPublish);
        Assert.Single(session.Advanced.LoadStartingWith<SendEmailCommand>("EmailCommands/post-"), x => x.PostId == "posts/900" && x.Type == "PublishedPostChanged");

        Assert.Contains("already published", await CallError(token, "edit_post", new { post_id = "posts/900", publish_at = DateTimeOffset.Now.AddDays(3) }));
        Assert.Contains("There is no post", await CallError(token, "edit_post", new { post_id = "users/1", title = "Changed" }));
    }

    [Fact]
    public async Task Revisions_ListReadAndRestore()
    {
        SeedPublished("posts/901", "First");
        SeedPublished("posts/902", "Other");
        var token = await GetToken();
        await Call(token, "edit_post", new { post_id = "posts/901", title = "Second", html = "two", tags = new[] { "b" } });
        await Call(token, "edit_post", new { post_id = "posts/901", title = "Third" });
        await Call(token, "edit_post", new { post_id = "posts/902", title = "Other changed" });

        Assert.Equal(new[] { "Second", "First" }, (await RevisionsOf(token, "posts/901")).Select(x => x.GetProperty("title").GetString()));
        var first = (await RevisionsOf(token, "posts/901")).Single(x => x.GetProperty("title").GetString() == "First").GetProperty("revisionId").GetString();
        Assert.Equal("x", (await Call(token, "get_post", new { post_id = "posts/901", revision_id = first })).GetProperty("html").GetString());

        await Call(token, "restore_revision", new { post_id = "posts/901", revision_id = first });
        using (var session = _factory.GetDocumentStore().OpenSession())
        {
            var post = session.Load<Post>("posts/901");
            Assert.Equal("First", post.Title);
            Assert.Equal("x", post.Body);
            Assert.Empty(post.Tags);
        }

        // the restore can be undone
        var third = (await RevisionsOf(token, "posts/901")).Single(x => x.GetProperty("title").GetString() == "Third").GetProperty("revisionId").GetString();
        await Call(token, "restore_revision", new { post_id = "posts/901", revision_id = third });
        Assert.Equal("Third", (await Call(token, "get_post", new { post_id = "posts/901" })).GetProperty("post").GetProperty("title").GetString());

        var other = (await RevisionsOf(token, "posts/902")).First().GetProperty("revisionId").GetString();
        Assert.Contains("has no revision", await CallError(token, "restore_revision", new { post_id = "posts/901", revision_id = other }));
    }

    [Fact]
    public async Task AdminEdit_StoresARevision()
    {
        SeedPublished("posts/903", "Before admin");
        var client = CreateClient();
        await SignIn(client, "/blog/");
        var page = await client.GetStringAsync("/blog/admin/posts/edit/903");
        var saved = await client.PostAsync("/blog/admin/posts/update", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Id"] = "903", ["Title"] = "After admin", ["Body"] = "y", ["ContentType"] = "Html", ["Tags"] = "a", ["AllowComments"] = "true",
            ["CreatedAt"] = DateTimeOffset.Now.ToString("o"), ["PublishAt"] = DateTimeOffset.Now.AddDays(-1).ToString("o"),
            ["__RequestVerificationToken"] = FormToken(page)
        }));
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Contains(await RevisionsOf(await GetToken(), "posts/903"), x => x.GetProperty("title").GetString() == "Before admin");
    }

    [Fact]
    public async Task Images_ByLinkOnce_AndInline()
    {
        var token = await GetToken();
        var client = CreateClient();
        var upload = await Call(token, "create_image_upload", new { file_name = "My Plan.PNG" });
        var uploadUrl = new Uri(upload.GetProperty("uploadUrl").GetString()).PathAndQuery;
        var imageUrl = upload.GetProperty("imageUrl").GetString();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(uploadUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsync(uploadUrl, new ByteArrayContent("<html>"u8.ToArray()))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsync(uploadUrl, new ByteArrayContent(Png))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsync(uploadUrl, new ByteArrayContent(Png))).StatusCode);

        var image = await client.GetAsync(imageUrl);
        Assert.Equal("image/png", image.Content.Headers.ContentType.MediaType);
        Assert.Equal(Png, await image.Content.ReadAsByteArrayAsync());

        var inline = await CallRaw(token, "upload_image", new { file_name = "a.png", base64 = Convert.ToBase64String(Png) });
        Assert.Contains("/blog/Images/a-", await inline.Content.ReadAsStringAsync());
        Assert.Contains("extension", await CallError(token, "upload_image", new { file_name = "a.gif", base64 = Convert.ToBase64String(Png) }));
    }

    [Fact]
    public void UserWithoutPassword_CannotSignInWithAnyPassword()
    {
        Assert.False(new User().ValidatePassword("anything"));
        Assert.True(new User().SetPassword("secret").ValidatePassword("secret"));
    }

    private void SeedPublished(string id, string title) => _factory.SetupData(session =>
    {
        var commentsId = id + "/comments";
        session.Store(new PostComments { Id = commentsId, Comments = [], Spam = [], Post = new PostComments.PostReference { Id = id } });
        session.Store(new Post { Id = id, Title = title, Body = "x", AuthorId = "users/1", CommentsId = commentsId, PublishAt = DateTimeOffset.Now.AddDays(-1), Tags = [] });
    });

    private async Task<List<JsonElement>> RevisionsOf(string token, string id)
    {
        var result = await Call(token, "list_revisions", new { post_id = id });
        return (result.ValueKind == JsonValueKind.Array ? result : result.GetProperty("result")).EnumerateArray().ToList();
    }

    private HttpClient CreateClient(string host = "https://ayende.com") => _factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false, BaseAddress = new Uri(host)
    });

    // in Production the blog answers an empty 4xx with a redirect to its error page
    private static void AssertErrorPage(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/error", response.Headers.Location.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<JsonElement> GetJson(HttpClient client, string url) =>
        await (await client.GetAsync(url)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<string> Register(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/blog/oauth/register", new { client_name = "Claude", redirect_uris = new[] { Callback } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("client_id").GetString();
    }

    private static string AuthorizeUrl(string clientId, string redirectUri = Callback, string connectorHost = "https://ayende.com") => QueryHelpers.AddQueryString("/blog/oauth/authorize", new Dictionary<string, string>
    {
        ["client_id"] = clientId, ["redirect_uri"] = redirectUri, ["response_type"] = "code", ["state"] = "a+b",
        ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier))),
        ["code_challenge_method"] = "S256", ["resource"] = connectorHost + "/blog/mcp", ["scope"] = "blog"
    });

    /// <summary>Goes to Google and back, and returns the response of the callback.</summary>
    private static async Task<HttpResponseMessage> SignIn(HttpClient client, string returnUrl)
    {
        var toGoogle = await client.GetAsync("/blog/admin/login/google?returnUrl=" + Uri.EscapeDataString(returnUrl));
        var query = QueryHelpers.ParseQuery(toGoogle.Headers.Location.Query);
        Assert.Equal(new Uri(client.BaseAddress, "/blog/signin-google").ToString(), query["redirect_uri"]);
        return await client.GetAsync("/blog/signin-google?code=google-code&state=" + Uri.EscapeDataString(query["state"]));
    }

    private static async Task<string> Approve(HttpClient client, string clientId, string connectorHost = "https://ayende.com")
    {
        var url = AuthorizeUrl(clientId, connectorHost: connectorHost);
        var toLogin = await client.GetAsync(url);
        var returnUrl = QueryHelpers.ParseQuery(new Uri(new Uri("https://ayende.com"), toLogin.Headers.Location).Query)["returnUrl"];
        var back = await SignIn(client, returnUrl);
        var page = await client.GetStringAsync(back.Headers.Location);
        Assert.Contains("claude.ai", page);

        var action = WebUtility.HtmlDecode(Regex.Match(page, "action=\"([^\"]+)\"").Groups[1].Value);
        var approved = await client.PostAsync(action, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["approve"] = "true", ["__RequestVerificationToken"] = FormToken(page)
        }));
        Assert.StartsWith(Callback + "?", approved.Headers.Location.ToString());
        var query = QueryHelpers.ParseQuery(approved.Headers.Location.Query);
        Assert.Equal("a+b", query["state"]);
        return query["code"];
    }

    private static string FormToken(string page) => Regex.Match(page, "__RequestVerificationToken[^>]*value=\"([^\"]+)\"").Groups[1].Value;

    private static async Task<JsonElement> PostToken(HttpClient client, Dictionary<string, string> form) =>
        await (await client.PostAsync("/blog/oauth/token", new FormUrlEncodedContent(form))).Content.ReadFromJsonAsync<JsonElement>();

    private static Task<JsonElement> Exchange(HttpClient client, string clientId, string code, string verifier = Verifier) => PostToken(client, new()
    {
        ["grant_type"] = "authorization_code", ["client_id"] = clientId, ["code"] = code, ["redirect_uri"] = Callback, ["code_verifier"] = verifier
    });

    private static Task<JsonElement> Refresh(HttpClient client, string clientId, string token) => PostToken(client, new()
    {
        ["grant_type"] = "refresh_token", ["client_id"] = clientId, ["refresh_token"] = token
    });

    private async Task<string> GetToken()
    {
        var client = CreateClient();
        var clientId = await Register(client);
        return (await Exchange(client, clientId, await Approve(client, clientId))).GetProperty("access_token").GetString();
    }

    private Task<HttpResponseMessage> CallRaw(string token, string tool, object arguments)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/blog/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments } })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        return CreateClient().SendAsync(request);
    }

    private async Task<JsonElement> CallResult(string token, string tool, object arguments)
    {
        var response = await CallRaw(token, tool, arguments);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        var json = body.StartsWith('{') ? body : body.Split('\n').Last(x => x.StartsWith("data: "))["data: ".Length..];
        return JsonDocument.Parse(json).RootElement.GetProperty("result");
    }

    private async Task<JsonElement> Call(string token, string tool, object arguments)
    {
        var result = await CallResult(token, tool, arguments);
        Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.ToString());
        return result.GetProperty("structuredContent");
    }

    private async Task<string> CallError(string token, string tool, object arguments)
    {
        var result = await CallResult(token, tool, arguments);
        Assert.True(result.GetProperty("isError").GetBoolean(), result.ToString());
        return result.GetProperty("content")[0].GetProperty("text").GetString();
    }
}
