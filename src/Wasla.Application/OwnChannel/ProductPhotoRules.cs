using Wasla.Application.Abstractions.OwnChannel;

namespace Wasla.Application.OwnChannel;

/// <summary>
/// The sizes and limits of a product photo (WAS-427). The product form hands them to its script, and the server holds every
/// photo to them.
/// </summary>
public static class ProductPhotoRules
{
    /// <summary>A menu row shows the circle 168 px wide; three times that for the sharpest phones.</summary>
    public const int SmallSide = 512;

    /// <summary>The product window is as wide as a phone.</summary>
    public const int LargeSide = 1024;

    /// <summary>The longer side of the whole photo that is kept to choose another square later.</summary>
    public const int SourceSide = 1600;

    /// <summary>The shorter side of the whole photo; below it the circle would be blurred.</summary>
    public const int SourceMinSide = 500;

    public const int MinZoom = 100;
    public const int MaxZoom = 300;

    /// <summary>The unit of the square's middle.</summary>
    public const int Whole = 10_000;

    public const int SmallBytes = 150 * 1024;
    public const int LargeBytes = 500 * 1024;
    public const int SourceBytes = 1024 * 1024;

    /// <summary>The file the browser opens. It never reaches the server; more could be too much for a phone's memory.</summary>
    public const int FileMegabytes = 30;

    /// <summary>
    /// All photos of a restaurant. Its database may hold 10 GB (SQL Server Express), orders included. A photo takes about
    /// half a megabyte.
    /// </summary>
    public const int RestaurantMegabytes = 400;

    public static ProductPhotoProblem? Check(ProductPhotoInput photo, out CleanPhoto[] pictures)
    {
        pictures = [];
        // The bytes first, so that nothing larger is read at all.
        if (photo.Small.Length > SmallBytes || photo.Large.Length > LargeBytes || photo.Source.Length > SourceBytes)
            return ProductPhotoProblem.WrongSize;

        if (ProductPhotoImage.Clean(photo.Small) is not { } small
            || ProductPhotoImage.Clean(photo.Large) is not { } large
            || ProductPhotoImage.Clean(photo.Source) is not { } source)
            return ProductPhotoProblem.NotAPhoto;

        if (small is not { Width: SmallSide, Height: SmallSide }
            || large is not { Width: LargeSide, Height: LargeSide }
            || Math.Max(source.Width, source.Height) > SourceSide
            || Math.Min(source.Width, source.Height) < SourceMinSide
            || photo.Crop is not { CenterX: >= 0 and <= Whole, CenterY: >= 0 and <= Whole, Zoom: >= MinZoom and <= MaxZoom })
            return ProductPhotoProblem.WrongSize;

        pictures = [small, large, source];
        return null;
    }
}
