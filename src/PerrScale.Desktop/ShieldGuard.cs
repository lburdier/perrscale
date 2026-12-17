using System.Runtime.InteropServices;

namespace PerrScale.Desktop;

/// <summary>
/// Tient l'écran de verrouillage affiché, depuis son propre processus et sans dépendre de son interface : remet son bureau dès que
/// Windows revient au bureau habituel, et masque sur le bureau de verrouillage toute fenêtre qui n'est pas celle de PerrScale : celle
/// d'un autre programme, ou l'indicateur de langue que Windows ajoute de lui-même. Une fenêtre qui résiste est une intrusion.
/// </summary>
public sealed class ShieldGuard : IDisposable
{
    private delegate bool EnumProc(nint window, nint data);
    [DllImport("user32")] private static extern bool EnumWindows(EnumProc proc, nint data);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern unsafe int GetClassNameW(nint window, char* name, int length);
    [DllImport("user32")] private static extern bool ShowWindowAsync(nint window, int command);

    [DllImport("user32")] private static extern bool GetWindowRect(nint window, out Native.RECT rect);
    [DllImport("user32")] private static extern void DisableProcessWindowsGhosting();

    private const int Patience = 300; // masquer une fenêtre ordinaire prend quelques millisecondes

    private readonly ManualResetEventSlim _stop = new();
    private readonly Thread _thread;
    private readonly Action _intrusion;
    private readonly Dictionary<nint, long> _strangers = [];
    private long _reported = long.MinValue / 2;

    /// <param name="intrusion">Une fenêtre étrangère ne se laisse pas masquer (programme lancé en administrateur). Répété tant qu'elle reste.</param>
    public ShieldGuard(Action intrusion)
    {
        _intrusion = intrusion;
        DisableProcessWindowsGhosting(); // si l'écran tardait à répondre, Windows poserait sinon une fenêtre à lui par-dessus
        _thread = new Thread(Run) { IsBackground = true, Name = "PerrScale verrou (garde)", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private void Run()
    {
        EnumProc hide = HideStranger;
        while (!_stop.Wait(30))
        {
            ScreenShield.KeepInput();
            EnumWindows(hide, 0); // seulement les fenêtres de ce bureau
            CheckIntrusion();
        }
    }

    private void CheckIntrusion()
    {
        var now = Environment.TickCount64;
        foreach (var (window, since) in _strangers.ToArray())
        {
            if (!IsWindowVisible(window)) _strangers.Remove(window);
            else if (now - since > Patience && now - _reported > 3000) { _reported = now; _intrusion(); }
        }
    }

    private bool HideStranger(nint window, nint data)
    {
        const int hidden = 0;
        if (!IsWindowVisible(window) || IsOurs(window)) return true;
        ShowWindowAsync(window, hidden);
        if (GetWindowRect(window, out var r) && r.Right > r.Left && r.Bottom > r.Top) _strangers.TryAdd(window, Environment.TickCount64);
        return true;
    }

    private static unsafe bool IsOurs(nint window)
    {
        GetWindowThreadProcessId(window, out var process);
        if (process != Environment.ProcessId) return false;
        const string wpf = "HwndWrapper["; // Windows ouvre aussi des fenêtres au nom de ce processus, d'une autre classe
        var name = stackalloc char[64];
        var length = GetClassNameW(window, name, 64);
        return new ReadOnlySpan<char>(name, length).StartsWith(wpf);
    }

    /// <summary>À appeler avant de rendre le bureau habituel, sans quoi le verrou se réafficherait aussitôt.</summary>
    public void Dispose()
    {
        _stop.Set();
        _thread.Join(1000);
    }
}

/// <summary>
/// Suspend les raccourcis d'accessibilité (cinq appuis sur Maj, Maj droite maintenue, etc.). Windows les traite avant tout filtre
/// de clavier, et leur fenêtre mène aux Paramètres. Les options elles-mêmes restent dans l'état choisi par l'utilisateur,
/// et rien n'est enregistré : tout revient au plus tard à la prochaine ouverture de session.
/// </summary>
public sealed unsafe class AccessibilityShortcuts : IDisposable
{
    [DllImport("user32", SetLastError = true)] private static extern bool SystemParametersInfoW(uint action, uint size, void* data, uint save);

    private const uint HotKeyActive = 0x4, ConfirmHotKey = 0x8, KeepTheme = 0x1000;
    private const uint HighContrast = 0x42;

    // Lecture de chaque réglage ; son écriture porte toujours le numéro suivant. Toutes ces structures commencent par taille puis options.
    private static readonly (uint Get, int Size)[] Settings =
        [(0x3A, 8) /* touches rémanentes */, (0x32, 24) /* touches filtres */, (0x34, 8) /* touches bascules */, (0x36, 28) /* touches souris */, (HighContrast, 8 + nint.Size)];

    private readonly List<(uint Get, byte[] Data)> _before = []; // seulement les réglages dont le raccourci est actif
    private readonly string _scheme = ""; // nom du thème à contraste élevé : Windows n'en prête que l'adresse, réutilisée ensuite

    private AccessibilityShortcuts()
    {
        foreach (var (get, size) in Settings)
        {
            var data = new byte[size];
            fixed (byte* p = data)
            {
                *(int*)p = size;
                if (!SystemParametersInfoW(get, (uint)size, p, 0) || (*(uint*)(p + 4) & (HotKeyActive | ConfirmHotKey)) == 0) continue;
                if (get == HighContrast) _scheme = Marshal.PtrToStringUni(*(nint*)(p + 8)) ?? "";
                _before.Add((get, data));
            }
        }
    }

    /// <summary>Retient les réglages actuels sans rien changer.</summary>
    public static AccessibilityShortcuts Remember() => new();

    public static AccessibilityShortcuts Suspend()
    {
        var shortcuts = new AccessibilityShortcuts();
        shortcuts.Apply(flags => flags & ~(HotKeyActive | ConfirmHotKey));
        return shortcuts;
    }

    private void Apply(Func<uint, uint> change)
    {
        foreach (var (get, data) in _before)
        {
            var copy = (byte[])data.Clone();
            fixed (byte* p = copy)
            fixed (char* scheme = _scheme)
            {
                var flags = (uint*)(p + 4);
                var wanted = change(*flags);
                if (get == HighContrast)
                {
                    wanted |= KeepTheme; // ne recharge pas le thème de Windows pour un simple raccourci
                    *(char**)(p + 8) = scheme;
                }
                *flags = wanted;
                SystemParametersInfoW(get + 1, (uint)copy.Length, p, 0);
            }
        }
    }

    /// <summary>Vrai si au moins un de ces raccourcis est actif en ce moment.</summary>
    internal static bool AnyActive => new AccessibilityShortcuts()._before.Any(s => (BitConverter.ToUInt32(s.Data, 4) & HotKeyActive) != 0);

    /// <summary>Rétablit les réglages retenus.</summary>
    public void Dispose() => Apply(flags => flags);
}

/// <summary>Le compte Windows de la session ouverte.</summary>
public static class WindowsAccount
{
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LogonUserW(string user, string domain, string password, int type, int provider, out nint token);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);

    private static readonly Lazy<bool> NoPassword = new(Check); // un seul essai : chacun compte comme un échec dans la stratégie de blocage du compte

    /// <summary>
    /// Vrai si ce compte s'ouvre sans mot de passe : verrouiller Windows n'arrête alors personne. Un compte Microsoft, ou qui
    /// s'ouvre par code PIN, répond « mot de passe incorrect » et n'est donc pas concerné.
    /// </summary>
    public static bool HasNoPassword => NoPassword.Value;

    private static bool Check()
    {
        const int network = 3, accountRestriction = 1327; // un mot de passe vide est juste, mais refusé pour une ouverture à distance
        if (!Environment.UserDomainName.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return false; // compte d'entreprise
        if (LogonUserW(Environment.UserName, ".", "", network, 0, out var token)) { CloseHandle(token); return true; }
        return Marshal.GetLastWin32Error() == accountRestriction;
    }
}
