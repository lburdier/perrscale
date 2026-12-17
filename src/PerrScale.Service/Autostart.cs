using Microsoft.Win32;

namespace PerrScale.Service;

/// <summary>Ouverture avec la session Windows : une entrée ordinaire de l'utilisateur, visible et désactivable dans le Gestionnaire des tâches.</summary>
/// <param name="dataDirectory">Dossier de données imposé au lancement ; null pour l'emplacement habituel.</param>
public sealed class Autostart(string? dataDirectory, string root = @"SOFTWARE\Microsoft\Windows\CurrentVersion")
{
    public const string HiddenArgument = "--hidden";
    private const string Name = "PerrScale";
    private readonly string _run = root + @"\Run", _approved = root + @"\Explorer\StartupApproved\Run";

    private string Command => $"\"{Environment.ProcessPath}\" {HiddenArgument}" + (dataDirectory is null ? "" : $" --data \"{Path.TrimEndingDirectorySeparator(dataDirectory)}\"");

    private string? Registered { get { using var k = Registry.CurrentUser.OpenSubKey(_run); return k?.GetValue(Name) as string; } }

    /// <summary>Le Gestionnaire des tâches garde l'entrée et note son refus à part : premier octet impair.</summary>
    private bool Refused { get { using var k = Registry.CurrentUser.OpenSubKey(_approved); return k?.GetValue(Name) is byte[] { Length: > 0 } state && (state[0] & 1) != 0; } }

    public bool Enabled
    {
        get => string.Equals(Registered, Command, StringComparison.OrdinalIgnoreCase) && !Refused;
        set
        {
            using var run = Registry.CurrentUser.CreateSubKey(_run);
            if (!value) { run.DeleteValue(Name, throwOnMissingValue: false); return; }
            run.SetValue(Name, Command);
            using var approved = Registry.CurrentUser.OpenSubKey(_approved, writable: true);
            approved?.DeleteValue(Name, throwOnMissingValue: false);
        }
    }

    /// <summary>Programme déplacé ou renommé : l'ancienne entrée ne lancerait plus rien.</summary>
    public void Repair()
    {
        if (Registered is not { } command || command.Split('"') is not ["", var executable, ..] || File.Exists(executable)) return;
        using var run = Registry.CurrentUser.CreateSubKey(_run);
        run.SetValue(Name, Command);
    }
}
