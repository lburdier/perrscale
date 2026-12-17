using System.ComponentModel;
using System.Diagnostics;
using PerrScale.Core.Protocol;

namespace PerrScale.Desktop;

public static class PowerControl
{
    /// <summary>Exécute une action d'alimentation sous l'identité du processus courant. Lève une exception si Windows refuse.</summary>
    public static void Execute(PowerAction action)
    {
        switch (action)
        {
            case PowerAction.Lock: if (!Native.LockWorkStation()) throw new Win32Exception(); break;
            case PowerAction.Sleep: _ = Task.Run(async () => { await Task.Delay(1500); Native.SetSuspendState(false, false, false); }); break;
            case PowerAction.Restart: Shutdown("/r /t 5"); break;
            case PowerAction.Shutdown: Shutdown("/s /t 5"); break;
            case PowerAction.SignOut: Shutdown("/l"); break;
            default: throw new NotSupportedException("Ctrl+Alt+Suppr nécessite le service PerrScale sur l'ordinateur distant.");
        }
    }

    private static void Shutdown(string arguments)
    {
        using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), arguments) { CreateNoWindow = true, UseShellExecute = false })!;
        if (!p.WaitForExit(5000)) return;
        if (p.ExitCode != 0) throw new Win32Exception(p.ExitCode);
    }
}

/// <summary>Empêche la mise en veille automatique tant que l'objet existe ; l'écran, lui, peut toujours s'éteindre, sauf demande contraire.</summary>
public sealed class KeepAwake : IDisposable
{
    private readonly ManualResetEventSlim _stop = new();
    private readonly Thread _thread;

    /// <param name="display">Garde aussi l'écran allumé : ni écran de veille ni extinction, qui pourraient verrouiller Windows.</param>
    public KeepAwake(bool display = false)
    {
        // L'état est attaché au fil d'exécution qui le demande : il lui faut un fil dédié.
        _thread = new Thread(() =>
        {
            Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED | (display ? Native.ES_DISPLAY_REQUIRED : 0));
            _stop.Wait();
            Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
        }) { IsBackground = true, Name = "PerrScale anti-veille" };
        _thread.Start();
    }

    public void Dispose()
    {
        _stop.Set();
        _thread.Join(1000);
    }
}
