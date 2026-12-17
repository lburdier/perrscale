using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using PerrScale.Core.Monitoring;

namespace PerrScale.Desktop;

/// <summary>Comment l'écran de verrouillage PerrScale s'est terminé.</summary>
public enum ShieldEnd
{
    /// <summary>Levé par PerrScale : à distance, ou à la fermeture demandée.</summary>
    Lifted = 0,
    /// <summary>La session Windows a été verrouillée puis rouverte sur place, avec l'authentification de Windows.</summary>
    WindowsSignIn = 10,
    /// <summary>Levé sur place avec le mot de passe PerrScale.</summary>
    Password = 11,
    /// <summary>Arrêt anormal de l'écran : la session a été verrouillée par Windows, pour ne jamais rester ouverte.</summary>
    Failed = 12
}

/// <summary>
/// Écran de verrouillage PerrScale : protège la session ouverte sans la fermer. Il se lève à distance, ou sur place avec le mot de
/// passe PerrScale accepté par cet ordinateur, sans droit d'administrateur.
/// Il s'affiche sur un bureau Windows séparé, où ne tournent ni l'Explorateur ni aucun autre programme : rien ne peut s'y ouvrir.
/// Une fois l'écran affiché, ce bureau est scellé : Windows refuse à tout nouveau programme de s'y ouvrir, même au Gestionnaire des
/// tâches, que Ctrl+Maj+Échap lance avec des droits d'administrateur et avant tout filtre de clavier.
/// Windows garde la main sur Ctrl+Alt+Suppr, qui permet toujours de verrouiller, de changer d'utilisateur ou de fermer la session.
/// Si l'écran ou PerrScale s'arrête anormalement, la session est verrouillée par Windows.
/// </summary>
public sealed class ScreenShield
{
    /// <summary>Début du nom de ses bureaux. Chaque affichage crée le sien : un programme resté sur un ancien ne réapparaît jamais.</summary>
    public const string DesktopPrefix = "PerrScaleVerrou";
    public const string Argument = "--shield";
    public const string UpdateLook = "maj";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, Width, Height, CountX, CountY, Fill, Flags;
        public short Show, Reserved2;
        public nint Reserved3, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo { public nint Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateDesktopW(string name, nint device, nint mode, uint flags, uint access, nint security);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint OpenDesktopW(string name, uint flags, bool inherit, uint access);
    [DllImport("user32", SetLastError = true)] private static extern bool SwitchDesktop(nint desktop);
    [DllImport("user32")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? application, StringBuilder command, nint processSecurity, nint threadSecurity, bool inherit, uint flags, nint environment, string? directory, ref StartupInfo startup, out ProcessInfo info);

    [DllImport("user32", SetLastError = true)] private static extern bool SetUserObjectSecurity(nint handle, ref uint information, byte[] descriptor);
    [DllImport("user32")] private static extern unsafe bool GetUserObjectInformationW(nint handle, int index, int* value, int length, out int needed);
    [DllImport("kernel32")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32", SetLastError = true)] private static extern bool DuplicateHandle(nint source, nint handle, nint target, out nint copy, uint access, bool inherit, uint options);

    private const uint GenericAll = 0x10000000, SwitchRight = 0x0100;
    private const int UoiName = 2, UoiIo = 6;

    private static readonly object HeldGate = new();
    private static nint _held;

    private readonly object _gate = new();
    private nint _desktop;
    private Process? _process;
    private EventWaitHandle? _lift;
    private NamedPipeServerStream? _link;
    private bool _liftAsked, _passwordAccepted;

    private AccessibilityShortcuts? _shortcuts;

    public bool IsActive { get; private set; }

    /// <summary>Remplacés par les tests : le programme à lancer, et le verrouillage de Windows après un arrêt anormal.</summary>
    internal string Executable { get; init; } = Environment.ProcessPath!;
    internal Action LockSession { get; init; } = () => Native.LockWorkStation();

    /// <summary>Vérifie un mot de passe saisi sur place : null s'il est accepté, sinon l'explication. Sans lui, aucun n'est accepté.</summary>
    public Func<string, Task<string?>>? CheckPassword { get; init; }

    /// <summary>Le clavier ou la souris physiques ont servi pendant que l'écran était affiché.</summary>
    public event Action<InputKind, string?>? InputUsed;

    /// <summary>L'écran vient de se terminer ; appelé hors du fil de l'interface.</summary>
    public event Action<ShieldEnd>? Ended;

    /// <summary>Ce qui empêche de protéger cet ordinateur, quoi qu'on fasse ; null si rien.</summary>
    public static string? Obstacle => WindowsAccount.HasNoPassword
        ? "Le compte Windows de cet ordinateur n'a pas de mot de passe : n'importe qui pourrait rouvrir la session. Ajoutez-en un dans Paramètres > Comptes > Options de connexion, puis rouvrez PerrScale."
        : null;

    /// <summary>Verrouille la session par Windows, quand cet écran ne peut pas la protéger.</summary>
    public void LockWindows() => LockSession();

    /// <summary>Affiche l'écran de verrouillage sur tous les écrans. Renvoie un message en cas d'échec, null sinon.</summary>
    /// <param name="reason">Phrase affichée sur l'écran, par exemple qui a demandé le verrouillage ; null s'il est demandé sur place.</param>
    /// <param name="background">Chemin de l'image de fond ; null pour le fond de secours.</param>
    /// <param name="update">Apparence d'une mise à jour de Windows, jusqu'au premier clic ou à la première touche.</param>
    /// <param name="extras">Fichier de ce que l'écran montre en plus de l'heure, lu à son démarrage ; null pour rien.</param>
    public string? Raise(string? reason, string? background = null, bool update = false, string? extras = null)
    {
        lock (_gate)
        {
            if (IsActive) return null;
            using (var input = InputDesktop.Open())
                if (input is not { Name: "Default" }) return "Cet ordinateur est déjà verrouillé par Windows.";
            if (Obstacle is { } obstacle) return obstacle;

            var name = $"{DesktopPrefix}.{Guid.NewGuid():N}"[..28];
            var desktop = CreateDesktopW(name, 0, 0, 0, GenericAll, 0);
            if (desktop == 0) return "Windows a refusé de créer l'écran de verrouillage : " + new Win32Exception().Message;
            var id = $"{Environment.ProcessId}.{Guid.NewGuid():N}";
            var link = ShieldLink.CreateServer(id);
            var lift = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\PerrScale.Verrou.Lever." + id);
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\PerrScale.Verrou.Pret." + id);

            static string Encoded(string? text) => string.IsNullOrEmpty(text) ? "-" : Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
            var command = new StringBuilder($"\"{Executable}\" {Argument} {Environment.ProcessId} {id} {Encoded(reason)} {Encoded(background)} {(update ? UpdateLook : "-")} {Encoded(extras)}");
            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = @"WinSta0\" + name };
            var shortcuts = AccessibilityShortcuts.Remember(); // l'écran les suspend et les rétablit lui-même, sauf s'il s'arrête anormalement
            if (!CreateProcessW(null, command, 0, 0, false, 0, 0, null, ref startup, out var info))
            {
                var error = new Win32Exception().Message;
                lift.Dispose();
                link.Dispose();
                Native.CloseDesktop(desktop);
                return "L'écran de verrouillage n'a pas pu démarrer : " + error;
            }
            Process process;
            try { process = Process.GetProcessById(info.ProcessId); } // tant que le descripteur est ouvert, le numéro ne peut pas être réattribué
            finally { CloseHandle(info.Thread); CloseHandle(info.Process); }

            (_liftAsked, _passwordAccepted) = (false, false);
            _ = ShieldLink.ServeAsync(link, CheckAsync, (kind, device) => InputUsed?.Invoke(kind, device));

            // Prêt = fenêtres dessinées et bureau affiché : le bureau habituel n'est jamais montré vide ni à moitié couvert.
            using var exited = new ManualResetEvent(false);
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => { try { exited.Set(); } catch (ObjectDisposedException) { } };
            if (process.HasExited) exited.Set();
            if (WaitHandle.WaitAny([ready, exited], 20_000) != 0)
            {
                try { process.Kill(); } catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
                ReturnToDefault();
                shortcuts.Dispose();
                process.Dispose();
                lift.Dispose();
                link.Dispose();
                Native.CloseDesktop(desktop);
                return "L'écran de verrouillage n'a pas pu s'afficher.";
            }
            lock (HeldGate) _held = desktop;
            Seal(desktop);
            (_desktop, _process, _lift, _link, _shortcuts, IsActive) = (desktop, process, lift, link, shortcuts, true);
            _ = process.WaitForExitAsync().ContinueWith(_ => OnExit(process), TaskScheduler.Default);
            return null;
        }
    }

    private async Task<string?> CheckAsync(string password)
    {
        var refusal = CheckPassword is { } check ? await check(password) : "Aucun mot de passe n'est accepté sur cet ordinateur.";
        if (refusal is null) Volatile.Write(ref _passwordAccepted, true);
        return refusal;
    }

    /// <summary>Lève l'écran et rend le bureau habituel.</summary>
    public void Lower()
    {
        Process? process;
        lock (_gate)
        {
            if (!IsActive) return;
            process = _process;
            _liftAsked = true;
            _lift?.Set();
        }
        if (process is null || process.WaitForExit(4000)) return;
        // L'écran ne répond plus : il est fermé de force, et son arrêt anormal verrouille la session par Windows.
        try { process.Kill(); } catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
    }

    private void OnExit(Process process)
    {
        ShieldEnd end;
        lock (_gate)
        {
            if (process != _process) return;
            int code;
            try { code = process.ExitCode; } catch (InvalidOperationException) { code = -1; }
            // Une fin que PerrScale n'a pas permise est un arrêt anormal, quoi qu'en dise le processus.
            end = (ShieldEnd)code switch
            {
                ShieldEnd.Lifted when _liftAsked => ShieldEnd.Lifted,
                ShieldEnd.Password when Volatile.Read(ref _passwordAccepted) => ShieldEnd.Password,
                ShieldEnd.WindowsSignIn => ShieldEnd.WindowsSignIn,
                _ => ShieldEnd.Failed
            };
            if (end == ShieldEnd.Failed) { LockSession(); _shortcuts?.Dispose(); } // jamais de session laissée ouverte par un écran disparu
            ReturnToDefault(); // sans effet si le bureau habituel est déjà affiché, ou tant que Windows est verrouillé
            process.Dispose();
            _lift?.Dispose();
            _link?.Dispose();
            lock (HeldGate) { _held = 0; Native.CloseDesktop(_desktop); }
            (_desktop, _process, _lift, _link, _shortcuts, IsActive) = (0, null, null, null, null, false);
        }
        Ended?.Invoke(end);
    }

    /// <summary>
    /// Ferme le bureau à tous, sauf au système. Les droits se vérifient à l'ouverture : l'écran, déjà dessus, n'est pas touché, et
    /// PerrScale garde le sien par <see cref="OpenHeld"/>.
    /// </summary>
    private static void Seal(nint desktop)
    {
        const int allRights = 0x000F01FF;
        uint dacl = 4;
        var security = new System.Security.AccessControl.RawSecurityDescriptor($"D:P(A;;0x{allRights:X};;;SY)");
        var bytes = new byte[security.BinaryLength];
        security.GetBinaryForm(bytes, 0);
        SetUserObjectSecurity(desktop, ref dacl, bytes);
    }

    /// <summary>Le bureau de verrouillage de ce processus, s'il est affiché : scellé, il ne peut plus être rouvert par son nom. 0 sinon.</summary>
    internal static unsafe nint OpenHeld()
    {
        const uint sameAccess = 2;
        lock (HeldGate)
        {
            int shown;
            if (_held == 0 || !GetUserObjectInformationW(_held, UoiIo, &shown, sizeof(int), out _) || shown == 0) return 0;
            return DuplicateHandle(GetCurrentProcess(), _held, GetCurrentProcess(), out var copy, 0, false, sameAccess) ? copy : 0;
        }
    }

    // ---------------------------------------------------------------- côté écran de verrouillage (processus à part)

    private static unsafe string NameOf(nint desktop)
    {
        var buffer = stackalloc char[64];
        return desktop != 0 && Native.GetUserObjectInformationW(desktop, UoiName, buffer, 128, out _) ? new string(buffer) : "";
    }

    /// <summary>Vrai si ce processus a bien été lancé sur le bureau de verrouillage : ailleurs, il ne doit rien afficher.</summary>
    public static bool OnShieldDesktop => IsShieldDesktop(NameOf(GetThreadDesktop(GetCurrentThreadId())));
    public static bool IsShieldDesktop(string? name) => name?.StartsWith(DesktopPrefix, StringComparison.Ordinal) == true;

    /// <summary>Affiche le bureau de verrouillage. Refusé par Windows tant que son propre écran de connexion est affiché.</summary>
    public static bool TakeInput() => SwitchDesktop(GetThreadDesktop(GetCurrentThreadId()));

    /// <summary>Windows revient au bureau habituel après Ctrl+Alt+Suppr ou un verrouillage : le bureau de verrouillage est aussitôt réaffiché.</summary>
    public static void KeepInput()
    {
        using var input = InputDesktop.Open();
        if (input is { Name: "Default" }) TakeInput();
    }

    public static void ReturnToDefault()
    {
        var normal = OpenDesktopW("Default", 0, false, SwitchRight);
        if (normal == 0) return;
        SwitchDesktop(normal);
        Native.CloseDesktop(normal);
    }

    /// <summary>Nom du bureau Windows affiché, ou null pendant que Windows montre son écran protégé.</summary>
    public static string? InputDesktopName()
    {
        using var input = InputDesktop.Open();
        return input?.Name;
    }
}

/// <summary>
/// Neutralise le clavier, et la souris si demandé, tant que l'objet existe. Sert à l'écran de verrouillage : sur son bureau, seules
/// passent les touches utiles à la saisie du mot de passe et aux boutons ; sur le bureau habituel, s'il réapparaît un instant, rien ne passe.
/// Ctrl+Alt+Suppr n'est jamais concerné : Windows le traite avant tout programme.
/// </summary>
public sealed unsafe class InputBlock : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] private struct KeyInfo { public uint Vk, Scan, Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct Msg { public nint Window; public uint Id; public nint W, L; public uint Time; public int X, Y; }
    private delegate nint HookProc(int code, nint w, nint l);

    [DllImport("user32", SetLastError = true)] private static extern nint SetWindowsHookExW(int id, HookProc proc, nint module, uint thread);
    [DllImport("user32")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32")] private static extern nint CallNextHookEx(nint hook, int code, nint w, nint l);
    [DllImport("user32")] private static extern int GetMessageW(Msg* m, nint window, uint min, uint max);
    [DllImport("user32")] private static extern bool PostThreadMessageW(uint thread, uint id, nint w, nint l);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32")] private static extern nint GetModuleHandleW(nint name);

    private const int LowLevelKeyboard = 13, LowLevelMouse = 14;
    private const uint Quit = 0x12, AltDown = 0x20, Released = 0x80;

    private readonly bool _everything;
    private readonly HookProc _keyboardProc, _mouseProc;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private uint _threadId;

    /// <param name="everything">Vrai : tout le clavier et toute la souris. Faux : le clavier, sauf les touches de <see cref="IsAllowed"/>.</param>
    public InputBlock(bool everything)
    {
        (_everything, _keyboardProc, _mouseProc) = (everything, OnKey, OnMouse);
        _thread = new Thread(Run) { IsBackground = true, Name = "PerrScale verrou (entrées)", Priority = ThreadPriority.Highest };
        _thread.Start();
        _ready.Wait();
    }

    private void Run()
    {
        _threadId = GetCurrentThreadId();
        using var yielded = PhysicalInput.YieldToHook(mouse: _everything); // sans quoi ces filtres ne seraient jamais appelés
        var keyboard = SetWindowsHookExW(LowLevelKeyboard, _keyboardProc, GetModuleHandleW(0), 0);
        var mouse = _everything ? SetWindowsHookExW(LowLevelMouse, _mouseProc, GetModuleHandleW(0), 0) : 0;
        Msg m;
        _ready.Set();
        while (GetMessageW(&m, 0, 0, 0) > 0) { }
        if (keyboard != 0) UnhookWindowsHookEx(keyboard);
        if (mouse != 0) UnhookWindowsHookEx(mouse);
    }

    /// <summary>
    /// Les caractères, et de quoi corriger et valider, sans Ctrl ni Alt. Aucun raccourci ne passe, même inconnu de PerrScale.
    /// AltGr donne accès à « @ » ou « # » : avec lui, seuls les caractères passent. Maj, Ctrl et Alt passent seules : sans effet,
    /// mais Windows en suit l'état pour Ctrl+Alt+Suppr.
    /// </summary>
    internal static bool IsAllowed(uint vk, bool alt, bool control, bool altGr = false) =>
        IsModifier(vk) || (altGr ? IsCharacter(vk) : !alt && !control && (IsCharacter(vk) || IsEditing(vk)));

    /// <summary>Lettres, chiffres, pavé numérique, ponctuation de toutes les dispositions, et caractères envoyés à distance.</summary>
    private static bool IsCharacter(uint vk) => vk is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A or >= 0x60 and <= 0x6F or >= 0xBA and <= 0xC2 or >= 0xDB and <= 0xDF or 0xE2 or 0xE7;

    /// <summary>Retour arrière, Tab, Entrée, Verr. maj, Espace, Fin, Début, flèches, Suppr et Verr. num.</summary>
    private static bool IsEditing(uint vk) => vk is 0x08 or 0x09 or 0x0D or 0x14 or 0x20 or >= 0x23 and <= 0x28 or 0x2E or 0x90;

    private static bool IsModifier(uint vk) => vk is >= 0x10 and <= 0x12 or >= 0xA0 and <= 0xA5;

    private nint OnKey(int code, nint w, nint l)
    {
        if (code < 0) return CallNextHookEx(0, code, w, l);
        var k = *(KeyInfo*)l;
        if ((k.Flags & Released) == 0) PhysicalInput.KeySeenByHook(k.Flags);
        // Un relâchement passe toujours : une touche enfoncée avant le verrou resterait sinon « collée » après lui.
        var allowed = (k.Flags & Released) != 0
            || (_everything ? IsModifier(k.Vk) : IsAllowed(k.Vk, (k.Flags & AltDown) != 0, GetAsyncKeyState(0x11) < 0, GetAsyncKeyState(0xA5) < 0));
        return allowed ? CallNextHookEx(0, code, w, l) : 1;
    }

    /// <summary>Même règle : les boutons relâchés passent, rien d'autre.</summary>
    private nint OnMouse(int code, nint w, nint l) => code < 0 || w is 0x202 or 0x205 or 0x208 or 0x20C ? CallNextHookEx(0, code, w, l) : 1;

    public void Dispose()
    {
        PostThreadMessageW(_threadId, Quit, 0, 0);
        _thread.Join(500);
    }
}
