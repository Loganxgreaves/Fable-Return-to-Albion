using Godot;

namespace Refii.Models;

/// <summary>
/// Compresses uploaded textures so the GPU reads 4–8× fewer bytes per sample.
///
/// WHY THIS EXISTS: Apple Silicon has no BC support, so every texture in this build reaches the GPU as
/// uncompressed RGBA8 — the pipeline's own log says `0 uncompressed (BC unavailable)`, 4 bytes per pixel
/// where a Windows build spends 0.5. The device is fill/bandwidth-bound (50% render scale: 60–79% GPU
/// utilisation; 100%: 95–98% and dropping frames), and bytes per sample is the factor that a renderer
/// reads most, so this is the largest single lever available on this platform.
///
/// ETC2 is the format: Apple GPUs support it, it costs 4 bits/pixel (RGB8) or 8 (RGBA8) — the BC1/BC3
/// rates — and Godot can encode it itself (<see cref="Image.Compress"/>), so this needs no new dependency.
/// </summary>
public static partial class Engine_TexCompression
{
    /// <summary>How textures are compressed, from <c>REFII_TEX_COMPRESS</c>: <c>astc</c> (default when
    /// on — 8 bits/pixel, the best quality Apple's GPUs take natively), <c>etc2</c>, or <c>off</c>.</summary>
    private static readonly string Mode =
        (System.Environment.GetEnvironmentVariable("REFII_TEX_COMPRESS") ?? "off").Trim().ToLowerInvariant();

    private static int _compressed;
    private static int _failed;
    private static readonly System.Collections.Generic.Dictionary<string, int> Rejected = new();
    private static long _bytesIn;
    private static long _bytesOut;

    /// <summary>Whether the compressed path is on at all.</summary>
    public static bool Enabled => Mode is "astc" or "etc2";

    /// <summary>Whether this image is a candidate: uncompressed, square-or-not, and not a tiny glyph.</summary>
    private static bool Wants(Image image, bool world)
    {
        // WORLD TEXTURES ONLY. Menus, glyph pages and loading screens go through paths that widen or
        // re-read their images (they legitimately convert to Rgba8 later), and compressing those broke
        // the front end outright: the main menu never became pressable. World geometry is also where
        // the bandwidth is — a menu frame is a few small images, a region is 1,000 textures and 200 MB.
        if (!Enabled || image is null || image.IsEmpty())
        {
            return false;
        }

        if (!world)
        {
            Note("not-world");
            return false;
        }

        // Already-compressed formats pass through untouched; 8-bit unorm formats are taken and
        // widened, since the BC decode produces Rgb8 for opaque BC1 art and that is most of the
        // library. Anything else (HDR, float, index) is left alone.
        // ALREADY COMPRESSED IS THE BIGGEST CASE, not a reason to skip: the game's art arrives as
        // DXT1/DXT5/RGTC (1,089 of them in one region), Apple cannot sample BC, so those are
        // decompressed to RGBA8 at upload — 4 bytes a sample for art that shipped at 0.5. They are
        // transcoded here instead: decompress, then ASTC.
        if (image.IsCompressed() && image.GetWidth() >= 32 && image.GetHeight() >= 32)
        {
            Note("transcode:" + image.GetFormat());
            return true;
        }

        Image.Format format = image.GetFormat();
        if (!image.IsCompressed() && format != Image.Format.Rgba8 && format != Image.Format.Rgb8)
        {
            Note("format:" + format);
            return false;
        }

        // Small images (glyph atlases, 4×4 whites) gain nothing and cost a block per row of waste.
        if (image.GetWidth() < 32 || image.GetHeight() < 32)
        {
            Note("small");
            return false;
        }

        return true;
    }

    /// <summary>
    /// The image in a compressed format, or null when it should be uploaded as it is. The returned image
    /// is private to the caller; the source is never modified.
    /// </summary>
    /// <summary>Counts a refusal by reason, so the log says why nothing compressed.</summary>
    private static void Note(string reason)
    {
        lock (Rejected)
        {
            Rejected[reason] = Rejected.TryGetValue(reason, out int n) ? n + 1 : 1;
        }
    }

    public static Image? TryCompress(Image image, bool world)
    {
        if (!Wants(image, world))
        {
            return null;
        }

        long before = image.GetDataSize();
        Image copy = (Image)image.Duplicate();
        try
        {
            if (copy.IsCompressed())
            {
                Error opened = copy.Decompress();
                if (opened != Error.Ok)
                {
                    _failed++;
                    Note("decompress-failed:" + image.GetFormat());
                    copy.Dispose();
                    return null;
                }
            }

            if (copy.GetFormat() != Image.Format.Rgba8)
            {
                // Compress takes Rgba8; widening an 8-bit image is a copy, not a decode.
                copy.Convert(Image.Format.Rgba8);
            }

            // Mipmaps are the source's own: Godot refuses to generate a chain from a compressed image
            // ("Cannot generate mipmaps from compressed image formats"), so an image that has one is
            // handed over as-is and either compresses with its chain or falls back below.
            // Astc is 8 bits/pixel (4× less than RGBA8) and is what Apple GPUs take natively; Etc2 is
            // the fallback if a build's encoder refuses a particular image.
            Image.CompressMode mode = Mode == "etc2" ? Image.CompressMode.Etc2 : Image.CompressMode.Astc;
            Error error = copy.Compress(mode);
            if (error != Error.Ok || !copy.IsCompressed())
            {
                _failed++;
                copy.Dispose();
                return null;
            }

            long after = copy.GetDataSize();
            _compressed++;
            _bytesIn += before;
            _bytesOut += after;
            return copy;
        }
        catch (System.Exception)
        {
            // A texture that will not compress is uploaded as it was; this must never cost a picture.
            _failed++;
            if (GodotObject.IsInstanceValid(copy))
            {
                copy.Dispose();
            }

            return null;
        }
    }

    /// <summary>One line for the texture log, so the effect is visible without a profiler.</summary>
    public static string Describe()
    {
        if (!Enabled)
        {
            return "etc2 off";
        }

        double ratio = _bytesOut > 0 ? (double)_bytesIn / _bytesOut : 0.0;
        string refused;
        lock (Rejected)
        {
            var parts = new System.Collections.Generic.List<string>();
            foreach (var pair in Rejected)
            {
                parts.Add($"{pair.Key}={pair.Value:N0}");
            }
            refused = parts.Count == 0 ? "nothing refused" : "refused " + string.Join(", ", parts);
        }
        return $"{Mode}: {_compressed:N0} compressed, {_failed:N0} left raw, " +
               $"{_bytesIn / (1024.0 * 1024.0):N0} MB -> {_bytesOut / (1024.0 * 1024.0):N0} MB ({ratio:0.0}x); {refused}";
    }
}
