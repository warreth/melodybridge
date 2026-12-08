using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace MelodyBridge.Infrastructure.Files;

/// <summary>
/// One normalized cover image or the reason the input is not usable. The
/// caller keeps the old cover when Error is set.
/// </summary>
public sealed record CoverNormalizeResult(byte[]? Bytes, string? Error)
{
    public bool Ok => Bytes is { Length: > 0 } && Error is null;
}

/// <summary>
/// The one place that turns a source or uploaded image into the stored
/// cover: 1200 x 1200 JPEG, quality 90, sRGB pixels, no metadata. The
/// decoder is restricted to the three formats the UI accepts, so a file
/// with an image extension but another payload is refused.
/// </summary>
public static class CoverImageNormalizer
{
    public const int OutputSize = 1200;
    public const int MinimumInputSize = 300;
    public const int MinimumSourceInputSize = 100;
    public const int MaximumInputBytes = 8_000_000;
    public const int JpegQuality = 90;

    public static async Task<CoverNormalizeResult> NormalizeAsync(
        Stream input, CancellationToken ct = default, int minimumInputSize = MinimumInputSize)
    {
        if (input is null) return new CoverNormalizeResult(null, "Choose an image file.");
        try
        {
            using var buffer = new MemoryStream();
            await input.CopyToAsync(buffer, ct);
            if (buffer.Length == 0)
                return new CoverNormalizeResult(null, "That file is empty.");
            if (buffer.Length > MaximumInputBytes)
                return new CoverNormalizeResult(null, "Choose an image of 8 MB or less.");

            buffer.Position = 0;
            IImageFormat? format;
            try
            {
                format = await Image.DetectFormatAsync(buffer, ct);
            }
            catch (Exception)
            {
                return NotAnImage();
            }
            var name = format?.Name;
            if (!string.Equals(name, "JPEG", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(name, "PNG", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(name, "WEBP", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(name, "GIF", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(name, "BMP", StringComparison.OrdinalIgnoreCase))
            {
                return NotAnImage();
            }

            buffer.Position = 0;
            var info = await Image.IdentifyAsync(buffer, ct);
            if (info.Width > 10_000 || info.Height > 10_000
                || (long)info.Width * info.Height > 40_000_000)
            {
                return new CoverNormalizeResult(
                    null, "Choose an image of at most 10000 x 10000 pixels.");
            }

            buffer.Position = 0;
            using var image = await Image.LoadAsync<Rgba32>(buffer, ct);
            if (image.Width < minimumInputSize || image.Height < minimumInputSize)
                return new CoverNormalizeResult(
                    null, $"Choose an image of at least {minimumInputSize} x {minimumInputSize}.");

            image.Mutate(context => context
                .AutoOrient()
                .Resize(new ResizeOptions
                {
                    Size = new Size(OutputSize, OutputSize),
                    Mode = ResizeMode.Crop,
                    Position = AnchorPositionMode.Center,
                    Sampler = KnownResamplers.Lanczos3,
                }));

            // The pixels are written without an embedded profile, which is
            // the sRGB baseline every browser and Jellyfin expect. Clearing
            // the profiles also strips camera and software metadata.
            image.Metadata.ExifProfile = null;
            image.Metadata.IccProfile = null;
            image.Metadata.XmpProfile = null;
            image.Metadata.IptcProfile = null;

            using var output = new MemoryStream();
            await image.SaveAsJpegAsync(output, new JpegEncoder
            {
                Quality = JpegQuality,
            }, ct);
            return new CoverNormalizeResult(output.ToArray(), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return NotAnImage();
        }
    }

    private static CoverNormalizeResult NotAnImage()
        => new(null, "That file is not a JPG, PNG or WebP image.");
}
