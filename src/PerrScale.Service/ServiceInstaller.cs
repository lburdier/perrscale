using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;
using PerrScale.Core;
using PerrScale.Core.Identity;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;

namespace PerrScale.Service;

/// <summary>Installation et retrait du service. Exige des droits d'administrateur ; jamais appelé sans action explicite de l'utilisateur.</summary>
public static class ServiceInstaller
{
    private const string ServiceKey = @"SYSTEM\CurrentControlSet\Services\" + ServicePaths.ServiceName;
    private const string PolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string SasValue = "SoftwareSASGeneration";

    public static bool IsElevated => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public static ServiceControllerStatus? Status
    {
        get
        {
            try { using var s = new ServiceController(ServicePaths.ServiceName); return s.Status; }
            catch (InvalidOperationException) { return null; }
        }
    }

    public static bool IsInstalled => Status is not null;

    public static ServicePublicInfo? PublicInfo
    {
        get
        {
            try { return IsInstalled ? Json.Read<ServicePublicInfo>(File.ReadAllBytes(ServicePaths.PublicInfo)) : null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
        }
    }

    private static bool _prepared;

    /// <summary>Crée le dossier de données protégé. À appeler avant d'y écrire la moindre configuration.</summary>
    public static void PrepareDataDirectory()
    {
        if (_prepared && Directory.Exists(ServicePaths.DataDirectory)) return; // déjà sécurisé par nous : la configuration saisie y est
        var directory = new DirectoryInfo(ServicePaths.DataDirectory);
        if (directory.Exists)
        {
            if (directory.LinkTarget is not null) throw new IOException($"{directory.FullName} est un lien : installation refusée.");
            // Un utilisateur standard peut créer un dossier dans ProgramData : ne jamais faire confiance à un contenu
            // préexistant si le service n'a pas été installé par un administrateur.
            if (!IsInstalled) directory.Delete(recursive: true);
        }

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.Refresh();
        if (directory.Exists) directory.SetAccessControl(security); else security.CreateDirectory(directory.FullName);
        _prepared = true;
    }

    public static string Install(bool allowSecureAttention)
    {
        if (!IsElevated) throw new UnauthorizedAccessException("Droits d'administrateur requis.");
        PrepareDataDirectory();
        Stop();
        CopyProgram(ServicePaths.InstallDirectory);

        if (!IsInstalled)
            Sc("create", ServicePaths.ServiceName, "binPath=", $"\"{ServicePaths.Executable}\" --service", "start=", "auto", "DisplayName=", "PerrScale - accès distant autorisé");
        Sc("description", ServicePaths.ServiceName, "Maintient l'accès distant autorisé par le propriétaire de cet ordinateur, y compris lorsque la session Windows est verrouillée ou fermée.");
        Sc("failure", ServicePaths.ServiceName, "reset=", "86400", "actions=", "restart/2000/restart/5000/restart/30000");

        using (var key = Registry.LocalMachine.OpenSubKey(ServiceKey, writable: true)!)
        {
            // L'exécutable autonome décompresse ses bibliothèques au démarrage. Par défaut ce serait dans C:\Windows\Temp,
            // où un utilisateur standard pourrait glisser un fichier : on impose un dossier protégé.
            key.SetValue("Environment", new[] { "DOTNET_BUNDLE_EXTRACT_BASE_DIR=" + Path.Combine(ServicePaths.InstallDirectory, "runtime") }, RegistryValueKind.MultiString);
            ConfigureSecureAttention(key, allowSecureAttention);
        }

        using var identity = DeviceIdentity.LoadOrCreate(ServicePaths.Identity, new DpapiProtector(machineScope: true));
        AtomicFile.WriteAllBytes(ServicePaths.PublicInfo, Json.Write(new ServicePublicInfo(identity.Id, typeof(ServiceInstaller).Assembly.GetName().Version!.ToString(3))));
        var info = new FileInfo(ServicePaths.PublicInfo);
        var access = info.GetAccessControl();
        access.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Read, AccessControlType.Allow));
        info.SetAccessControl(access);

        Start();
        return identity.Id;
    }

    /// <summary>Autorise les services (et eux seuls) à envoyer Ctrl+Alt+Suppr ; la valeur d'origine est conservée pour la désinstallation.</summary>
    private static void ConfigureSecureAttention(RegistryKey service, bool allow)
    {
        using var policy = Registry.LocalMachine.CreateSubKey(PolicyKey);
        var current = policy.GetValue(SasValue) as int?;
        if (allow)
        {
            if (current is 1 or 3) return;
            service.SetValue("PreviousSasPolicy", current ?? -1, RegistryValueKind.DWord);
            policy.SetValue(SasValue, current == 2 ? 3 : 1, RegistryValueKind.DWord);
        }
        else if (service.GetValue("PreviousSasPolicy") is int previous)
        {
            if (previous < 0) policy.DeleteValue(SasValue, throwOnMissingValue: false); else policy.SetValue(SasValue, previous, RegistryValueKind.DWord);
            service.DeleteValue("PreviousSasPolicy");
        }
    }

    public static void Uninstall()
    {
        if (!IsElevated) throw new UnauthorizedAccessException("Droits d'administrateur requis.");
        Stop();
        if (IsInstalled)
        {
            using (var key = Registry.LocalMachine.OpenSubKey(ServiceKey, writable: true))
                if (key is not null) ConfigureSecureAttention(key, allow: false);
            Sc("delete", ServicePaths.ServiceName);
        }
        // Supprime identité, mots de passe et appareils de confiance : plus aucun accès possible après la désinstallation.
        if (Directory.Exists(ServicePaths.DataDirectory)) Directory.Delete(ServicePaths.DataDirectory, recursive: true);
        _prepared = false;
        try { if (Directory.Exists(ServicePaths.InstallDirectory)) Directory.Delete(ServicePaths.InstallDirectory, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* programme ouvert depuis ce dossier */ }
    }

    internal static void Start(string service = ServicePaths.ServiceName)
    {
        using var s = new ServiceController(service);
        if (s.Status == ServiceControllerStatus.Running) return;
        s.Start();
        s.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
    }

    public static void Stop()
    {
        if (Status is null or ServiceControllerStatus.Stopped) return;
        using var s = new ServiceController(ServicePaths.ServiceName);
        if (s.CanStop) s.Stop();
        s.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
        Thread.Sleep(2000); // le processus de bureau se termine juste après
    }

    internal static string CopyProgram(string directory)
    {
        var source = Environment.ProcessPath!;
        var executable = Path.Combine(directory, "PerrScale.exe");
        if (string.Equals(Path.GetFullPath(source), executable, StringComparison.OrdinalIgnoreCase)) return executable;
        Directory.CreateDirectory(directory);
        // Exécutable autonome : un seul fichier. Version de développement : tout le dossier de compilation.
        if (File.Exists(Path.ChangeExtension(source, ".dll")))
            foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(directory, Path.GetRelativePath(AppContext.BaseDirectory, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        else File.Copy(source, executable, overwrite: true);
        return executable;
    }

    internal static void Sc(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe")) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var a in arguments) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new Win32Exception(p.ExitCode, $"sc {arguments[0]} : {output.Trim()}");
    }
}
