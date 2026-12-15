using PerrScale.Client;
using PerrScale.Core.Protocol;
using PerrScale.Desktop;
using PerrScale.Desktop.Capture;
using SkiaSharp;
using Xunit.Abstractions;

namespace PerrScale.Tests;

[Trait("Category", "Bureau")]
public unsafe class DesktopTests(ITestOutputHelper output)
{
    private static FrameBuffer Gradient(int w, int h)
    {
        var f = new FrameBuffer(w, h);
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var p = f.Data + y * f.Stride + x * 4;
            (p[0], p[1], p[2], p[3]) = ((byte)(x * 255 / w), (byte)(y * 255 / h), (byte)((x + y) / 4), 255);
        }
        return f;
    }

    [Fact]
    public void Seules_les_tuiles_modifiees_sont_marquees()
    {
        var source = Gradient(300, 200);
        var target = new FrameBuffer(300, 200);
        var map = new TileMap(300, 200);
        target.Update(source.Data, source.Stride, new Area(0, 0, 300, 200), map);
        Assert.Equal(map.Columns * map.Rows, map.Count);
        map.Clear();
        target.Update(source.Data, source.Stride, new Area(0, 0, 300, 200), map);
        Assert.False(map.Any);
        source.Data[150 * source.Stride + 299 * 4] ^= 0xFF;
        target.Update(source.Data, source.Stride, new Area(0, 0, 300, 200), map);
        Assert.Equal(1, map.Count);
        Assert.True(map[4, 2]);
    }

    [Fact]
    public void Les_rectangles_couvrent_exactement_les_tuiles()
    {
        var random = new Random(3);
        for (var round = 0; round < 50; round++)
        {
            int w = random.Next(1, 1500), h = random.Next(1, 900);
            var map = new TileMap(w, h);
            for (var y = 0; y < map.Rows; y++) for (var x = 0; x < map.Columns; x++) map[x, y] = random.Next(3) > 0;
            var covered = new int[map.Columns, map.Rows];
            foreach (var a in map.ToAreas())
            {
                Assert.True(a.X + a.Width <= w && a.Y + a.Height <= h && a.Width > 0 && a.Height > 0);
                for (var y = a.Y / 64; y * 64 < a.Y + a.Height; y++) for (var x = a.X / 64; x * 64 < a.X + a.Width; x++) covered[x, y]++;
            }
            for (var y = 0; y < map.Rows; y++) for (var x = 0; x < map.Columns; x++) Assert.Equal(map[x, y] ? 1 : 0, covered[x, y]);
        }
    }

    [Theory]
    [InlineData(93, 64, 6)]
    [InlineData(60, 48, 14)]
    [InlineData(28, 32, 25)]
    public void Image_encodee_puis_decodee_reste_fidele(int quality, int scale, int tolerance)
    {
        var frame = Gradient(1000, 700);
        var map = new TileMap(1000, 700);
        map.MarkAll();
        var rects = FrameEncoder.Encode(frame, map.ToAreas(), new EncodingLevel(quality, scale));
        var bytes = new VideoFrame(1, 0, 1000, 700, rects).Write();
        using var decoder = new FrameDecoder();
        decoder.Apply(VideoFrame.Read(bytes));
        double error = 0;
        var pixels = (byte*)decoder.Image!.Bitmap.GetPixels();
        for (var i = 0; i < 1000 * 700 * 4; i++) error += Math.Abs(pixels[i] - frame.Data[i]);
        error /= 1000 * 700 * 3;
        output.WriteLine($"q{quality} échelle {scale}/64 : {bytes.Length / 1024} Kio, écart moyen {error:F2}");
        Assert.True(error < tolerance, $"écart {error}");
    }

    [Fact]
    public void Zone_unie_tient_en_quelques_octets()
    {
        var frame = new FrameBuffer(512, 256);
        new Span<uint>(frame.Data, 512 * 256).Fill(0xFF3366CC);
        var rect = FrameEncoder.Encode(frame, [new Area(0, 0, 512, 256)], new EncodingLevel(60, 64)).Single();
        Assert.Equal(RectCodec.Solid, rect.Codec);
        using var decoder = new FrameDecoder();
        decoder.Apply(new VideoFrame(1, 0, 512, 256, [rect]));
        Assert.Equal(new SKColor(0x33, 0x66, 0xCC), decoder.Image!.Bitmap.GetPixel(400, 200));
    }

    [Fact]
    public void Image_malformee_rejetee()
    {
        var valid = new VideoFrame(1, 0, 100, 100, [new FrameRect(0, 0, 10, 10, RectCodec.Solid, new byte[4])]).Write();
        Assert.Single(VideoFrame.Read(valid).Rects);
        Assert.Throws<InvalidDataException>(() => VideoFrame.Read(valid.AsMemory(0, valid.Length - 1)));
        var outside = new VideoFrame(1, 0, 100, 100, [new FrameRect(95, 0, 10, 10, RectCodec.Solid, new byte[4])]).Write();
        Assert.Throws<InvalidDataException>(() => VideoFrame.Read(outside));
        var huge = new VideoFrame(1, 0, 30000, 30000, []).Write();
        Assert.Throws<InvalidDataException>(() => VideoFrame.Read(huge));
        // JPEG annoncé comme 10×10 mais contenant une image de 500×500 : ignoré sans débordement.
        using var bitmap = new SKBitmap(500, 500);
        using var jpeg = bitmap.Encode(SKEncodedImageFormat.Jpeg, 50);
        using var decoder = new FrameDecoder();
        decoder.Apply(new VideoFrame(1, 0, 100, 100, [new FrameRect(90, 90, 10, 10, RectCodec.Jpeg, jpeg.ToArray())]));
    }

    [Fact]
    public void Qualite_baisse_si_le_lien_sature_puis_remonte()
    {
        var q = new QualityController();
        q.Configure(QualityMode.Auto, 30);
        long now = 0;
        uint id = 0;
        void Frames(int count, int delay) { for (var i = 0; i < count; i++) { q.Sent(++id, now); q.Acked(id, now + delay); now += 33; } }
        Frames(30, 40);
        var initial = q.Level;
        Frames(90, 600);
        var degraded = q.Level;
        Assert.True(degraded.Quality < initial.Quality);
        Assert.True(degraded.Scale < 64);
        Frames(600, 40);
        Assert.True(q.Level.Quality >= initial.Quality);
        Assert.Equal(64, q.Level.Scale);
    }

    [Fact]
    public void Mode_net_ne_descend_pas_sous_le_plancher()
    {
        var q = new QualityController();
        q.Configure(QualityMode.Sharp, 30);
        for (uint i = 1; i < 300; i++) { q.Sent(i, i * 33); q.Acked(i, i * 33 + (i < 10 ? 20 : 2000)); }
        Assert.True(q.Level is { Quality: >= 70, Scale: 64 });
    }

    [Fact]
    public void Envoi_suspendu_tant_que_les_images_ne_sont_pas_affichees()
    {
        var q = new QualityController();
        var sent = 0;
        while (q.CanSend && sent < 100) q.Sent((uint)++sent, 0);
        Assert.InRange(sent, 1, 8);
        q.Acked(1, 30);
        Assert.True(q.CanSend);
    }

    [Fact]
    public void Messages_souris_clavier_presse_papiers_aller_retour()
    {
        var m = new MouseMessage(MouseKind.Wheel, MouseButtonId.X2, true, 65535, 12, -120);
        Assert.Equal(m, MouseMessage.Read(m.Write()));
        var k = new KeyMessage(0x1D, 0xA3, true, true);
        Assert.Equal(k, KeyMessage.Read(k.Write()));
        Assert.Equal("héhé 🎉", ClipboardContent.Read(ClipboardContent.FromText("héhé 🎉").Write()).Text);
        Assert.Throws<InvalidDataException>(() => MouseMessage.Read(new byte[3]));
        // « Bombe » de décompression : 40 Mio compressés en quelques Kio.
        Assert.Throws<InvalidDataException>(() => ClipboardContent.Read(new ClipboardContent(ClipboardKind.Image, new byte[40 << 20]).Write()));
    }

    /// <summary>Capture réelle de l'écran de la machine de test (ignorée sans écran, par exemple en intégration continue).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Capture_reelle_de_l_ecran(bool gdi)
    {
        var monitor = Monitors.Enumerate().FirstOrDefault(m => m.Primary);
        if (monitor is null) return;
        using IScreenCapturer capturer = gdi ? new GdiCapturer(monitor) : ScreenCapturer.Create(monitor);
        var map = new TileMap(monitor.Width, monitor.Height);
        for (var i = 0; i < 20 && !map.Any; i++) capturer.Capture(100, map);
        Assert.True(map.Any);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        map.MarkAll();
        var rects = FrameEncoder.Encode(capturer.Frame, map.ToAreas(), new EncodingLevel(70, 64));
        output.WriteLine($"{capturer.Name} {monitor.Width}x{monitor.Height} : image complète encodée en {watch.ElapsedMilliseconds} ms, {rects.Sum(r => r.Data.Length) / 1024} Kio");
    }
}
