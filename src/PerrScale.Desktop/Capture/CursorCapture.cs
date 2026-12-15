using PerrScale.Core.Protocol;

namespace PerrScale.Desktop.Capture;

/// <summary>Suit la forme et la position du pointeur, envoyées séparément de l'image pour rester fluides.</summary>
internal sealed unsafe class CursorCapture
{
    private nint _lastCursor = -1;
    private (int, int) _lastPosition = (int.MinValue, 0);

    public void Reset() { _lastCursor = -1; _lastPosition = (int.MinValue, 0); }

    public (CursorShapeMessage? Shape, (int X, int Y)? Position) Poll()
    {
        var info = new Native.CURSORINFO { Size = sizeof(Native.CURSORINFO) };
        if (!Native.GetCursorInfo(ref info)) return (null, null);

        CursorShapeMessage? shape = null;
        var cursor = (info.Flags & 1) != 0 ? info.Cursor : 0;
        if (cursor != _lastCursor)
        {
            _lastCursor = cursor;
            shape = cursor == 0 ? new CursorShapeMessage(0, 0, 0, 0, []) : Extract(cursor);
        }
        (int, int)? position = null;
        if (_lastPosition != (info.Position.X, info.Position.Y)) position = _lastPosition = (info.Position.X, info.Position.Y);
        return (shape, position);
    }

    /// <summary>
    /// Dessine le pointeur sur fond noir puis sur fond blanc : la différence donne la transparence exacte,
    /// quel que soit son format (couleur, monochrome, avec ou sans canal alpha).
    /// </summary>
    private static CursorShapeMessage? Extract(nint cursor)
    {
        if (!Native.GetIconInfo(cursor, out var icon)) return null;
        int w, h;
        try
        {
            if (Native.GetObjectW(icon.Color != 0 ? icon.Color : icon.Mask, sizeof(Native.BITMAP), out var bitmap) == 0) return null;
            (w, h) = (bitmap.Width, icon.Color != 0 ? bitmap.Height : bitmap.Height / 2);
        }
        finally
        {
            if (icon.Color != 0) Native.DeleteObject(icon.Color);
            if (icon.Mask != 0) Native.DeleteObject(icon.Mask);
        }
        if (w is < 1 or > 256 || h is < 1 or > 256) return null;

        var onBlack = Draw(cursor, w, h, 0x00);
        var onWhite = Draw(cursor, w, h, 0xFF);
        if (onBlack is null || onWhite is null) return null;
        var pixels = new byte[w * h * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            // Pixels « inversés » (curseur texte) : clair sur noir et sombre sur blanc → rendus en noir opaque, lisible partout.
            if (onBlack[i + 1] > onWhite[i + 1]) { pixels[i + 3] = 255; continue; }
            var alpha = 255 - Math.Max(onWhite[i] - onBlack[i], Math.Max(onWhite[i + 1] - onBlack[i + 1], onWhite[i + 2] - onBlack[i + 2]));
            pixels[i + 3] = (byte)Math.Clamp(alpha, 0, 255);
            for (var c = 0; c < 3; c++) pixels[i + c] = Math.Min(onBlack[i + c], pixels[i + 3]);
        }
        return new CursorShapeMessage(w, h, icon.HotX, icon.HotY, pixels);
    }

    private static byte[]? Draw(nint cursor, int w, int h, byte background)
    {
        var dc = Native.CreateCompatibleDC(0);
        var header = new Native.BITMAPINFOHEADER { Size = sizeof(Native.BITMAPINFOHEADER), Width = w, Height = -h, Planes = 1, BitCount = 32 };
        var bitmap = Native.CreateDIBSection(dc, ref header, 0, out var bits, 0, 0);
        if (bitmap == 0) { Native.DeleteDC(dc); return null; }
        var previous = Native.SelectObject(dc, bitmap);
        try
        {
            new Span<byte>(bits, w * h * 4).Fill(background);
            if (!Native.DrawIconEx(dc, 0, 0, cursor, w, h, 0, 0, 3)) return null;
            Native.GdiFlush();
            return new Span<byte>(bits, w * h * 4).ToArray();
        }
        finally
        {
            Native.SelectObject(dc, previous);
            Native.DeleteObject(bitmap);
            Native.DeleteDC(dc);
        }
    }
}
