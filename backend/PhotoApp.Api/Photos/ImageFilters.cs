using ImageMagick;

namespace PhotoApp.Api.Photos;

// One change that is made to an image before it is downloaded.
public interface IImageFilter
{
    void Apply(MagickImage image);
}

// The first step of every filter chain: fits the image inside the requested size.
// It keeps the aspect ratio and never makes the image larger. Without a size it changes nothing.
public class ResizeFilter : IImageFilter
{
    private readonly int? _maxWidth;
    private readonly int? _maxHeight;

    public ResizeFilter(int? maxWidth, int? maxHeight)
    {
        _maxWidth = maxWidth;
        _maxHeight = maxHeight;
    }

    public void Apply(MagickImage image)
    {
        var (width, height) = CalculateSize((int)image.Width, (int)image.Height, _maxWidth, _maxHeight);

        if (width != image.Width || height != image.Height)
        {
            image.Resize(new MagickGeometry((uint)width, (uint)height) { IgnoreAspectRatio = true });
        }
    }

    // One scale is used for both sides, so the aspect ratio stays the same.
    // The scale is never above 1, so the image is never made larger.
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

// Decorator pattern: wraps another filter, runs it first and then adds one more effect.
// Filters can be stacked in any combination, for example new BlurFilter(new SepiaFilter(resize)).
public abstract class ImageFilterDecorator : IImageFilter
{
    private readonly IImageFilter _inner;

    protected ImageFilterDecorator(IImageFilter inner)
    {
        _inner = inner;
    }

    public void Apply(MagickImage image)
    {
        _inner.Apply(image);
        ApplyEffect(image);
    }

    protected abstract void ApplyEffect(MagickImage image);
}

// Brownish old-photo colors, using the standard sepia color matrix (the same values as the CSS sepia() filter).
// Each pixel's new color depends only on its own old color, so the same color always gets the same sepia tone.
// ImageMagick's SepiaTone is not used: it stretches each color channel based on the whole image,
// so the result changed from photo to photo (for example white could become yellow).
public class SepiaFilter : ImageFilterDecorator
{
    private static readonly MagickColorMatrix SepiaMatrix = new(3,
        0.393, 0.769, 0.189,
        0.349, 0.686, 0.168,
        0.272, 0.534, 0.131);

    public SepiaFilter(IImageFilter inner) : base(inner)
    {
    }

    protected override void ApplyEffect(MagickImage image)
    {
        // The matrix works on red, green and blue, so grayscale and CMYK images are converted to sRGB first.
        image.ColorSpace = ColorSpace.sRGB;
        image.ColorMatrix(SepiaMatrix);
    }
}

// A soft Gaussian-style blur. Radius 0 lets ImageMagick pick the radius from the sigma.
// The blur runs after resizing, so it looks the same strength on the downloaded size.
public class BlurFilter : ImageFilterDecorator
{
    public const double Radius = 0;
    public const double Sigma = 3;

    public BlurFilter(IImageFilter inner) : base(inner)
    {
    }

    protected override void ApplyEffect(MagickImage image)
    {
        image.Blur(Radius, Sigma);
    }
}
