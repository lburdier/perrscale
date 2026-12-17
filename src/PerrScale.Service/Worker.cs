using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using PerrScale.Core.Files;
using PerrScale.Core.Protocol;
using PerrScale.Desktop;

namespace PerrScale.Service;

/// <summary>Bandeau affiché à l'écran tant qu'une session distante est active.</summary>
public interface ISessionIndicator
{
    event Action? DisconnectRequested;
    void Show(IReadOnlyList<string> peers);
}

/// <summary>Processus auxiliaire lancé par le service dans la session affichée : accès à l'écran, au clavier et aux fichiers.</summary>
public static class Worker
{
    public static async Task RunAsync(string pipeName, ISessionIndicator indicator, bool asService = true)
    {
        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        await client.ConnectAsync(10_000);
        await ServeAsync(new WorkerPipe(client), null, indicator, asService);
    }

    /// <param name="fixedOptions">Options imposées par l'aide de déverrouillage ; null pour le bureau complet.</param>
    internal static async Task ServeAsync(WorkerPipe pipe, DesktopSessionOptions? fixedOptions, ISessionIndicator? indicator = null, bool asService = false)
    {
        var sessions = new ConcurrentDictionary<int, (string Peer, DesktopSession Desktop)>();
        var windowsSession = (uint)Process.GetCurrentProcess().SessionId;
        var options = fixedOptions ?? (asService
            ? new DesktopSessionOptions
            {
                FileAccess = new LoggedOnUserFileAccess(windowsSession),
                SecureAttention = () => _ = TrySendAsync(new WorkerFrame(WorkerFrameKind.SecureAttention)),
                Power = action => Power(action, windowsSession),
                RunScript = (script, directory, environment) => ServiceNative.LaunchConsoleAsUser(windowsSession, $"\"{Path.Combine(Environment.SystemDirectory, "cmd.exe")}\" {ScriptLaunch.CommandLine(script)}", directory, environment)
            }
            : new DesktopSessionOptions());

        async Task TrySendAsync(WorkerFrame f) { try { await pipe.WriteAsync(f); } catch (IOException) { } }
        void UpdateIndicator() => indicator?.Show([.. sessions.Values.Select(s => s.Peer)]);
        if (indicator is not null) indicator.DisconnectRequested += () => _ = TrySendAsync(new WorkerFrame(WorkerFrameKind.DisconnectAll));

        try
        {
            while (await pipe.ReadAsync() is { } f)
            {
                switch (f.Kind)
                {
                    case WorkerFrameKind.Start when !sessions.ContainsKey(f.Session):
                        var id = f.Session;
                        var desktop = new DesktopSession(async (lane, type, body) => await pipe.WriteAsync(new WorkerFrame(WorkerFrameKind.Message, id, lane, type, body)), options);
                        sessions[id] = (Encoding.UTF8.GetString(f.Body.Span), desktop);
                        desktop.Start();
                        UpdateIndicator();
                        break;
                    case WorkerFrameKind.Stop when sessions.TryRemove(f.Session, out var stopped):
                        UpdateIndicator();
                        _ = stopped.Desktop.DisposeAsync().AsTask();
                        break;
                    case WorkerFrameKind.Message when sessions.TryGetValue(f.Session, out var s):
                        try { await s.Desktop.HandleAsync(f.Type, f.Body); }
                        catch (InvalidDataException) { /* message malformé d'un contrôleur : ignoré, les autres sessions continuent */ }
                        break;
                }
            }
        }
        finally
        {
            indicator?.Show([]);
            await Task.WhenAll(sessions.Values.Select(s => s.Desktop.DisposeAsync().AsTask()));
        }
    }

    private static void Power(PowerAction action, uint session)
    {
        switch (action)
        {
            case PowerAction.Lock: ServiceNative.LaunchAsUser(session, $"\"{Path.Combine(Environment.SystemDirectory, "rundll32.exe")}\" user32.dll,LockWorkStation"); break;
            case PowerAction.SignOut: if (!ServiceNative.WTSLogoffSession(0, session, false)) throw new Win32Exception(); break;
            default: PowerControl.Execute(action); break;
        }
    }
}

/// <summary>
/// Le processus auxiliaire tourne sous SYSTEM ; les fichiers, eux, sont toujours ouverts avec les droits de l'utilisateur
/// connecté. Sans session ouverte, aucun accès aux fichiers.
/// </summary>
internal sealed class LoggedOnUserFileAccess(uint session) : IFileAccess
{
    public T Run<T>(Func<T> action)
    {
        if (!ServiceNative.WTSQueryUserToken(session, out var token)) throw new UnauthorizedAccessException("Aucun utilisateur n'est connecté : ouvrez d'abord la session Windows pour accéder aux fichiers.");
        using (token) return WindowsIdentity.RunImpersonated(token, action);
    }

    public IEnumerable<(string Label, string Path)> KnownFolders()
    {
        if (!ServiceNative.WTSQueryUserToken(session, out var token)) return [];
        using (token)
        {
            return new[]
            {
                ("Bureau", ServiceNative.KnownFolder(new("B4BFCC3A-DB2C-424C-B029-7FE99A87C641"), token)),
                ("Documents", ServiceNative.KnownFolder(new("FDD39AD0-238F-46AF-ADB4-6C85480369C7"), token)),
                ("Dossier personnel", ServiceNative.KnownFolder(new("5E6C858F-0E22-4760-9AFE-EA3317B67173"), token))
            }.Where(f => f.Item2 is not null).Select(f => (f.Item1, f.Item2!)).ToArray();
        }
    }
}
