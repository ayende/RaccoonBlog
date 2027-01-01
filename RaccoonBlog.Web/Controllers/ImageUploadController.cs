using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using RaccoonBlog.Web.Infrastructure.Mcp;
using RaccoonBlog.Web.Services;
using Raven.Client.Documents.Session;

namespace RaccoonBlog.Web.Controllers;

/// <summary>
/// Receives the images for the create_image_upload MCP tool. The one-time token in the URL is the authorization,
/// so that a script or a signed-out browser can upload.
/// </summary>
[Route("image-upload/{token}")]
public class ImageUploadController : Controller
{
    private const int MaxImageSize = 10 * 1024 * 1024;

    private readonly IDocumentSession _session;
    private readonly MediaService _mediaService;

    public ImageUploadController(IDocumentSession session, MediaService mediaService)
    {
        _session = session;
        _mediaService = mediaService;
    }

    [HttpGet]
    public IActionResult Index(string token)
    {
        var upload = ImageUpload.Load(_session, token);
        return upload == null ? NotFound("This link was used or has expired.") : View(upload);
    }

    [HttpPut]
    [RequestSizeLimit(MaxImageSize)]
    public async Task<IActionResult> Upload(string token)
    {
        var upload = ImageUpload.Load(_session, token);
        if (upload == null)
            return NotFound("This link was used or has expired.");

        using var stream = new MemoryStream();
        await Request.Body.CopyToAsync(stream);

        var contentType = ImageUpload.ContentTypeByContent(stream.ToArray());
        if (contentType == null || contentType != ImageUpload.ContentTypeByName(upload.FileName))
            return BadRequest($"The file is not the {Path.GetExtension(upload.FileName)} image that this link is for.");

        // SaveImage saves the same session, so the link ends together with the upload
        _session.Delete(upload);
        _mediaService.SaveImage(stream, upload.FileName, contentType);
        return Ok($"/blog/Images/{upload.FileName}");
    }
}
