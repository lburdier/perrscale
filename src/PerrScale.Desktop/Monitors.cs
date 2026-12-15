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

    /// <summary>
    /// Ajoute le nom commercial de chaque écran (« ASUS VN247 »). À part de <see cref="Enumerate"/>, appelée plusieurs fois
    /// par seconde. Si Windows refuse (session sans écran physique, par exemple), les écrans restent sans nom.
    /// </summary>
    public static unsafe MonitorInfo[] WithLabels(MonitorInfo[] monitors)
    {
        var labels = new Dictionary<string, string>();
        if (Native.GetDisplayConfigBufferSizes(Native.QDC_ONLY_ACTIVE_PATHS, out var pathCount, out var modeCount) != 0 || pathCount == 0) return monitors;
        var paths = new Native.DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new Native.DISPLAYCONFIG_MODE_INFO[Math.Max(modeCount, 1)];
        fixed (Native.DISPLAYCONFIG_PATH_INFO* p = paths)
        fixed (Native.DISPLAYCONFIG_MODE_INFO* m = modes)
            if (Native.QueryDisplayConfig(Native.QDC_ONLY_ACTIVE_PATHS, ref pathCount, p, ref modeCount, m, 0) != 0) return monitors;

        foreach (var path in paths.AsSpan(0, pathCount))
        {
            var source = new Native.DISPLAYCONFIG_SOURCE_NAME { Header = new() { Type = Native.DISPLAYCONFIG_GET_SOURCE_NAME, Size = sizeof(Native.DISPLAYCONFIG_SOURCE_NAME), Adapter = path.SourceAdapter, Id = path.SourceId } };
            var target = new Native.DISPLAYCONFIG_TARGET_NAME { Header = new() { Type = Native.DISPLAYCONFIG_GET_TARGET_NAME, Size = sizeof(Native.DISPLAYCONFIG_TARGET_NAME), Adapter = (long)path.TargetAdapterHigh << 32 | path.TargetAdapterLow, Id = path.TargetId } };
            if (Native.DisplayConfigGetDeviceInfo(&source) != 0 || Native.DisplayConfigGetDeviceInfo(&target) != 0) continue;
            var label = new string(target.FriendlyName).Trim();
            if (label.Length == 0 && target.Technology == Native.DISPLAYCONFIG_OUTPUT_INTERNAL) label = "Écran intégré"; // les dalles de portables n'ont souvent pas de nom
            if (label.Length == 0) continue;
            var device = new string(source.Device);
            labels[device] = labels.TryGetValue(device, out var other) ? $"{other} + {label}" : label; // écrans dupliqués : une seule image, plusieurs moniteurs
        }
        return [.. monitors.Select(m => labels.TryGetValue(m.Name, out var label) ? m with { Label = label } : m)];
    }

    public static MonitorInfo VirtualScreen() => new(AllMonitors, "Tous les écrans",
        Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN), Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN),
        Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN), Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN), false);
}
