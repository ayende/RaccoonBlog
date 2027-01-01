using FluentScheduler;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.ViewFeatures.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using NLog;
using NLog.Web;
using RaccoonBlog.Web.Helpers;
using RaccoonBlog.Web.Helpers.Binders;
using RaccoonBlog.Web.Infrastructure.Configuration;
using RaccoonBlog.Web.Infrastructure.DataProtection;
using RaccoonBlog.Web.Infrastructure.Mcp;
using RaccoonBlog.Web.Infrastructure.OAuth;
using RaccoonBlog.Web.Services;
using Raven.Client.Documents;
using Raven.Client.Documents.Conventions;
using Raven.Client.Documents.Operations.AI.Agents;
using RaccoonBlog.Web.Infrastructure.GenAiTasks;
using Raven.Client.Documents.Session;
using Raven.Client.Http;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using WilderMinds.MetaWeblog;
using MetaWeblogService = RaccoonBlog.Web.Services.MetaWeblogService;

var builder = WebApplication.CreateBuilder(args);

// Initialize ConfigurationHelper early
ConfigurationHelper.Initialize(builder.Configuration);

// Configure NLog
builder.Logging.ClearProviders();
builder.Host.UseNLog();

builder.Services.AddRouting(options => options.LowercaseUrls = true);

// Add services to the container
builder.Services.AddControllersWithViews(options =>
{
    options.ModelBinderProviders.Insert(0, new GuidBinderProvider());
    options.ModelBinderProviders.Insert(0, new RemoveSpacesEnumBinderProvider());
})
.AddNewtonsoftJson()
.AddSessionStateTempDataProvider();
builder.Services.AddScoped<MediaService>();
builder.Services.AddSingleton<BannerService>();
builder.Services.AddMetaWeblog<MetaWeblogService>();
builder.Services.AddSingleton<CacheSignalService>();
builder.Services.AddWebOptimizer(pipeline =>
{
    pipeline.AddJavaScriptBundle("/js/main-bundle.min.js", "js/moment.js", "js/lib/MarkdownDeepLib.min.js", "js/utils.js", "js/raccoon-blog.js", "js/setup.js", "js/jquery.twbsPagination.js", "js/jquery.validate.js", "js/jquery.validate.unobtrusive.js");
    pipeline.AddJavaScriptBundle("/admin/js/admin-scripts-bundle.min.js", "js/bootstrap.js");

    pipeline.AddLessBundle("/admin/css/admin.styles.css", "admin/css/admin.bundle.less")
            .MinifyCss();

    var env = builder.Environment;
    var cssRootPath = Path.Combine(env.WebRootPath, "css");

    if (Directory.Exists(cssRootPath))
    {
        var bundleFiles = Directory.GetFiles(cssRootPath, "*.bundle.less");

        foreach (var bundleFile in bundleFiles)
        {
            var fileName = Path.GetFileName(bundleFile);
            var themeName = fileName.Substring(0, fileName.IndexOf(".bundle.less"));

            pipeline.AddLessBundle($"/css/custom/{themeName}.css", $"css/{themeName}.bundle.less")
                    .MinifyCss();
        }
    }
});
builder.Services.AddOutputCache();
builder.Services.AddMemoryCache();
// Configure Session (required for session-based TempData)
builder.Services.AddSession(options =>
{
    options.IdleTimeout = TimeSpan.FromMinutes(30);
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;
});


builder.Services.AddAntiforgery(options =>
{

    options.Cookie.Name = ".RaccoonBlog.Antiforgery";

    options.Cookie.Path = "/blog";

    options.Cookie.HttpOnly = true;


    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
});

// Configure TempData to use JSON serialization instead of BSON
builder.Services.AddSingleton<TempDataSerializer, JsonTempDataSerializer>();

builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient<Recaptcha2Verifier>(client => {
    client.BaseAddress = new Uri("https://www.google.com");
});
builder.Services.AddScoped<Recaptcha2Helper>();
builder.Services.AddScoped<RaccoonBlog.Web.Helpers.SignInHelper>();
// Configure RavenDB DocumentStore
var ravenUrls = builder.Configuration["Raven:Urls"]?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? ["http://localhost:8080"];
var ravenDatabase = builder.Configuration["Raven:Database"] ?? "blog.ayende.com";

ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
ServicePointManager.CheckCertificateRevocationList = false;

var documentStore = new DocumentStore
{
    Urls = ravenUrls,
    Database = ravenDatabase,
    Conventions = new DocumentConventions
    {
        AggressiveCache = { Mode = AggressiveCacheMode.TrackChanges },
        FindCollectionName = type => type == typeof(RaccoonBlog.Web.Models.SendEmailCommand)
            ? "EmailCommands"
            : DocumentConventions.DefaultGetCollectionName(type)
    }
};

// Certificate configuration
var certificatePath = builder.Configuration["Raven:CertificatePath"];
if (!string.IsNullOrEmpty(certificatePath))
{
    var certificatePassword = builder.Configuration["Raven:CertificatePassword"];
    documentStore.Certificate = new X509Certificate2(certificatePath, certificatePassword);
}

// Request timeout configuration
if (int.TryParse(builder.Configuration["Raven:RequestsTimeoutInSec"], out int timeoutSeconds))
{
    documentStore.Conventions.RequestTimeout = TimeSpan.FromSeconds(timeoutSeconds);
}

documentStore.Initialize();

// Configure GenAI tasks and subscriptions
ConfigureRefreshAndGenAiTasks(documentStore, builder.Configuration);

builder.Services.AddSingleton<IDocumentStore>(documentStore);

builder.Services.AddDataProtection()
    .SetApplicationName("RaccoonBlog")
    .AddKeyManagementOptions(o => o.XmlRepository = new RavenDbXmlRepository(documentStore));

builder.Services.AddScoped<IDocumentSession>(ctx =>
{
    return ctx.GetRequiredService<IDocumentStore>().OpenSession();
});

builder.Services.AddScoped<RaccoonBlog.Web.Models.BlogConfig>(ctx =>
{
    var session = ctx.GetRequiredService<IDocumentSession>();
    using (session.Advanced.DocumentStore.AggressivelyCacheFor(TimeSpan.FromMinutes(5)))
    {
        return session.Load<RaccoonBlog.Web.Models.BlogConfig>("Blog/Config")
                ?? new RaccoonBlog.Web.Models.BlogConfig();
    }
});

// Configure Authentication (cookie auth for the blog admin)
var authentication = builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Path = "/blog";
        options.Cookie.Name = ".RaccoonBlog.Auth";
        options.LoginPath = "/admin/login";
        options.AccessDeniedPath = "/admin/login";
        options.LogoutPath = "/admin/login/logout";
    })
    .AddScheme<AuthenticationSchemeOptions, McpTokenHandler>(McpTokenHandler.SchemeName, _ => { });

if (GoogleLogin.IsConfigured(builder.Configuration))
    authentication.AddGoogle(options => GoogleLogin.Configure(options, builder.Configuration));

builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.Stateless = true)
    .WithTools<BlogTools>();

// Configure AutoMapper using modern DI pattern for AutoMapper 15.x
// This automatically registers IMapper in DI and scans for profiles
builder.Services.AddAutoMapper(cfg =>
{
    // Add only specific profiles to avoid scanning classes that reference System.Web
    // Don't use assembly scanning as it will scan ALL types including MetaWeblog which has System.Web dependencies
    cfg.AddProfile<RaccoonBlog.Web.Infrastructure.AutoMapper.AutoMapperConfiguration>();
    cfg.AddProfile<RaccoonBlog.Web.Infrastructure.AutoMapper.Profiles.PostViewModelMapperProfile>();
    cfg.AddProfile<RaccoonBlog.Web.Infrastructure.AutoMapper.Profiles.PostsViewModelMapperProfile>();
    cfg.AddProfile<RaccoonBlog.Web.Infrastructure.AutoMapper.Profiles.TagsListViewModelMapperProfile>();
    cfg.AddProfile<RaccoonBlog.Web.Infrastructure.AutoMapper.Profiles.SectionMapperProfile>();
    cfg.AddProfile<RaccoonBlog.Web.Infrastructure.AutoMapper.Profiles.SeriesMapperProfile>();
    cfg.AddProfile<RaccoonBlog.Web.Infrastructure.AutoMapper.Profiles.UserAdminMapperProfile>();
    cfg.AddProfile<RaccoonBlog.Web.Infrastructure.AutoMapper.Profiles.PostsAdminViewModelMapperProfile>();
});

// Initialize FluentScheduler jobs
JobManager.JobException += info =>
{
    var logger = LogManager.GetCurrentClassLogger();
    logger.Fatal(info.Exception, $"Error executing background job {info.Name}.");
};

var app = builder.Build();

app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
});

// Initialize AutoMapper extensions with the IMapper instance from the ROOT service provider
// IMPORTANT: Do NOT use a scoped service provider here, as it will be disposed
// and AutoMapper will try to use the disposed provider for type converters
var mapper = app.Services.GetRequiredService<AutoMapper.IMapper>();
RaccoonBlog.Web.Infrastructure.AutoMapper.AutoMapperExtensions.Initialize(mapper);

// Configure the HTTP request pipeline
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Error/Index");
    app.UseStatusCodePagesWithReExecute("/Error/{0}");
    app.UseHsts();
}

app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? string.Empty;

    // OAuth clients look for the metadata at the root of the host, and not all of them follow redirects
    if (path.StartsWith("/.well-known/oauth-", StringComparison.OrdinalIgnoreCase))
    {
        context.Request.Path = "/blog" + path;
    }
    else if (!path.StartsWith("/blog", StringComparison.OrdinalIgnoreCase))
    {
        var encoded = context.Request.Path.ToUriComponent();
        var newPath = "/blog" + (encoded.EndsWith("/") ? encoded : encoded + "/");
        context.Response.Redirect(newPath);
        return;
    }
    await next();
});

app.UsePathBase("/blog");

app.UseHttpsRedirection();
app.UseWebOptimizer();

app.UseStaticFiles();

app.UseRouting();

app.UseOutputCache();

// Add session middleware (must be before authentication and authorization)
app.UseSession();

// Google compares the callback URL with the registered one, and the application sees http because TLS ends at the proxy
app.Use((context, next) =>
{
    if (context.Request.Path.StartsWithSegments(GoogleLogin.CallbackPath) || context.Request.Path.StartsWithSegments("/admin/login/google"))
        context.Request.Scheme = new Uri(OAuthUrls.Issuer).Scheme;
    return next();
});

app.UseAuthentication();
app.UseAuthorization();

app.Use(async (context, next) =>
{
    // the MCP tools save their own changes. A failed tool call is also a 200, and must not save a partial edit
    if (context.Request.Path.StartsWithSegments("/mcp"))
    {
        // MCP clients need the plain status code, for example 405 for GET, and not a redirect to the error page
        if (context.Features.Get<IStatusCodePagesFeature>() is { } statusCodePages)
            statusCodePages.Enabled = false;
        await next();
        return;
    }

    var session = context.RequestServices.GetRequiredService<IDocumentSession>();

    await next();

    if (context.Response.StatusCode < 400 && context.Request.Method != "GET")
    {
        session.SaveChanges();
    }
});

app.MapRaccoonBlogRoutes();

// Map controller routes - Use MapAreaControllerRoute for Admin area
app.MapAreaControllerRoute(
    name: "admin",
    areaName: "Admin",
    pattern: "Admin/{controller=Posts}/{action=Index}/{id?}/{slug?}");

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Posts}/{action=Index}/{id?}");

app.UseMetaWeblog("/Services/MetaWeblogAPI.ashx");

app.MapMcp("/mcp").RequireAuthorization(policy => policy
    .AddAuthenticationSchemes(McpTokenHandler.SchemeName)
    .RequireAuthenticatedUser());
    
app.Run();

static void ConfigureRefreshAndGenAiTasks(IDocumentStore store, Microsoft.Extensions.Configuration.IConfiguration configuration)
{
    var log = LogManager.GetCurrentClassLogger();

    // Enable document refresh (needed for future post @refresh triggers)
    try
    {
        var refreshConfig = new Raven.Client.Documents.Operations.Refresh.RefreshConfiguration
        {
            Disabled = false,
            RefreshFrequencyInSec = 60,
            MaxItemsToProcess = 500
        };
        store.Maintenance.Send(new Raven.Client.Documents.Operations.Refresh.ConfigureRefreshOperation(refreshConfig));
        log.Info("Document refresh enabled.");
    }
    catch (Exception e)
    {
        log.Error(e, "Failed to configure refresh.");
    }

    // Enable document expiration (removes old OAuth tickets, unused OAuth clients and image upload links)
    try
    {
        store.Maintenance.Send(new Raven.Client.Documents.Operations.Expiration.ConfigureExpirationOperation(
            new Raven.Client.Documents.Operations.Expiration.ExpirationConfiguration { Disabled = false, DeleteFrequencyInSec = 3600 }));
        log.Info("Document expiration enabled.");
    }
    catch (Exception e)
    {
        log.Error(e, "Failed to configure expiration.");
    }

    var enableBackgroundTasks = true;
    if (bool.TryParse(configuration["AppSettings:EnableBackgroundTasks"], out var backgroundTasksFlag))
        enableBackgroundTasks = backgroundTasksFlag;

    if (!enableBackgroundTasks)
    {
        log.Info("Background tasks disabled (AppSettings:EnableBackgroundTasks=false); skipping GenAI task registration and subscription workers.");
        return;
    }

    // Register GenAI tasks (each in its own file under Infrastructure/GenAiTasks/)
    SpamFilterGenAiTask.Register(store);
    SeoAnalysisGenAiTask.Register(store);
    SocialMediaGenAiTask.Register(store);

    // Start subscription workers
    RaccoonBlog.Web.Infrastructure.EmailSubscription.Start(store, configuration);
    RaccoonBlog.Web.Infrastructure.SocialPostingSubscription.Start(store);
}

// Custom JSON TempData Serializer to replace BSON serializer
public class JsonTempDataSerializer : TempDataSerializer
{
    private static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
    {
        TypeNameHandling = TypeNameHandling.None,
        ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
        NullValueHandling = NullValueHandling.Include
    };

    public override IDictionary<string, object> Deserialize(byte[] value)
    {
        if (value == null || value.Length == 0)
        {
            return new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        }

        var json = Encoding.UTF8.GetString(value);
        return JsonConvert.DeserializeObject<Dictionary<string, object>>(json, Settings)
            ?? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
    }

    public override byte[] Serialize(IDictionary<string, object> values)
    {
        if (values == null || values.Count == 0)
        {
            return Array.Empty<byte>();
        }

        var json = JsonConvert.SerializeObject(values, Settings);
        return Encoding.UTF8.GetBytes(json);
    }
}

// Partial Program class to make it accessible for WebApplicationFactory in integration tests
public partial class Program { }
