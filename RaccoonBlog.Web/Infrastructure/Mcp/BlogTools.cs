using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using HibernatingRhinos.Loci.Common.Models;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using RaccoonBlog.Web.Infrastructure.Common;
using RaccoonBlog.Web.Infrastructure.Indexes;
using RaccoonBlog.Web.Infrastructure.OAuth;
using RaccoonBlog.Web.Models;
using RaccoonBlog.Web.Services;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;

namespace RaccoonBlog.Web.Infrastructure.Mcp;

/// <summary>
/// The MCP tools. They only change posts that are not published yet, so the owner can always review first.
/// </summary>
[McpServerToolType]
public class BlogTools
{
    private static readonly TimeSpan MinimumNotice = TimeSpan.FromDays(1);

    private readonly IDocumentSession _session;
    private readonly MediaService _mediaService;
    private readonly CacheSignalService _cacheSignal;

    public BlogTools(IDocumentSession session, MediaService mediaService, CacheSignalService cacheSignal)
    {
        _session = session;
        _mediaService = mediaService;
        _cacheSignal = cacheSignal;
    }

    [McpServerTool(Name = "publish_post", Title = "Schedule a blog post", ReadOnly = false, Destructive = false, UseStructuredContent = true)]
    [Description("Schedules a new blog post. It never goes live immediately. Omit publish_at, and the blog puts the post at the end of its queue. " +
                 "Returns the publish date and a secret preview URL. Open the preview URL to check how the post looks.")]
    public PostInfo PublishPost(
        ClaimsPrincipal user,
        [Description("Plain text title")] string title,
        [Description("The post body, as an HTML fragment. It can contain style and script elements. Do not repeat the title.")] string html,
        [Description("Tags. Use list_tags to find the existing ones.")] string[] tags,
        [Description("Only when the user asks for a specific date. ISO 8601 with an offset, at least one day from now. Later posts in the queue move to make room.")]
        DateTimeOffset? publish_at = null)
    {
        var now = DateTimeOffset.Now;
        var strategy = new PostSchedulingStrategy(_session, now);
        var publishAt = publish_at == null ? strategy.Schedule() : strategy.Schedule(RequireNotice(publish_at.Value, now));

        var comments = new PostComments { Comments = [], Spam = [] };
        _session.Store(comments);

        var post = new Post
        {
            AuthorId = user.FindFirstValue(ClaimTypes.NameIdentifier),
            Title = CleanTitle(title),
            Body = Require(html, "html"),
            ContentType = DynamicContentType.Html,
            Tags = CleanTags(tags),
            CommentsId = comments.Id,
            CreatedAt = now,
            PublishAt = publishAt,
            SkipAutoReschedule = publish_at != null,
            AllowComments = true
        };
        _session.Store(post);
        comments.Post = new PostComments.PostReference { Id = post.Id, PublishAt = publishAt };

        _session.Store(new SendEmailCommand
        {
            Type = "PostScheduled",
            Subject = $"Blog post scheduled for {publishAt:MMM d}: {post.Title}",
            PostId = post.Id,
            PostTitle = post.Title,
            PostPublishAt = publishAt,
            PostUrl = PreviewUrl(post),
            CreatedAt = now
        }, "EmailCommands/post-scheduled-" + Guid.NewGuid().ToString("N"));

        Save();
        return PostInfo.From(post);
    }

    [McpServerTool(Name = "edit_post", Title = "Edit a scheduled post", ReadOnly = false, Destructive = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Changes a post that is not published yet. Omitted values stay as they are. Call get_post first, because the user can edit the post on the blog as well.")]
    public PostInfo EditPost(
        ClaimsPrincipal user,
        [Description("For example posts/1234-A")] string post_id,
        [Description("The new title")] string title = null,
        [Description("The complete new body. It replaces the current one.")] string html = null,
        [Description("The complete new list of tags. It replaces the current one.")] string[] tags = null,
        [Description("Only when the user asks for a specific date. ISO 8601 with an offset, at least one day from now.")] DateTimeOffset? publish_at = null)
    {
        var now = DateTimeOffset.Now;
        var post = LoadPost(post_id);
        if (post.PublishAt <= now)
            throw new McpException($"{post.Id} is already published, so it can only be edited on the blog");

        if (title != null)
            post.Title = CleanTitle(title);
        if (html != null)
            post.Body = Require(html, "html");
        if (tags != null)
            post.Tags = CleanTags(tags);
        if (publish_at != null)
        {
            post.PublishAt = new PostSchedulingStrategy(_session, now).Schedule(RequireNotice(publish_at.Value, now));
            post.SkipAutoReschedule = true;
            _session.Load<PostComments>(post.CommentsId).Post.PublishAt = post.PublishAt;
        }

        post.LastEditedByUserId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        post.LastEditedAt = now;

        Save();
        return PostInfo.From(post);
    }

    [McpServerTool(Name = "get_post", Title = "Read a post", ReadOnly = true, UseStructuredContent = true)]
    [Description("Returns a post with its HTML body. It works for scheduled and for published posts.")]
    public PostContent GetPost([Description("For example posts/1234-A")] string post_id)
    {
        var post = LoadPost(post_id);
        return new PostContent(PostInfo.From(post), post.Body);
    }

    [McpServerTool(Name = "list_scheduled_posts", Title = "List the queue", ReadOnly = true, UseStructuredContent = true)]
    [Description("Lists the posts that are not published yet, in publishing order.")]
    public List<PostInfo> ListScheduledPosts()
    {
        var now = DateTimeOffset.Now;
        return _session.Query<Post>()
            .Where(x => x.PublishAt > now)
            .OrderBy(x => x.PublishAt)
            .Take(256)
            .ToList()
            .Select(PostInfo.From)
            .ToList();
    }

    [McpServerTool(Name = "list_tags", Title = "List the tags", ReadOnly = true, UseStructuredContent = true)]
    [Description("Lists the tags that the blog used in the last two years, most used first.")]
    public List<string> ListTags()
    {
        var since = DateTimeOffset.Now.AddYears(-2);
        return _session.Query<Tags_Count.ReduceResult, Tags_Count>()
            .Where(x => x.LastSeenAt > since)
            .OrderByDescending(x => x.Count)
            .Take(256)
            .ToList()
            .Select(x => x.Name)
            .ToList();
    }

    [McpServerTool(Name = "create_image_upload", Title = "Get an image upload link", ReadOnly = false, Destructive = false, UseStructuredContent = true)]
    [Description("Returns a one-time link, valid for one hour, to upload one PNG, JPEG, GIF or WebP image of up to 10 MB, and the URL that the image will have. " +
                 "Upload with: curl -T <file> <upload_url>. Without network access, give upload_url to the user, who can open it and select the file. " +
                 "Write diagrams as inline SVG in the post instead.")]
    public ImageUploadInfo CreateImageUpload([Description("For example query-plan.png")] string file_name)
    {
        RequireImageName(file_name);
        var upload = ImageUpload.Create(_session, file_name);
        _session.SaveChanges();
        return new ImageUploadInfo($"{OAuthUrls.Issuer}/image-upload/{upload.Token}", ImageUrl(upload.FileName));
    }

    [McpServerTool(Name = "upload_image", Title = "Upload a small image", ReadOnly = false, Destructive = false)]
    [Description("Uploads a small PNG, JPEG, GIF or WebP image, a few KB, and returns its URL. Use create_image_upload for anything larger.")]
    public string UploadImage(
        [Description("For example icon.png")] string file_name,
        [Description("The image bytes, as base64")] string base64)
    {
        var contentType = RequireImageName(file_name);
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            throw new McpException("The base64 value is not valid");
        }
        if (ImageUpload.ContentTypeByContent(bytes) != contentType)
            throw new McpException("The bytes do not match the file extension");

        using var stream = new MemoryStream(bytes);
        return ImageUrl(_mediaService.SaveImage(stream, ImageUpload.UniqueFileName(file_name), contentType));
    }

    private void Save()
    {
        _session.SaveChanges();
        _cacheSignal.Invalidate(CacheKeys.SectionArea);
    }

    private Post LoadPost(string id)
    {
        var post = id?.StartsWith("posts/", StringComparison.OrdinalIgnoreCase) == true
            ? _session.Include<Post>(x => x.CommentsId).Load<Post>(id)
            : null;
        return post ?? throw new McpException($"There is no post {id}");
    }

    private static string RequireImageName(string fileName) =>
        ImageUpload.ContentTypeByName(fileName) ?? throw new McpException("The file name must end with .png, .jpg, .jpeg, .gif or .webp");

    private static DateTimeOffset RequireNotice(DateTimeOffset publishAt, DateTimeOffset now) =>
        publishAt >= now + MinimumNotice
            ? publishAt
            : throw new McpException($"publish_at must be at least one day from now. It is now {now:o}");

    private static string CleanTitle(string title) => Regex.Replace(Require(title, "title"), @"\s+", " ").Trim();

    private static List<string> CleanTags(string[] tags) =>
        (tags ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct().ToList();

    private static string Require(string value, string name) =>
        string.IsNullOrWhiteSpace(value) ? throw new McpException($"{name} is required") : value;

    private static string ImageUrl(string fileName) => $"/blog/Images/{fileName}";

    private static string PreviewUrl(Post post) =>
        $"{OAuthUrls.Issuer}/{post.GetIdForUrl()}/{SlugConverter.TitleToSlug(post.Title)}?key={post.ShowPostEvenIfPrivate}";

    public record PostInfo(string PostId, string Title, DateTimeOffset PublishAt, bool HasFixedDate, IEnumerable<string> Tags, string Url)
    {
        public static PostInfo From(Post post) =>
            new(post.Id, post.Title, post.PublishAt, post.SkipAutoReschedule, post.Tags ?? [], PreviewUrl(post));
    }

    public record PostContent(PostInfo Post, string Html);

    public record ImageUploadInfo(string UploadUrl, string ImageUrl);
}
