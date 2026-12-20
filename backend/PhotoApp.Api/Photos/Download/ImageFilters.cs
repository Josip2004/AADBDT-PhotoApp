using ImageMagick;

namespace PhotoApp.Api.Photos;

public interface IImageFilter
{
    void Apply(MagickImage image);
}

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
        image.ColorSpace = ColorSpace.sRGB;
        image.ColorMatrix(SepiaMatrix);
    }
}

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
