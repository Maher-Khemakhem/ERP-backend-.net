namespace SupermarketErp.Api.Features.Inventory;

/// <summary>
/// Stores product and family pictures. The format is read from the file's own bytes and decides the stored extension;
/// the file name and content type sent by the browser are ignored, so they cannot choose where or as what a file is
/// saved. SVG is refused because it can carry scripts that would run on this application's origin.
/// </summary>
public sealed class ProductImageStorage(IConfiguration configuration) : IProductImageStorage
{
    public const long MaxImageBytes = 5 * 1024 * 1024;
    private const int SignatureLength = 12;
    private readonly string _directory = Path.GetFullPath(configuration["APP_UPLOAD_DIR"] ?? "uploads/products");

    public async Task<string> Save(IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length == 0) throw new DomainValidationException("An image file is required.");
        if (file.Length > MaxImageBytes) throw new DomainValidationException("Image cannot exceed 5 MB.");

        using var buffer = new MemoryStream((int)file.Length);
        await file.CopyToAsync(buffer, ct);
        var content = buffer.ToArray();
        var type = Detect(content)
            ?? throw new DomainValidationException("Only JPEG, PNG, GIF or WebP images are accepted.");

        var filename = $"{Guid.NewGuid()}.{type.Extension}";
        Directory.CreateDirectory(_directory);
        await using var stream = new FileStream(Path.Combine(_directory, filename), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await stream.WriteAsync(content, ct);
        return "/uploads/products/" + filename;
    }

    /// <summary>Serves a stored picture only when its bytes are an accepted image format, whatever its (older) extension.</summary>
    public async Task<(byte[] Content, string ContentType)?> Read(string filename, CancellationToken ct)
    {
        var safeName = Path.GetFileName(filename);
        if (string.IsNullOrEmpty(safeName) || safeName != filename) return null;
        var fullPath = Path.GetFullPath(Path.Combine(_directory, safeName));
        if (!fullPath.StartsWith(_directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || !File.Exists(fullPath)) return null;
        var content = await File.ReadAllBytesAsync(fullPath, ct);
        var type = Detect(content.AsSpan(0, Math.Min(content.Length, SignatureLength)));
        return type is null ? null : (content, type.MediaType);
    }

    internal sealed record ImageType(string Extension, string MediaType);

    private static readonly ImageType Jpeg = new("jpg", "image/jpeg");
    private static readonly ImageType Png = new("png", "image/png");
    private static readonly ImageType Gif = new("gif", "image/gif");
    private static readonly ImageType Webp = new("webp", "image/webp");

    internal static ImageType? Detect(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) return Jpeg;
        if (header.StartsWith(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A })) return Png;
        if (header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8)) return Gif;
        if (header.StartsWith("RIFF"u8) && header.Length >= 12 && header[8..12].SequenceEqual("WEBP"u8)) return Webp;
        return null;
    }
}
