using System.Runtime.InteropServices;
using PerrScale.Core.Monitoring;

namespace PerrScale.Desktop;

/// <summary>
/// Dit si les moniteurs sont allumés. Windows sait seulement s'il a lui-même coupé l'affichage ; l'état du bouton se demande à
/// chaque moniteur par son câble (DDC/CI). La question ne change rien à son réglage et ne le réveille pas.
/// </summary>
public sealed unsafe class ScreenPowerProbe : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] private struct PhysicalMonitor { public nint Handle; public fixed char Description[128]; }
    [StructLayout(LayoutKind.Sequential)] private struct Subscription { public delegate* unmanaged<nint, uint, PowerSetting*, uint> Callback; public nint Context; }
    [StructLayout(LayoutKind.Sequential)] private struct PowerSetting { public Guid Setting; public uint Length; public uint Data; }

    [DllImport("dxva2")] private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(nint monitor, out uint count);
    [DllImport("dxva2")] private static extern bool GetPhysicalMonitorsFromHMONITOR(nint monitor, uint count, PhysicalMonitor* monitors);
    [DllImport("dxva2")] private static extern bool DestroyPhysicalMonitors(uint count, PhysicalMonitor* monitors);
    [DllImport("dxva2")] private static extern bool GetVCPFeatureAndVCPFeatureReply(nint monitor, byte code, uint* type, uint* current, uint* maximum);
    [DllImport("powrprof")] private static extern uint PowerSettingRegisterNotification(Guid* setting, uint flags, Subscription* recipient, out nint handle);
    [DllImport("powrprof")] private static extern uint PowerSettingUnregisterNotification(nint handle);

    private static readonly Guid ConsoleDisplay = new("6fe69556-704a-47a0-8f24-c28d936fda47");
    private static int _display = 1; // 0 éteint, 1 allumé, 2 atténué : le même pour tout l'ordinateur

    private readonly ScreenPowerTracker _tracker = new();
    private readonly nint _notification;

    public ScreenPowerProbe()
    {
        var setting = ConsoleDisplay;
        var subscription = new Subscription { Callback = &OnPower };
        const uint callback = 2;
        if (PowerSettingRegisterNotification(&setting, callback, &subscription, out _notification) != 0) _notification = 0;
    }

    [UnmanagedCallersOnly]
    private static uint OnPower(nint context, uint type, PowerSetting* setting)
    {
        const uint settingChange = 0x8013;
        if (type == settingChange && setting is not null && setting->Setting == ConsoleDisplay && setting->Length >= 4) Volatile.Write(ref _display, (int)setting->Data);
        return 0;
    }

    /// <summary>Interroge chaque moniteur : environ 60 ms par moniteur. À appeler hors du fil de l'interface, par un seul fil à la fois.</summary>
    public ScreenPowerReport Read()
    {
        var off = Volatile.Read(ref _display) == 0;
        var handles = new List<(string Device, nint Monitor)>();
        Native.EnumDisplayMonitors(0, 0, (nint monitor, nint _, ref Native.RECT _, nint _) =>
        {
            var info = new Native.MONITORINFOEX { Size = Marshal.SizeOf<Native.MONITORINFOEX>() };
            if (Native.GetMonitorInfoW(monitor, ref info)) handles.Add((info.Device, monitor));
            return true;
        }, 0);
        var known = Monitors.WithLabels(Monitors.Enumerate());
        return new ScreenPowerReport([.. known.Select(m => new ScreenPower(m.Name,
            _tracker.Read($"{m.Name}|{m.Label}", handles.FirstOrDefault(h => h.Device == m.Name) is { Monitor: not 0 } found ? Mode(found.Monitor) : null, off)))]);
    }

    private static uint? Mode(nint monitor)
    {
        const byte powerMode = 0xD6;
        const int tries = 3; // la liaison est lente et perd parfois une réponse
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(monitor, out var count) || count is 0 or > 16) return null;
        var physical = stackalloc PhysicalMonitor[(int)count];
        if (!GetPhysicalMonitorsFromHMONITOR(monitor, count, physical)) return null;
        try
        {
            uint? best = null; // écrans dupliqués : une seule image pour plusieurs moniteurs, allumée si l'un d'eux l'est
            for (var i = 0; i < count; i++)
            for (var t = 0; t < tries; t++)
            {
                uint type, current, maximum;
                if (!GetVCPFeatureAndVCPFeatureReply(physical[i].Handle, powerMode, &type, &current, &maximum)) { Thread.Sleep(50); continue; }
                if (best is null || (current & 0xFF) < (best & 0xFF)) best = current;
                break;
            }
            return best;
        }
        finally { DestroyPhysicalMonitors(count, physical); }
    }

    public void Dispose() { if (_notification != 0) PowerSettingUnregisterNotification(_notification); }
}

/// <summary>Envoie l'état des moniteurs au début, puis à chaque changement.</summary>
public sealed class ScreenPowerMonitor : IDisposable
{
    private readonly ManualResetEventSlim _stop = new();

    public ScreenPowerMonitor(Action<ScreenPowerReport> report)
    {
        new Thread(() =>
        {
            using var probe = new ScreenPowerProbe();
            ScreenPower[]? sent = null;
            do
            {
                var now = probe.Read();
                if (sent is not null && now.Screens.SequenceEqual(sent)) continue;
                try { report(now); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { return; }
                sent = now.Screens;
            } while (!_stop.Wait(4000));
        }) { IsBackground = true, Name = "PerrScale moniteurs", Priority = ThreadPriority.BelowNormal }.Start();
    }

    public void Dispose() => _stop.Set();
}
