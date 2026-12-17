using System.Runtime.InteropServices;
using PerrScale.Core.Monitoring;
using PerrScale.Core.Protocol;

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
    [DllImport("dxva2")] private static extern bool SetVCPFeature(nint monitor, byte code, uint value);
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

    /// <summary>
    /// Allume ou éteint des moniteurs comme leur bouton le ferait : l'ordinateur continue de leur envoyer l'image, qui reste
    /// visible à distance. Un moniteur éteint ainsi se rallume par la même voie, mais pas forcément au toucher de la souris.
    /// Null si tous ont accepté, sinon l'explication. Même règle que <see cref="Read"/> : un seul fil à la fois.
    /// </summary>
    /// <param name="name">Nom Windows de l'écran ; null pour tous.</param>
    public static string? Set(string? name, bool on)
    {
        const byte powerMode = 0xD6;
        const uint onMode = 1, offMode = 4; // 4 : éteint ; 5, l'arrêt complet, coupe aussi la liaison qui permettrait de le rallumer
        var targets = new List<nint>();
        Native.EnumDisplayMonitors(0, 0, (nint monitor, nint _, ref Native.RECT _, nint _) =>
        {
            var info = new Native.MONITORINFOEX { Size = Marshal.SizeOf<Native.MONITORINFOEX>() };
            if (Native.GetMonitorInfoW(monitor, ref info) && (name is null || info.Device == name)) targets.Add(monitor);
            return true;
        }, 0);
        if (targets.Count == 0) return "Cet écran n'existe plus sur l'ordinateur distant.";
        int reached = 0, refused = 0;
        var physical = stackalloc PhysicalMonitor[16];
        foreach (var monitor in targets)
        {
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(monitor, out var count) || count is 0 or > 16) continue;
            if (!GetPhysicalMonitorsFromHMONITOR(monitor, count, physical)) continue;
            try
            {
                for (var i = 0; i < count; i++)
                {
                    reached++;
                    var done = false;
                    for (var t = 0; t < 3 && !done; t++) if (!(done = SetVCPFeature(physical[i].Handle, powerMode, on ? onMode : offMode))) Thread.Sleep(50);
                    if (!done) refused++;
                }
            }
            finally { DestroyPhysicalMonitors(count, physical); }
        }
        if (reached == 0) return "Ce moniteur ne se commande pas à distance : il ne répond pas par son câble (DDC/CI). C'est le cas de la plupart des écrans de portable, des téléviseurs et de certains adaptateurs.";
        if (refused == reached) return on
            ? "Le moniteur n'a pas répondu. S'il a été éteint avec son bouton, seul ce bouton le rallume."
            : "Le moniteur a refusé la commande. Vérifiez que l'option DDC/CI est activée dans son menu.";
        return refused > 0 ? $"{refused} moniteur{(refused > 1 ? "s n'ont" : " n'a")} pas répondu." : null;
    }

    public void Dispose() { if (_notification != 0) PowerSettingUnregisterNotification(_notification); }
}

/// <summary>Envoie l'état des moniteurs au début, puis à chaque changement.</summary>
public sealed class ScreenPowerMonitor : IDisposable
{
    private readonly ManualResetEventSlim _stop = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly System.Collections.Concurrent.ConcurrentQueue<(ScreenPowerCommand Command, TaskCompletionSource<string?> Done)> _orders = new();

    /// <summary>Exécute la commande sur le fil qui interroge les moniteurs : deux échanges à la fois sur le même câble se mélangeraient.</summary>
    public Task<string?> SetAsync(ScreenPowerCommand command)
    {
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _orders.Enqueue((command, done));
        _wake.Set();
        if (_stop.IsSet) Drain();
        return done.Task;
    }

    private void Drain() { while (_orders.TryDequeue(out var order)) order.Done.TrySetResult("La surveillance des moniteurs vient de s'arrêter."); }

    public ScreenPowerMonitor(Action<ScreenPowerReport> report)
    {
        new Thread(() =>
        {
            using var probe = new ScreenPowerProbe();
            ScreenPower[]? sent = null;
            do
            {
                var ordered = false;
                while (_orders.TryDequeue(out var order))
                {
                    order.Done.TrySetResult(ScreenPowerProbe.Set(order.Command.Name, order.Command.On));
                    ordered = true;
                }
                if (ordered) Thread.Sleep(1500); // le temps que le moniteur change d'état avant de le lui redemander
                var now = probe.Read();
                if (sent is not null && now.Screens.SequenceEqual(sent)) continue;
                try { report(now); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { return; }
                sent = now.Screens;
            } while (WaitHandle.WaitAny([_stop.WaitHandle, _wake], 4000) != 0);
            Drain();
        }) { IsBackground = true, Name = "PerrScale moniteurs", Priority = ThreadPriority.BelowNormal }.Start();
    }

    public void Dispose() { _stop.Set(); Drain(); }
}
