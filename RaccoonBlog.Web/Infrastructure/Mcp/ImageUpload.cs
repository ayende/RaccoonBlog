using System;
using System.IO;
using System.Linq;
using Raven.Client.Documents.Session;

namespace RaccoonBlog.Web.Infrastructure.Mcp;

/// <summary>A one-time permission to upload one image. The id is the secret part of the upload URL.</summary>
public class ImageUpload
{
    public const string IdPrefix = "ImageUploads/";

    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    public string Id { get; set; }
    public string FileName { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }

    public string Token => Id[IdPrefix.Length..];

    public static ImageUpload Create(IDocumentSession session, string fileName)
    {
        var upload = new ImageUpload
        {
            Id = IdPrefix + Guid.NewGuid().ToString("N"),
            FileName = UniqueFileName(fileName),
            ExpiresAt = DateTimeOffset.UtcNow + Lifetime
        };
        session.Store(upload);
        session.Advanced.GetMetadataFor(upload)["@expires"] = upload.ExpiresAt.UtcDateTime.ToString("o");
        return upload;
    }

    public static ImageUpload Load(IDocumentSession session, string token)
    {
        var upload = session.Load<ImageUpload>(IdPrefix + token);
        return upload?.ExpiresAt > DateTimeOffset.UtcNow ? upload : null;
    }

    /// <summary>MediaService keeps the first image of a given name, so each upload needs its own name.</summary>
    public static string UniqueFileName(string fileName)
    {
        var name = new string(Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').Take(60).ToArray()).Trim('-');
        return $"{name}-{Guid.NewGuid():N}{Path.GetExtension(fileName).ToLowerInvariant()}";
    }

    public static string ContentTypeByName(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        _ => null
    };

    public static string ContentTypeByContent(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47 }))
            return "image/png";
        if (bytes.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }))
            return "image/jpeg";
        if (bytes.StartsWith("GIF8"u8))
            return "image/gif";
        if (bytes.Length > 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8))
            return "image/webp";
        return null;
    }
}
