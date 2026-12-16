using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PerrScale.Desktop;

/// <summary>Écran de connexion Windows : est-il affiché, et comment y saisir un mot de passe.</summary>
public static unsafe class WindowsLock
{
    [DllImport("wtsapi32", CharSet = CharSet.Unicode)] private static extern bool WTSQuerySessionInformationW(nint server, int session, int infoClass, out byte* buffer, out int length);
    [DllImport("wtsapi32")] private static extern void WTSFreeMemory(void* buffer);

    /// <summary>
    /// Vrai si la session est verrouillée ou si personne n'y est connecté. Le nom du bureau ne suffit pas : Windows affiche
    /// aussi les demandes UAC sur le bureau protégé, et un mot de passe n'a rien à y faire.
    /// </summary>
    public static bool IsActive()
    {
        const int currentSession = -1, sessionInfoEx = 25;
        // WTSINFOEXW : niveau, puis (aligné sur 8) identifiant, état, drapeaux, nom de station [33], nom d'utilisateur [21].
        const int flagsOffset = 16, userOffset = 20 + 33 * 2;
        if (!WTSQuerySessionInformationW(0, currentSession, sessionInfoEx, out var info, out var length)) return false;
        try
        {
            if (length < userOffset + 2 || *(int*)info != 1) return false;
            var locked = *(int*)(info + flagsOffset) == 0;
            return locked || *(char*)(info + userOffset) == '\0';
        }
        finally { WTSFreeMemory(info); }
    }

    /// <summary>Vrai si l'administrateur exige Ctrl+Alt+Suppr avant la saisie du mot de passe.</summary>
    public static bool NeedsSecureAttention()
    {
        return Required(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System") ?? Required(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon") ?? false;
        static bool? Required(string key)
        {
            using var k = Registry.LocalMachine.OpenSubKey(key);
            return k?.GetValue("DisableCAD") is int disabled ? disabled == 0 : null;
        }
    }
}

/// <summary>Ce dont la saisie a besoin ; remplacé dans les tests.</summary>
public interface IUnlockTarget
{
    bool Locked { get; }
    /// <summary>Écarte l'image de verrouillage et fait apparaître le champ.</summary>
    void Wake();
    /// <summary>Les trois gestes suivants sont sans effet si l'écran de connexion n'est plus affiché au moment exact où ils sont rejoués.</summary>
    void Clear();
    void Type(string secret);
    void Submit();
    Task Pause(int milliseconds);
}

public static class UnlockSequence
{
    public const int MaxSecret = 256;

    /// <summary>
    /// Saisit le mot de passe comme le ferait une personne devant le clavier : c'est Windows qui le vérifie. Un seul essai,
    /// pour ne jamais provoquer le blocage du compte. Renvoie null si la session s'est ouverte, sinon l'explication.
    /// </summary>
    public static async Task<string?> RunAsync(IUnlockTarget target, string secret)
    {
        if (secret.Length is 0 or > MaxSecret || secret.Any(char.IsControl)) return "Ce mot de passe ne peut pas être saisi.";
        if (!target.Locked) return "Cet écran n'est pas verrouillé.";
        // La première frappe peut ne servir qu'à rallumer l'écran, d'où la seconde.
        for (var i = 0; i < 2; i++) { target.Wake(); await target.Pause(900); }
        target.Clear();
        target.Type(secret);
        await target.Pause(250);
        target.Submit(); // sans effet si un code PIN complet a déjà ouvert la session
        for (var i = 0; i < 40; i++)
        {
            if (!target.Locked) return null;
            await target.Pause(250);
        }
        return "Windows n'a pas ouvert la session. Regardez l'écran : il demande peut-être un code PIN au lieu du mot de passe, ou un autre utilisateur est sélectionné.";
    }
}
