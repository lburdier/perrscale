using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PerrScale.Service;

/// <summary>
/// Aide temporaire de déverrouillage. Windows réserve son écran de connexion au compte SYSTEM : après l'accord d'un
/// administrateur (UAC), un service sans démarrage automatique est créé, marqué aussitôt pour suppression, et disparaît
/// avec la fenêtre PerrScale qui l'a demandé. Rien ne subsiste après un redémarrage.
/// </summary>
public static partial class LockScreenHelper
{
    public const string SetupArgument = "--lock-setup", ServiceArgument = "--lock-service", WorkerArgument = "--lock-worker";
    private static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PerrScale temporaire");

    internal static string NewPipeName() => "PerrScale.Lock." + Guid.NewGuid().ToString("N");
    [GeneratedRegex(@"\APerrScale\.Lock\.[0-9a-f]{32}\z")] private static partial Regex PipeName();

    /// <summary>Processus élevé : met l'aide en place, attend sa fin, puis efface tout.</summary>
    public static void Setup(string pipe, int owner)
    {
        if (!ServiceInstaller.IsElevated) throw new UnauthorizedAccessException("Droits d'administrateur requis.");
        Check(pipe);
        // Restes d'un arrêt brutal ; un dossier encore utilisé par une autre fenêtre résiste, et c'est voulu.
        if (Directory.Exists(Root)) foreach (var old in Directory.GetDirectories(Root)) TryDelete(old, attempts: 1);

        // SYSTEM n'exécute qu'une copie placée dans Program Files, que l'utilisateur ne peut pas remplacer.
        var id = Guid.NewGuid().ToString("N")[..8];
        var directory = Path.Combine(Root, id);
        var service = "PerrScaleTemporaire_" + id;
        try
        {
            var executable = ServiceInstaller.CopyProgram(directory);
            ServiceInstaller.Sc("create", service, "binPath=", $"\"{executable}\" {ServiceArgument} {pipe} {owner}", "start=", "demand", "DisplayName=", "PerrScale - déverrouillage temporaire");
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + service, writable: true)!)
                    key.SetValue("Environment", new[] { "DOTNET_BUNDLE_EXTRACT_BASE_DIR=" + Path.Combine(directory, "runtime") }, RegistryValueKind.MultiString);
                // Sans attendre l'état « démarré » : si PerrScale se ferme aussitôt, le service est déjà arrêté.
                using var controller = new ServiceController(service);
                controller.Start();
            }
            finally { ServiceInstaller.Sc("delete", service); } // Windows l'efface dès son arrêt
            while (Exists(service)) Thread.Sleep(1000);
        }
        finally
        {
            TryDelete(directory, attempts: 20);
            try { Directory.Delete(Root); } catch (IOException) { /* une autre fenêtre s'en sert */ }
        }
    }

    private static void Check(string pipe) { if (!PipeName().IsMatch(pipe)) throw new ArgumentException("Canal invalide."); }

    private static bool Exists(string service)
    {
        try { using var s = new ServiceController(service); return s.Status != ServiceControllerStatus.Stopped; }
        catch (InvalidOperationException) { return false; }
    }

    private static void TryDelete(string directory, int attempts)
    {
        for (var i = 1; Directory.Exists(directory); i++)
        {
            try { Directory.Delete(directory, recursive: true); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { if (i >= attempts) return; Thread.Sleep(500); }
        }
    }

    /// <summary>Processus SYSTEM dans la session de l'utilisateur. Renvoie 0 quand PerrScale a fermé le canal.</summary>
    public static async Task<int> WorkAsync(string pipe, int owner)
    {
        Check(pipe);
        await using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification);
        await client.ConnectAsync(10_000);
        // Le mot de passe Windows passera par ici : uniquement avec la fenêtre qui a demandé l'aide.
        if (!ServiceNative.GetNamedPipeServerProcessId(client.SafePipeHandle, out var server) || server != owner) throw new IOException("Canal inattendu.");
        await Worker.ServeAsync(new WorkerPipe(client), new() { LockScreenOnly = true, FirstFrameId = LockScreenLink.FirstFrameId });
        return 0;
    }
}

/// <summary>Maintient l'aide dans la session de son propriétaire, et s'arrête avec lui.</summary>
public sealed class LockScreenService(string pipe, int owner) : ServiceBase
{
    private readonly CancellationTokenSource _stop = new();

    protected override void OnStart(string[] args) => _ = Task.Run(async () =>
    {
        try { await RunAsync(); }
        catch (Exception e) when (e is Win32Exception or ArgumentException or InvalidOperationException or OperationCanceledException) { }
        Stop();
    });

    private async Task RunAsync()
    {
        using var program = Process.GetProcessById(owner);
        var gone = program.WaitForExitAsync(_stop.Token);
        for (var attempt = 0; attempt < 5 && !gone.IsCompleted; attempt++)
        {
            using var worker = Process.GetProcessById(ServiceNative.LaunchInSession((uint)program.SessionId, $"\"{Environment.ProcessPath}\" {LockScreenHelper.WorkerArgument} {pipe} {owner}"));
            _ = worker.SafeHandle; // garde le processus identifiable pour lire son code de sortie
            var ended = worker.WaitForExitAsync();
            if (await Task.WhenAny(gone, ended) == gone) { worker.Kill(); await ended; return; }
            if (worker.ExitCode == 0) return;
            await Task.WhenAny(gone, Task.Delay(2000));
        }
    }

    protected override void OnStop() => _stop.Cancel();
}
