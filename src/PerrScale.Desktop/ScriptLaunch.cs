using System.ComponentModel;
using System.Diagnostics;
using PerrScale.Core.Files;
using PerrScale.Core.Rendering;

namespace PerrScale.Desktop;

public delegate void ScriptLauncher(string script, string directory, IReadOnlyDictionary<string, string> environment);

/// <summary>Démarre les scripts du mode rendu. Seuls les trois .bat connus, dans le dossier « PerrScale Rendu » de l'utilisateur, peuvent l'être.</summary>
public static class ScriptLaunch
{
    public const string TokenVariable = "PERRSCALE_SWISSTRANSFER";

    /// <returns>Null si le script est lancé, sinon la raison du refus.</returns>
    public static string? Run(RenderLaunch launch, DesktopSessionOptions options)
    {
        try
        {
            var (_, home) = options.FileAccess.KnownFolders().FirstOrDefault(f => f.Label == RenderScripts.RootPlace);
            if (string.IsNullOrEmpty(home)) return "Aucun utilisateur n'est connecté : ouvrez d'abord la session Windows.";
            if (!Path.IsPathFullyQualified(launch.Folder)) return "Dossier de rendu invalide.";
            var folder = Path.GetFullPath(launch.Folder);
            if (!string.Equals(Path.GetDirectoryName(folder), Path.Combine(home, RenderScripts.RootFolder), StringComparison.OrdinalIgnoreCase)) return "Dossier de rendu invalide.";
            var script = Path.Combine(folder, RenderScripts.FileName(launch.Step));
            if (!options.FileAccess.Run(() => File.Exists(script))) return "Les scripts de ce rendu ont disparu du PC distant.";
            options.RunScript(script, folder, string.IsNullOrEmpty(launch.Token) ? new Dictionary<string, string>() : new Dictionary<string, string> { [TokenVariable] = launch.Token });
            return null;
        }
        catch (Exception e) when (FileServer.IsFileError(e) || e is Win32Exception) { return e.Message; }
    }

    public static string CommandLine(string script) => $"/d /c \"\"{script}\"\"";

    /// <summary>Mode portable : PerrScale tourne déjà sous le compte de l'utilisateur.</summary>
    public static void Start(string script, string directory, IReadOnlyDictionary<string, string> environment)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), CommandLine(script)) { WorkingDirectory = directory, UseShellExecute = false };
        foreach (var (name, value) in environment) start.Environment[name] = value;
        using var process = Process.Start(start);
    }
}
