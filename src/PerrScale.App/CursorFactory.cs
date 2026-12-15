using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32.SafeHandles;
using PerrScale.Core.Protocol;

namespace PerrScale.App;

/// <summary>Transforme la forme du pointeur distant en pointeur Windows local : il suit la main sans attendre le réseau.</summary>
internal static unsafe class CursorFactory
{
    [StructLayout(LayoutKind.Sequential)] private struct IconInfo { public int IsIcon, HotX, HotY; public nint Mask, Color; }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapHeader { public int Size, Width, Height; public short Planes, Bits; public int Compression, ImageSize, X, Y, Used, Important; }

    [DllImport("user32")] private static extern nint CreateIconIndirect(IconInfo* info);
    [DllImport("user32")] private static extern bool DestroyIcon(nint icon);
    [DllImport("gdi32")] private static extern nint CreateDIBSection(nint dc, BitmapHeader* info, uint usage, void** bits, nint section, uint offset);
    [DllImport("gdi32")] private static extern nint CreateBitmap(int width, int height, uint planes, uint bits, void* data);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint handle);

    private sealed class CursorHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public CursorHandle(nint handle) : base(true) => SetHandle(handle);
        protected override bool ReleaseHandle() => DestroyIcon(handle);
    }

    public static Cursor Create(CursorShapeMessage shape)
    {
        if (shape.Width == 0 || shape.Height == 0) return Cursors.None;
        var header = new BitmapHeader { Size = sizeof(BitmapHeader), Width = shape.Width, Height = -shape.Height, Planes = 1, Bits = 32 };
        void* bits;
        var color = CreateDIBSection(0, &header, 0, &bits, 0, 0);
        if (color == 0) return Cursors.Arrow;
        // Windows attend ici des couleurs non prémultipliées.
        var target = (byte*)bits;
        for (var i = 0; i < shape.Pixels.Length; i += 4)
        {
            var a = shape.Pixels[i + 3];
            for (var c = 0; c < 3; c++) target[i + c] = a == 0 ? (byte)0 : (byte)Math.Min(255, shape.Pixels[i + c] * 255 / a);
            target[i + 3] = a;
        }
        var emptyMask = new byte[(shape.Width + 15) / 16 * 2 * shape.Height];
        nint mask;
        fixed (byte* m = emptyMask) mask = CreateBitmap(shape.Width, shape.Height, 1, 1, m);
        var info = new IconInfo { HotX = shape.HotX, HotY = shape.HotY, Mask = mask, Color = color };
        var cursor = CreateIconIndirect(&info);
        DeleteObject(color);
        DeleteObject(mask);
        return cursor == 0 ? Cursors.Arrow : CursorInteropHelper.Create(new CursorHandle(cursor));
    }

    /// <summary>Image du pointeur, dessinée par-dessus l'écran en mode « voir seulement ».</summary>
    public static BitmapSource? Image(CursorShapeMessage shape) => shape.Width == 0 || shape.Height == 0
        ? null
        : BitmapSource.Create(shape.Width, shape.Height, 96, 96, PixelFormats.Pbgra32, null, shape.Pixels, shape.Width * 4);
}
