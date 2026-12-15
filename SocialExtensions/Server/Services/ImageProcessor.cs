using ImageMagick;
using Microsoft.Extensions.Options;

namespace SocialExtensions.Server.Services;

public sealed record ProcessedImage(string Ext, string ContentType, int Width, int Height, int Frames, byte[] Data);

public enum ImageError { None, Empty, TooLarge, UnsupportedFormat, TooManyPixels, Corrupt, TooLargeAfterProcessing, Busy }

/// <summary>
/// Validates and re-encodes uploads. Re-encoding strips every bit of metadata (EXIF GPS, comments, colour
/// profiles) and means clients only ever decode files produced by this server.
/// </summary>
public sealed class ImageProcessor
{
    private readonly SxOptions _o;
    // Decoding is the expensive part (CPU + up to hundreds of MB); only a couple at a time.
    private static readonly SemaphoreSlim Decoders = new(2, 2);

    static ImageProcessor()
    {
        // Hard backstops inside ImageMagick in case a header lies about its size.
        ResourceLimits.Width = 8192;
        ResourceLimits.Height = 8192;
        ResourceLimits.Area = 16_000_000;           // pixels per frame
        ResourceLimits.Memory = 512UL * 1024 * 1024;
        ResourceLimits.ListLength = 1000;           // frames
        ResourceLimits.Time = 30;                   // seconds per operation
    }

    public ImageProcessor(IOptions<SxOptions> o) => _o = o.Value;

    public static MagickFormat? Sniff(ReadOnlySpan<byte> d)
    {
        if (d.Length >= 8 && d[0] == 0x89 && d[1] == 0x50 && d[2] == 0x4E && d[3] == 0x47
            && d[4] == 0x0D && d[5] == 0x0A && d[6] == 0x1A && d[7] == 0x0A) return MagickFormat.Png;
        if (d.Length >= 3 && d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF) return MagickFormat.Jpeg;
        return null;
    }

    public (ProcessedImage? Image, ImageError Error) Process(byte[] input)
    {
        if (!Decoders.Wait(TimeSpan.FromSeconds(30))) return (null, ImageError.Busy);
        try { return ProcessCore(input); }
        finally { Decoders.Release(); }
    }

    private (ProcessedImage? Image, ImageError Error) ProcessCore(byte[] input)
    {
        if (input.Length == 0) return (null, ImageError.Empty);
        if (input.Length > _o.MaxUploadBytes) return (null, ImageError.TooLarge);

        var format = Sniff(input);
        if (format == null) return (null, ImageError.UnsupportedFormat);

        // Force the decoder from the sniffed magic bytes so ImageMagick never guesses (no SVG/MVG/etc).
        var settings = new MagickReadSettings { Format = format.Value };

        try
        {
            // 1. Header-only pass: reject oversize images before decoding any pixels.
            using (var ping = new MagickImageCollection())
            {
                ping.Ping(input, settings);
                if (ping.Count == 0) return (null, ImageError.Corrupt);
                long total = 0;
                foreach (var f in ping)
                {
                    long w = Math.Max(f.Width, f.Page.Width), h = Math.Max(f.Height, f.Page.Height);
                    if (w > _o.MaxImageWidth || h > _o.MaxImageHeight) return (null, ImageError.TooManyPixels);
                    total += (long)f.Width * f.Height;
                }
                if (total > _o.MaxTotalPixels) return (null, ImageError.TooManyPixels);
            }

            // 2. Full decode, strip, re-encode.
            using var coll = new MagickImageCollection(input, settings);
            if (coll.Count == 0) return (null, ImageError.Corrupt);

            byte[] output;
            string ext, contentType;
            int width, height, frames;
            using var ms = new MemoryStream();

            // Still images only (GIF was dropped: ChilloutVR's menu can't show animated GIFs as banners).
            // Anything beyond the first frame (e.g. APNG frames) is dropped.
            var img = coll[0];
            img.AutoOrient(); // apply EXIF rotation before Strip() throws the EXIF away
            img.Strip();
            width = (int)img.Width;
            height = (int)img.Height;
            frames = 1;
            if (format == MagickFormat.Jpeg)
            {
                img.Quality = 90;
                img.Write(ms, MagickFormat.Jpeg);
                ext = "jpg";
                contentType = "image/jpeg";
            }
            else
            {
                img.Write(ms, MagickFormat.Png);
                ext = "png";
                contentType = "image/png";
            }

            output = ms.ToArray();
            if (output.Length > _o.MaxStoredBytes) return (null, ImageError.TooLargeAfterProcessing);
            // Belt and braces: the output must still be the format we claim.
            if (Sniff(output) != format) return (null, ImageError.Corrupt);
            return (new ProcessedImage(ext, contentType, width, height, frames, output), ImageError.None);
        }
        catch (MagickException)
        {
            return (null, ImageError.Corrupt);
        }
    }
}
