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

    // Decodes the image, applies the options and writes the encoded result to output. Returns the saved width and height.
    // The result is written at output's current position. Neither stream is disposed here; the caller owns both.
    public async Task<(int Width, int Height)> SaveAsync(Stream input, string inputFormat, Stream output, string outputFormat, int? maxWidth, int? maxHeight)
    {
        try
        {
            using var image = await ReadImageAsync(input, inputFormat);

            // Apply the camera rotation, then remove metadata, which can contain GPS positions.
            image.AutoOrient();
            image.Strip();

            new ResizeFilter(maxWidth, maxHeight).Apply(image);

            PrepareForFormat(image, outputFormat);

            await image.WriteAsync(output, ToMagickFormat(outputFormat));

            return ((int)image.Width, (int)image.Height);
        }
        catch (MagickException)
        {
            throw new InvalidImageException(InvalidImageMessage);
        }
    }

    // Fits the image inside 300 x 300, keeping its aspect ratio. Small images are not enlarged.
    public async Task SaveThumbnailAsync(Stream input, string inputFormat, Stream output)
    {
        await SaveAsync(input, inputFormat, output, ThumbnailFormat, ThumbnailMaxSideLength, ThumbnailMaxSideLength);
    }

    // Makes a changed copy of a stored image for downloading. The stored file is only read, never written.
    // The filter chain decides what changes (resize, sepia, blur). Returns the encoded image bytes.
    public async Task<byte[]> ProcessAsync(Stream input, string inputFormat, string outputFormat, IImageFilter filter)
    {
        try
        {
            using var image = await ReadImageAsync(input, inputFormat);

            filter.Apply(image);
            image.Strip();
            PrepareForFormat(image, outputFormat);

            using var output = new MemoryStream();
            await image.WriteAsync(output, ToMagickFormat(outputFormat));

            return output.ToArray();
        }
        catch (MagickException)
        {
            throw new InvalidImageException(InvalidImageMessage);
        }
    }

    // Reads only the named format. Throws InvalidImageException for damaged images.
    private static async Task<MagickImage> ReadImageAsync(Stream input, string format)
    {
        var image = new MagickImage();

        try
        {
            // A damaged JPG is only reported as a warning, and the library would otherwise accept it.
            var isCorrupted = false;
            image.Warning += (_, warning) => isCorrupted |= warning.Exception is MagickCorruptImageWarningException;

            await image.ReadAsync(input, CreateReadSettings(format));

            if (isCorrupted)
            {
                throw new InvalidImageException(InvalidImageMessage);
            }

            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static void PrepareForFormat(MagickImage image, string outputFormat)
    {
        // JPG and BMP files are saved without transparency, so transparent areas become white.
        if (outputFormat != "PNG")
        {
            image.BackgroundColor = MagickColors.White;
            image.Alpha(AlphaAction.Remove);
        }

        image.Quality = 90;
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
}
