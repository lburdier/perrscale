using System.Runtime.InteropServices;
using PerrScale.Core.Protocol;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace PerrScale.Desktop.Capture;

/// <summary>La source de capture n'est plus valable (changement de bureau, de résolution, GPU réinitialisé) : il faut la recréer.</summary>
public sealed class CaptureLostException(string message) : Exception(message);

public interface IScreenCapturer : IDisposable
{
    string Name { get; }
    FrameBuffer Frame { get; }

    /// <summary>Attend au plus <paramref name="timeoutMs"/> une nouvelle image et marque les tuiles modifiées.</summary>
    void Capture(int timeoutMs, TileMap dirty);
}

public static class ScreenCapturer
{
    /// <summary>DXGI (accéléré, inactif quand l'écran est figé) si possible, sinon GDI, qui fonctionne partout.</summary>
    public static IScreenCapturer Create(MonitorInfo monitor)
    {
        if (monitor.Id != Monitors.AllMonitors)
        {
            try { return new DxgiCapturer(monitor); }
            catch (Exception e) when (e is SharpGenException or CaptureLostException or DllNotFoundException) { /* repli */ }
        }
        return new GdiCapturer(monitor);
    }
}

/// <summary>Capture par Desktop Duplication : le GPU signale lui-même les zones modifiées.</summary>
public sealed unsafe class DxgiCapturer : IScreenCapturer
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDXGIOutputDuplication _duplication;
    private readonly ID3D11Texture2D _staging;
    private RawRect[] _dirtyRects = new RawRect[64];
    private OutduplMoveRect[] _moveRects = new OutduplMoveRect[64];
    private bool _first = true;

    public DxgiCapturer(MonitorInfo monitor)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
        using (adapter)
            for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
            using (output)
            {
                if (output.Description.DeviceName != monitor.Name) continue;
                if (output.Description.Rotation is not (ModeRotation.Identity or ModeRotation.Unspecified)) throw new CaptureLostException("Écran pivoté : capture GDI utilisée.");
                D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, [], out _device!, out _context!).CheckError();
                try
                {
                    using var output1 = output.QueryInterface<IDXGIOutput1>();
                    _duplication = output1.DuplicateOutput(_device);
                    var mode = _duplication.Description.ModeDescription;
                    if (mode.Width != monitor.Width || mode.Height != monitor.Height) throw new CaptureLostException("Résolution en cours de changement.");
                    Frame = new FrameBuffer(monitor.Width, monitor.Height);
                    _staging = _device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = mode.Width, Height = mode.Height, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read
                    });
                    return;
                }
                catch
                {
                    _duplication?.Dispose();
                    _context.Dispose();
                    _device.Dispose();
                    throw;
                }
            }
        throw new CaptureLostException("Écran introuvable via DXGI.");
    }

    public string Name => "DXGI";
    public FrameBuffer Frame { get; }

    public void Capture(int timeoutMs, TileMap dirty)
    {
        var result = _duplication.AcquireNextFrame((uint)timeoutMs, out var info, out var resource);
        if (result == Vortice.DXGI.ResultCode.WaitTimeout) return;
        if (result.Failure) throw new CaptureLostException($"Duplication perdue ({result.Code:X8}).");
        try
        {
            if (info.LastPresentTime == 0 && !_first) return; // seul le pointeur a bougé
            using var texture = resource.QueryInterface<ID3D11Texture2D>();
            var areas = _first ? [new Area(0, 0, Frame.Width, Frame.Height)] : ChangedAreas(info);
            _first = false;
            foreach (var r in areas)
                _context.CopySubresourceRegion(_staging, 0, (uint)r.X, (uint)r.Y, 0, texture, 0, new Vortice.Mathematics.Box(r.X, r.Y, 0, r.X + r.Width, r.Y + r.Height, 1));
            var map = _context.Map(_staging, 0, MapMode.Read);
            try { foreach (var r in areas) Frame.Update((byte*)map.DataPointer, (int)map.RowPitch, r, dirty); }
            finally { _context.Unmap(_staging, 0); }
        }
        catch (SharpGenException e) { throw new CaptureLostException(e.Message); }
        finally
        {
            resource?.Dispose();
            _duplication.ReleaseFrame();
        }
    }

    private List<Area> ChangedAreas(OutduplFrameInfo info)
    {
        var full = new List<Area> { new(0, 0, Frame.Width, Frame.Height) };
        if (info.TotalMetadataBufferSize == 0) return full;
        var areas = new List<Area>();

        var moveSize = (uint)sizeof(OutduplMoveRect);
        if (_moveRects.Length * moveSize < info.TotalMetadataBufferSize) _moveRects = new OutduplMoveRect[info.TotalMetadataBufferSize / moveSize + 1];
        if (_duplication.GetFrameMoveRects((uint)_moveRects.Length * moveSize, _moveRects, out var used).Failure) return full;
        foreach (var m in _moveRects.AsSpan(0, (int)(used / moveSize))) Add(m.DestinationRect);

        var rectSize = (uint)sizeof(RawRect);
        if (_dirtyRects.Length * rectSize < info.TotalMetadataBufferSize) _dirtyRects = new RawRect[info.TotalMetadataBufferSize / rectSize + 1];
        if (_duplication.GetFrameDirtyRects((uint)_dirtyRects.Length * rectSize, _dirtyRects, out used).Failure) return full;
        foreach (var r in _dirtyRects.AsSpan(0, (int)(used / rectSize))) Add(r);

        return areas.Count > 64 || areas.Sum(a => (long)a.Width * a.Height) > (long)Frame.Width * Frame.Height ? full : areas;

        void Add(RawRect r)
        {
            int x = Math.Max(0, r.Left), y = Math.Max(0, r.Top);
            int w = Math.Min(Frame.Width, r.Right) - x, h = Math.Min(Frame.Height, r.Bottom) - y;
            if (w > 0 && h > 0) areas.Add(new Area(x, y, w, h));
        }
    }

    public void Dispose()
    {
        _staging.Dispose();
        _duplication.Dispose();
        _context.Dispose();
        _device.Dispose();
    }
}

/// <summary>Capture GDI : relit tout l'écran et compare. Utilisée pour « tous les écrans », les écrans pivotés et sans GPU.</summary>
public sealed unsafe class GdiCapturer : IScreenCapturer
{
    private readonly MonitorInfo _monitor;
    private readonly nint _dc, _bitmap, _previous;
    private readonly byte* _bits;
    private int _idle;

    public GdiCapturer(MonitorInfo monitor)
    {
        _monitor = monitor;
        Frame = new FrameBuffer(monitor.Width, monitor.Height);
        var screen = Native.GetDC(0);
        try
        {
            _dc = Native.CreateCompatibleDC(screen);
            var header = new Native.BITMAPINFOHEADER { Size = sizeof(Native.BITMAPINFOHEADER), Width = monitor.Width, Height = -monitor.Height, Planes = 1, BitCount = 32 };
            _bitmap = Native.CreateDIBSection(screen, ref header, 0, out _bits, 0, 0);
            if (_bitmap == 0) throw new CaptureLostException("Mémoire graphique insuffisante.");
            _previous = Native.SelectObject(_dc, _bitmap);
        }
        finally { Native.ReleaseDC(0, screen); }
    }

    public string Name => "GDI";
    public FrameBuffer Frame { get; }

    public void Capture(int timeoutMs, TileMap dirty)
    {
        // Pas de notification avec GDI : on espace les lectures quand rien ne bouge.
        if (_idle > 20) Thread.Sleep(Math.Min(100, Math.Max(timeoutMs, 15)));
        var screen = Native.GetDC(0);
        bool ok;
        try { ok = Native.BitBlt(_dc, 0, 0, _monitor.Width, _monitor.Height, screen, _monitor.X, _monitor.Y, Native.SRCCOPY | Native.CAPTUREBLT); }
        finally { Native.ReleaseDC(0, screen); }
        if (!ok) throw new CaptureLostException($"BitBlt a échoué ({Marshal.GetLastWin32Error()}).");
        Native.GdiFlush();
        var before = dirty.Any;
        Frame.Update(_bits, Frame.Stride, new Area(0, 0, Frame.Width, Frame.Height), dirty);
        _idle = !before && dirty.Any ? 0 : _idle + 1;
    }

    public void Dispose()
    {
        Native.SelectObject(_dc, _previous);
        Native.DeleteObject(_bitmap);
        Native.DeleteDC(_dc);
    }
}
