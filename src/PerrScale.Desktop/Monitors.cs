using System.Runtime.InteropServices;
using PerrScale.Core.Protocol;

namespace PerrScale.Desktop;

public static class Monitors
{
    public const int AllMonitors = -1;

    /// <summary>Écrans en pixels physiques, dans l'ordre de gauche à droite.</summary>
    public static MonitorInfo[] Enumerate()
    {
        var found = new List<(string Device, Native.RECT R, bool Primary)>();
        Native.EnumDisplayMonitors(0, 0, (nint monitor, nint _, ref Native.RECT _, nint _) =>
        {
            var info = new Native.MONITORINFOEX { Size = Marshal.SizeOf<Native.MONITORINFOEX>() };
            if (Native.GetMonitorInfoW(monitor, ref info)) found.Add((info.Device, info.Monitor, (info.Flags & 1) != 0));
            return true;
        }, 0);
        return found.OrderBy(m => m.R.Left).ThenBy(m => m.R.Top)
            .Select((m, i) => new MonitorInfo(i, m.Device, m.R.Left, m.R.Top, m.R.Right - m.R.Left, m.R.Bottom - m.R.Top, m.Primary)).ToArray();
    }

    public static MonitorInfo VirtualScreen() => new(AllMonitors, "Tous les écrans",
        Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN), Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN),
        Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN), Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN), false);
}
