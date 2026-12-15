namespace PerrScale.Desktop.Capture;

public readonly record struct Area(int X, int Y, int Width, int Height);

/// <summary>Dernière image connue de l'écran (BGRA), conservée en mémoire épinglée pour l'encodage.</summary>
public sealed unsafe class FrameBuffer
{
    private readonly byte[] _pixels;

    public FrameBuffer(int width, int height)
    {
        (Width, Height, Stride) = (width, height, width * 4);
        _pixels = GC.AllocateArray<byte>(checked(Stride * height), pinned: true);
        Data = (byte*)System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(_pixels, 0);
    }

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public byte* Data { get; }
    public Span<byte> Row(int x, int y, int width) => new(Data + (long)y * Stride + x * 4, width * 4);

    /// <summary>Copie une zone source en ne marquant que les tuiles dont le contenu a réellement changé.</summary>
    public void Update(byte* source, int sourceStride, Area area, TileMap dirty)
    {
        const int t = TileMap.TileSize;
        int right = Math.Min(Width, area.X + area.Width), bottom = Math.Min(Height, area.Y + area.Height);
        for (var ty = Math.Max(0, area.Y) / t; ty * t < bottom; ty++)
        for (var tx = Math.Max(0, area.X) / t; tx * t < right; tx++)
        {
            // Bornée à la zone : en dehors, la source n'est pas à jour.
            int x0 = Math.Max(tx * t, area.X), x1 = Math.Min(Math.Min((tx + 1) * t, Width), right);
            int y0 = Math.Max(ty * t, area.Y), y1 = Math.Min(Math.Min((ty + 1) * t, Height), bottom);
            var changed = false;
            for (var y = y0; y < y1; y++)
            {
                var from = new ReadOnlySpan<byte>(source + (long)y * sourceStride + x0 * 4, (x1 - x0) * 4);
                var to = Row(x0, y, x1 - x0);
                if (!changed && from.SequenceEqual(to)) continue;
                changed = true;
                from.CopyTo(to);
            }
            if (changed) dirty[tx, ty] = true;
        }
    }
}

/// <summary>Grille de tuiles de 64×64 pixels indiquant ce qui reste à envoyer.</summary>
public sealed class TileMap(int width, int height)
{
    public const int TileSize = 64;
    private readonly bool[] _tiles = new bool[((width + TileSize - 1) / TileSize) * ((height + TileSize - 1) / TileSize)];

    public int Columns { get; } = (width + TileSize - 1) / TileSize;
    public int Rows { get; } = (height + TileSize - 1) / TileSize;
    public bool this[int x, int y] { get => _tiles[y * Columns + x]; set => _tiles[y * Columns + x] = value; }
    public bool Any => Array.IndexOf(_tiles, true) >= 0;
    public int Count => _tiles.Count(t => t);
    public void Clear() => Array.Clear(_tiles);
    public void MarkAll() => Array.Fill(_tiles, true);

    /// <summary>Regroupe les tuiles voisines en rectangles (au plus 8×4 tuiles, pour paralléliser l'encodage).</summary>
    public List<Area> ToAreas()
    {
        const int maxColumns = 8, maxRows = 4;
        var remaining = (bool[])_tiles.Clone();
        var result = new List<Area>();
        for (var y = 0; y < Rows; y++)
        for (var x = 0; x < Columns; x++)
        {
            if (!remaining[y * Columns + x]) continue;
            var w = 1;
            while (w < maxColumns && x + w < Columns && remaining[y * Columns + x + w]) w++;
            var h = 1;
            while (h < maxRows && y + h < Rows && remaining.AsSpan((y + h) * Columns + x, w).IndexOf(false) < 0) h++;
            for (var r = 0; r < h; r++) remaining.AsSpan((y + r) * Columns + x, w).Clear();
            var px = x * TileSize;
            var py = y * TileSize;
            result.Add(new Area(px, py, Math.Min(w * TileSize, width - px), Math.Min(h * TileSize, height - py)));
        }
        return result;
    }
}
