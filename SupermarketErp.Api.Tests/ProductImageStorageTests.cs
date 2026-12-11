using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using SupermarketErp.Api.Shared;
using SupermarketErp.Api.Features.Inventory;

namespace SupermarketErp.Api.Tests;

/// <summary>Uploads are accepted and served by their real bytes only, as in the Java backend.</summary>
public sealed class ProductImageStorageTests : IDisposable
{
    private static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
    private static readonly byte[] Svg = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>");

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "erp-uploads-" + Guid.NewGuid().ToString("N"));
    private readonly ProductImageStorage _storage;

    public ProductImageStorageTests()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["APP_UPLOAD_DIR"] = _directory })
            .Build();
        _storage = new ProductImageStorage(configuration);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private static FormFile Upload(byte[] content, string name, string contentType) =>
        new(new MemoryStream(content), 0, content.Length, "file", name) { Headers = new HeaderDictionary(), ContentType = contentType };

    [Fact]
    public async Task A_picture_is_stored_under_the_extension_of_its_real_format()
    {
        var url = await _storage.Save(Upload(Png, "photo.html", "image/gif"), CancellationToken.None);

        Assert.StartsWith("/uploads/products/", url);
        Assert.EndsWith(".png", url);
        var served = await _storage.Read(url[(url.LastIndexOf('/') + 1)..], CancellationToken.None);
        Assert.Equal("image/png", served?.ContentType);
    }

    [Fact]
    public async Task Svg_and_other_formats_are_refused()
    {
        var error = await Assert.ThrowsAsync<DomainValidationException>(() =>
            _storage.Save(Upload(Svg, "logo.svg", "image/svg+xml"), CancellationToken.None));
        Assert.Contains("JPEG, PNG, GIF or WebP", error.Message);
    }

    [Fact]
    public async Task The_client_file_name_cannot_leave_the_upload_folder()
    {
        await _storage.Save(Upload(Png, "x.\\..\\..\\evil", "image/png"), CancellationToken.None);

        var stored = Assert.Single(Directory.GetFiles(_directory));
        Assert.EndsWith(".png", stored);
    }

    [Fact]
    public async Task Legacy_files_that_are_not_images_are_not_served()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllBytesAsync(Path.Combine(_directory, "legacy.svg"), Svg);
        await File.WriteAllBytesAsync(Path.Combine(_directory, "legacy.img"), Png);

        Assert.Null(await _storage.Read("legacy.svg", CancellationToken.None));
        Assert.Equal("image/png", (await _storage.Read("legacy.img", CancellationToken.None))?.ContentType);
    }
}
