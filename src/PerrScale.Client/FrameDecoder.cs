using PerrScale.Core.Protocol;
using SkiaSharp;

namespace PerrScale.Client;

/// <summary>Image reconstituée de l'écran distant. À lire sous <see cref="Gate"/>.</summary>
public sealed class RemoteImage(int width, int height, int monitorId) : IDisposable
{
    public readonly object Gate = new();
    public SKBitmap Bitmap { get; } = new(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
    public int Width => width;
    public int Height => height;
    public int MonitorId => monitorId;
    public void Dispose() { lock (Gate) Bitmap.Dispose(); }
}

public sealed class FrameDecoder : IDisposable
{
    public RemoteImage? Image { get; private set; }

    /// <summary>Applique une image reçue et renvoie les zones à redessiner.</summary>
    public unsafe IReadOnlyList<FrameRect> Apply(VideoFrame frame)
    {
        if (Image is null || Image.Width != frame.Width || Image.Height != frame.Height || Image.MonitorId != frame.MonitorId)
        {
            Image = new RemoteImage(frame.Width, frame.Height, frame.MonitorId); // l'ancienne est libérée par l'affichage
            Image.Bitmap.Erase(SKColors.Black);
        }
        var image = Image;
        lock (image.Gate)
        {
            var target = (byte*)image.Bitmap.GetPixels();
            var stride = image.Bitmap.RowBytes;
            Parallel.ForEach(frame.Rects, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8) }, r => Draw(r, target, stride));
        }
        return frame.Rects;
    }

    private static unsafe void Draw(FrameRect r, byte* target, int stride)
    {
        var origin = target + (long)r.Y * stride + r.X * 4;
        if (r.Codec == RectCodec.Solid)
        {
            var color = BitConverter.ToUInt32(r.Data.Span) | 0xFF000000;
            for (var y = 0; y < r.Height; y++) new Span<uint>(origin + (long)y * stride, r.Width).Fill(color);
            return;
        }

        using var data = SKData.CreateCopy(r.Data.Span);
        using var codec = SKCodec.Create(data);
        // Une image annoncée plus grande que sa zone serait une tentative d'épuisement mémoire.
        if (codec is null || codec.Info.Width > r.Width || codec.Info.Height > r.Height) return;
        if (codec.Info.Width == r.Width && codec.Info.Height == r.Height)
        {
            codec.GetPixels(new SKImageInfo(r.Width, r.Height, SKColorType.Bgra8888, SKAlphaType.Opaque), (nint)origin, stride, SKCodecOptions.Default);
            return;
        }
        using var small = new SKBitmap(new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        codec.GetPixels(small.Info, small.GetPixels());
        using var from = small.PeekPixels();
        using var to = new SKPixmap(new SKImageInfo(r.Width, r.Height, SKColorType.Bgra8888, SKAlphaType.Opaque), (nint)origin, stride);
        from.ScalePixels(to, new SKSamplingOptions(SKFilterMode.Linear));
    }

    public void Dispose() => Image?.Dispose();
}
