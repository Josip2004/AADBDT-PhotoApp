using ImageMagick;

namespace PhotoApp.Api.Photos;

public class InvalidImageException : Exception
{
    public InvalidImageException(string message) : base(message)
    {
    }
}

public class ImageProcessor
{
    public const int MaxSideLength = 10_000;
    public const long MaxPixels = 50_000_000;
    public const int ThumbnailMaxSideLength = 300;
    public const string ThumbnailFormat = "JPG";

    private const string InvalidImageMessage = "The file is not a valid JPG, PNG or BMP image.";

    private static readonly byte[] JpgSignature = { 0xFF, 0xD8, 0xFF };
    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly byte[] BmpSignature = { 0x42, 0x4D };

    static ImageProcessor()
    {
        // Hard limits inside the image library, so one image cannot use unlimited resources.
        ResourceLimits.Width = MaxSideLength;
        ResourceLimits.Height = MaxSideLength;
        ResourceLimits.Area = (ulong)MaxPixels;
    }

    public static bool IsSupportedFormat(string format)
    {
        return format is "JPG" or "PNG" or "BMP";
    }

    public static string GetMimeType(string format)
    {
        return format switch
        {
            "JPG" => "image/jpeg",
            "PNG" => "image/png",
            _ => "image/bmp"
        };
    }

    // Finds the real format from the file content. The file name and Content-Type are not trusted.
    // Checks the size from the header, so oversized images are rejected before they are decoded.
    public async Task<string> GetFormatAsync(Stream stream)
    {
        var format = await DetectFormatAsync(stream);
        stream.Position = 0;

        try
        {
            var info = new MagickImageInfo(stream, CreateReadSettings(format));

            if (info.Width > MaxSideLength || info.Height > MaxSideLength || (long)info.Width * info.Height > MaxPixels)
            {
                throw new InvalidImageException($"The image is too large. The limit is {MaxSideLength} pixels per side and {MaxPixels / 1_000_000} megapixels.");
            }

            return format;
        }
        catch (MagickException)
        {
            throw new InvalidImageException(InvalidImageMessage);
        }
    }

    // Decodes the image, applies the options and saves the result. Returns the saved width and height.
    public async Task<(int Width, int Height)> SaveAsync(Stream input, string inputFormat, string outputPath, string outputFormat, int? maxWidth, int? maxHeight)
    {
        try
        {
            using var image = new MagickImage();

            // A damaged JPG is only reported as a warning, and the library would otherwise accept it.
            var isCorrupted = false;
            image.Warning += (_, warning) => isCorrupted |= warning.Exception is MagickCorruptImageWarningException;

            await image.ReadAsync(input, CreateReadSettings(inputFormat));

            if (isCorrupted)
            {
                throw new InvalidImageException(InvalidImageMessage);
            }

            // Apply the camera rotation, then remove metadata, which can contain GPS positions.
            image.AutoOrient();
            image.Strip();

            var (width, height) = CalculateSize((int)image.Width, (int)image.Height, maxWidth, maxHeight);

            if (width != image.Width || height != image.Height)
            {
                image.Resize(new MagickGeometry((uint)width, (uint)height) { IgnoreAspectRatio = true });
            }

            // JPG and BMP files are saved without transparency, so transparent areas become white.
            if (outputFormat != "PNG")
            {
                image.BackgroundColor = MagickColors.White;
                image.Alpha(AlphaAction.Remove);
            }

            image.Quality = 90;

            await using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write);
            await image.WriteAsync(output, ToMagickFormat(outputFormat));

            return (width, height);
        }
        catch (MagickException)
        {
            throw new InvalidImageException(InvalidImageMessage);
        }
    }

    // Fits the image inside 300 x 300, keeping its aspect ratio. Small images are not enlarged.
    public async Task SaveThumbnailAsync(Stream input, string inputFormat, string outputPath)
    {
        await SaveAsync(input, inputFormat, outputPath, ThumbnailFormat, ThumbnailMaxSideLength, ThumbnailMaxSideLength);
    }

    private static async Task<string> DetectFormatAsync(Stream stream)
    {
        var header = new byte[PngSignature.Length];
        var length = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false);
        var start = header.AsSpan(0, length);

        if (start.StartsWith(JpgSignature))
        {
            return "JPG";
        }

        if (start.StartsWith(PngSignature))
        {
            return "PNG";
        }

        if (start.StartsWith(BmpSignature))
        {
            return "BMP";
        }

        throw new InvalidImageException(InvalidImageMessage);
    }

    // Naming the format stops the library from guessing it, so it can only use these three decoders.
    private static MagickReadSettings CreateReadSettings(string format)
    {
        return new MagickReadSettings { Format = ToMagickFormat(format) };
    }

    private static MagickFormat ToMagickFormat(string format)
    {
        return format switch
        {
            "JPG" => MagickFormat.Jpeg,
            "PNG" => MagickFormat.Png,
            _ => MagickFormat.Bmp3
        };
    }

    // Keeps the aspect ratio and never makes the image larger.
    private static (int Width, int Height) CalculateSize(int width, int height, int? maxWidth, int? maxHeight)
    {
        var scale = 1.0;

        if (maxWidth is not null)
        {
            scale = Math.Min(scale, (double)maxWidth / width);
        }

        if (maxHeight is not null)
        {
            scale = Math.Min(scale, (double)maxHeight / height);
        }

        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }
}
