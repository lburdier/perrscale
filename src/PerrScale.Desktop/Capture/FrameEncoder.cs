using PerrScale.Core.Protocol;
using SkiaSharp;

namespace PerrScale.Desktop.Capture;

/// <param name="Scale">Résolution envoyée, en 64es de la taille réelle (64 = 100 %, 48 = 75 %, 32 = 50 %).</param>
public readonly record struct EncodingLevel(int Quality, int Scale);

/// <summary>Encode les zones modifiées en JPEG (SIMD, plusieurs cœurs) ; les zones unies tiennent en 4 octets.</summary>
public static unsafe class FrameEncoder
{
    /// <summary>Qualité visuellement sans perte, envoyée une fois l'image stabilisée.</summary>
    public static readonly EncodingLevel Refined = new(93, 64);

    public static FrameRect[] Encode(FrameBuffer frame, IReadOnlyList<Area> areas, EncodingLevel level)
    {
        var result = new FrameRect[areas.Count];
        // La moitié des cœurs au plus : la machine contrôlée doit rester réactive.
        Parallel.For(0, areas.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 6) },
            i => result[i] = Encode(frame, areas[i], level));
        return result;
    }

    private static FrameRect Encode(FrameBuffer frame, Area a, EncodingLevel level)
    {
        if (IsSolid(frame, a, out var color)) return new FrameRect(a.X, a.Y, a.Width, a.Height, RectCodec.Solid, color);

        var pixels = (nint)(frame.Data + (long)a.Y * frame.Stride + a.X * 4);
        using var source = new SKPixmap(new SKImageInfo(a.Width, a.Height, SKColorType.Bgra8888, SKAlphaType.Opaque), pixels, frame.Stride);
        var subsampling = level.Quality >= 85 ? SKJpegEncoderDownsample.Downsample444 : SKJpegEncoderDownsample.Downsample420;
        var options = new SKJpegEncoderOptions(level.Quality, subsampling, SKJpegEncoderAlphaOption.Ignore);

        if (level.Scale == 64) return Rect(a, source, options);
        using var scaled = new SKBitmap(new SKImageInfo(Math.Max(1, (a.Width * level.Scale + 63) / 64), Math.Max(1, (a.Height * level.Scale + 63) / 64), SKColorType.Bgra8888, SKAlphaType.Opaque));
        using var target = scaled.PeekPixels();
        source.ScalePixels(target, new SKSamplingOptions(SKFilterMode.Linear));
        return Rect(a, target, options);
    }

    private static FrameRect Rect(Area a, SKPixmap pixmap, SKJpegEncoderOptions options)
    {
        using var data = pixmap.Encode(options) ?? throw new InvalidOperationException("Échec de l'encodage JPEG.");
        return new FrameRect(a.X, a.Y, a.Width, a.Height, RectCodec.Jpeg, data.ToArray());
    }

    private static bool IsSolid(FrameBuffer frame, Area a, out byte[] color)
    {
        var first = *(uint*)(frame.Data + (long)a.Y * frame.Stride + a.X * 4);
        color = [(byte)first, (byte)(first >> 8), (byte)(first >> 16), 255];
        for (var y = a.Y; y < a.Y + a.Height; y++)
        {
            var row = new ReadOnlySpan<uint>(frame.Data + (long)y * frame.Stride + a.X * 4, a.Width);
            if (row.IndexOfAnyExcept(first) >= 0) return false;
        }
        return true;
    }
}

/// <summary>
/// Adapte qualité et résolution au débit réel. Le délai entre l'envoi d'une image et son accusé d'affichage révèle la
/// saturation du lien bien avant une perte de paquets : il monte, on allège ; il redescend, on améliore.
/// </summary>
public sealed class QualityController
{
    private static readonly EncodingLevel[] Ladder =
        [new(85, 64), new(78, 64), new(70, 64), new(60, 64), new(50, 64), new(50, 48), new(40, 48), new(40, 32), new(28, 32)];

    private readonly object _gate = new();
    private readonly Dictionary<uint, long> _inFlight = [];
    private readonly Queue<(long Time, double Delay)> _recent = new();
    private int _level = 2;
    private double _smoothed;
    private long _lastDegrade, _lastImprove;
    private QualityMode _mode;
    private int _frameInterval = 33;

    public void Configure(QualityMode mode, int maxFps)
    {
        lock (_gate)
        {
            _mode = mode;
            _frameInterval = 1000 / Math.Clamp(maxFps, 1, 60);
            _level = Math.Clamp(_level, Best, Worst);
        }
    }

    private int Best => _mode == QualityMode.Fast ? 4 : 0;
    private int Worst => _mode == QualityMode.Sharp ? 2 : Ladder.Length - 1;

    public EncodingLevel Level { get { lock (_gate) return Ladder[_level]; } }
    public int InFlight { get { lock (_gate) return _inFlight.Count; } }

    /// <summary>Faux tant que trop d'images sont en route : en envoyer davantage n'ajouterait que de la latence.</summary>
    public bool CanSend
    {
        get
        {
            lock (_gate)
            {
                var pipeline = 2 + (int)Math.Min(6, BaseDelay / _frameInterval);
                return _inFlight.Count < pipeline;
            }
        }
    }

    private double BaseDelay => _recent.Count == 0 ? 0 : _recent.Min(r => r.Delay);

    public void Sent(uint id, long nowMs) { lock (_gate) _inFlight[id] = nowMs; }

    public void Acked(uint id, long nowMs)
    {
        lock (_gate)
        {
            if (!_inFlight.Remove(id, out var sentAt)) return;
            double delay = nowMs - sentAt;
            _recent.Enqueue((nowMs, delay));
            while (_recent.Count > 1 && _recent.Peek().Time < nowMs - 15_000) _recent.Dequeue();
            _smoothed = _smoothed == 0 ? delay : 0.7 * _smoothed + 0.3 * delay;
            var queueing = _smoothed - BaseDelay;

            if (queueing > 130 && nowMs - _lastDegrade > 250 && _level < Worst)
            {
                _level = Math.Min(Worst, _level + (queueing > 400 ? 2 : 1));
                _lastDegrade = nowMs;
            }
            else if (queueing < 45 && nowMs - _lastDegrade > 2000 && nowMs - _lastImprove > 800 && _level > Best)
            {
                _level--;
                _lastImprove = nowMs;
            }
        }
    }

    public void Reset() { lock (_gate) { _inFlight.Clear(); _recent.Clear(); _smoothed = 0; } }
}
