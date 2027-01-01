using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.UnitTests.Branding;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>WAS-427: what the server takes as a product photo, from the bytes alone, and what it leaves out of it.</summary>
public sealed class ProductPhotoRulesTests
{
    /// <summary>Byte for byte the same file as one that never had the place in it.</summary>
    [Theory]
    [InlineData(0xC0)]
    [InlineData(0xC2)]
    public void EverythingButThePicture_IsLeftOut(byte frame)
    {
        var photo = ProductPhotoTestKit.Jpeg(900, 700, frame: frame);
        Assert.True(ProductPhotoTestKit.NamesThePlace(photo));

        var clean = ProductPhotoImage.Clean(photo)!;

        Assert.Equal((900, 700), (clean.Width, clean.Height));
        Assert.Equal(ProductPhotoTestKit.Jpeg(900, 700, withPlace: false, frame: frame), clean.Content);
        Assert.Equal(clean.Content, ProductPhotoImage.Clean(clean.Content)!.Content);
    }

    /// <summary>The two headers that stay have a fixed length. A longer one, such as JFIF with a preview of the photo, goes.</summary>
    [Fact]
    public void AHeaderWithMoreInIt_IsLeftOut()
    {
        var plain = ProductPhotoTestKit.Jpeg(600, 600, withPlace: false);
        const int header = 2 + 2 + 16;
        byte[] withPreview = [0xFF, 0xD8, 0xFF, 0xE0, 0, 16 + 3, .. plain[6..header], 9, 9, 9, .. plain[header..]];
        byte[] withAdobe = [.. plain[..header], 0xFF, 0xEE, 0, 14, .. "Adobe"u8, 0, 100, 0, 0, 0, 0, 1, .. plain[header..]];

        Assert.Equal([0xFF, 0xD8, .. plain[header..]], ProductPhotoImage.Clean(withPreview)!.Content);
        Assert.Equal(withAdobe, ProductPhotoImage.Clean(withAdobe)!.Content);
    }

    [Fact]
    public void WhatIsNoCompleteJpegPhoto_IsRefused()
    {
        var photo = ProductPhotoTestKit.Jpeg(600, 600);
        var scan = photo.AsSpan().IndexOf<byte>([0xFF, 0xDA]);
        byte[] manyScans = [.. photo[..scan], .. Enumerable.Repeat(photo[scan..^(2 + ProductPhotoTestKit.Place.Length)], 21).SelectMany(s => s), 0xFF, 0xD9];

        Assert.Null(ProductPhotoImage.Clean([]));
        Assert.Null(ProductPhotoImage.Clean(TestImages.Png(600, 600)));
        Assert.Null(ProductPhotoImage.Clean(TestImages.WebP("VP8 ", 600, 600)));
        Assert.Null(ProductPhotoImage.Clean("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"u8));
        Assert.Null(ProductPhotoImage.Clean([0xFF, 0xD8, .. "<html><script>alert(1)</script></html>"u8]));
        // Cut off anywhere, it is no whole photo.
        for (var length = 0; length < photo.Length - ProductPhotoTestKit.Place.Length; length++)
            Assert.Null(ProductPhotoImage.Clean(photo.AsSpan(0, length)));
        Assert.Null(ProductPhotoImage.Clean(ProductPhotoTestKit.Jpeg(0, 600)));
        // Lossless and arithmetic frames, which no browser draws.
        Assert.Null(ProductPhotoImage.Clean(ProductPhotoTestKit.Jpeg(600, 600, frame: 0xC3)));
        Assert.Null(ProductPhotoImage.Clean(ProductPhotoTestKit.Jpeg(600, 600, frame: 0xC9)));
        Assert.Null(ProductPhotoImage.Clean(manyScans));
    }

    [Fact]
    public void APhoto_MustHaveTheSizesTheBrowserGivesIt()
    {
        var photo = ProductPhotoTestKit.Photo();
        static byte[] Jpeg(int width, int height) => ProductPhotoTestKit.Jpeg(width, height);
        static byte[] Filled(byte[] jpeg, int bytes) => [.. jpeg, .. new byte[bytes - jpeg.Length]];

        Assert.Null(ProductPhotoRules.Check(photo, out var pictures));
        Assert.Equal([(512, 512), (1024, 1024), (1600, 1200)], pictures.Select(p => (p.Width, p.Height)));
        Assert.Null(ProductPhotoRules.Check(photo with { Source = Jpeg(500, 1600) }, out _));
        Assert.Null(ProductPhotoRules.Check(photo with { Small = Filled(photo.Small, ProductPhotoRules.SmallBytes) }, out _));

        ProductPhotoInput[] wrongSizes =
        [
            photo with { Small = Jpeg(1024, 1024) },
            photo with { Large = Jpeg(1024, 1023) },
            photo with { Source = Jpeg(1601, 1200) },
            photo with { Source = Jpeg(1600, 499) },
            photo with { Small = Filled(photo.Small, ProductPhotoRules.SmallBytes + 1) },
            photo with { Large = Filled(photo.Large, ProductPhotoRules.LargeBytes + 1) },
            photo with { Source = Filled(photo.Source, ProductPhotoRules.SourceBytes + 1) },
            photo with { Crop = photo.Crop with { CenterX = -1 } },
            photo with { Crop = photo.Crop with { CenterY = 10_001 } },
            photo with { Crop = photo.Crop with { Zoom = 99 } },
            photo with { Crop = photo.Crop with { Zoom = 301 } }
        ];
        Assert.All(wrongSizes, wrong => Assert.Equal(ProductPhotoProblem.WrongSize, ProductPhotoRules.Check(wrong, out _)));
        Assert.All([photo with { Small = [] }, photo with { Large = [1, 2, 3] }, photo with { Source = TestImages.Png(600, 600) }],
            wrong => Assert.Equal(ProductPhotoProblem.NotAPhoto, ProductPhotoRules.Check(wrong, out _)));
    }
}
