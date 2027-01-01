using System;
using System.IO;
using RaccoonBlog.Web.Models;
using Scriban;
using Xunit;

namespace RaccoonBlog.IntegrationTests.EmailTemplates;

public class PostScheduledTemplateTests
{
    [Fact]
    public void Template_Renders_TheLink_AndEncodesTheTitle()
    {
        var asm = typeof(SendEmailCommand).Assembly;
        var name = Array.Find(asm.GetManifestResourceNames(), n => n.EndsWith("EmailTemplates.PostScheduled.html", StringComparison.OrdinalIgnoreCase));
        using var reader = new StreamReader(asm.GetManifestResourceStream(name));
        var template = Template.Parse(reader.ReadToEnd());
        Assert.False(template.HasErrors, string.Join("; ", template.Messages));

        var command = new SendEmailCommand { PostTitle = "A <b> title", PostUrl = "https://www.ayende.com/blog/1/a?key=k" };
        var html = template.Render(new { command.PostTitle, command.PostUrl, post_publish_at = "Monday", blog_name = "Blog" });

        Assert.Contains("href=\"https://www.ayende.com/blog/1/a?key=k\"", html);
        Assert.Contains("A &lt;b&gt; title", html);
        Assert.Contains("Monday", html);
    }
}
