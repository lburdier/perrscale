using System.Runtime.InteropServices;
using PerrScale.Core.Protocol;

namespace PerrScale.Desktop;

/// <summary>
/// Capte le clavier tant qu'une fenêtre de contrôle est active, pour que la touche Windows, Alt+Tab, etc. agissent sur
/// l'ordinateur distant. Actif uniquement pendant ce temps ; aucune frappe n'est conservée.
/// Tourne sur son propre fil : Windows exige une réponse rapide, même quand l'affichage est occupé.
/// </summary>
public sealed unsafe class KeyboardHook : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] private struct KeyInfo { public uint Vk, Scan, Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct Msg { public nint Window; public uint Id; public nint W, L; public uint Time; public int X, Y; }
    private delegate nint HookProc(int code, nint w, nint l);

    [DllImport("user32", SetLastError = true)] private static extern nint SetWindowsHookExW(int id, HookProc proc, nint module, uint thread);
    [DllImport("user32")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32")] private static extern nint CallNextHookEx(nint hook, int code, nint w, nint l);
    [DllImport("user32")] private static extern int GetMessageW(Msg* m, nint window, uint min, uint max);
    [DllImport("user32")] private static extern bool PostThreadMessageW(uint thread, uint id, nint w, nint l);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32")] private static extern nint GetModuleHandleW(nint name);

    private const int LowLevelKeyboard = 13;
    private const uint Quit = 0x12, Extended = 0x01, AltDown = 0x20, Up = 0x80;
    private const uint Tab = 0x09, Enter = 0x0D, Escape = 0x1B, Space = 0x20, LeftWin = 0x5B, RightWin = 0x5C, Delete = 0x2E;

    private readonly Action<KeyMessage> _key;
    private readonly Action _toggleFullScreen;
    private readonly HookProc _proc;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private readonly HashSet<(uint Vk, uint Scan)> _captured = [];
    private nint _hook;
    private uint _threadId;

    public KeyboardHook(Action<KeyMessage> key, Action toggleFullScreen, bool captureSystemKeys)
    {
        (_key, _toggleFullScreen, CaptureSystemKeys, _proc) = (key, toggleFullScreen, captureSystemKeys, OnKey);
        _thread = new Thread(Run) { IsBackground = true, Name = "PerrScale clavier", Priority = ThreadPriority.Highest };
        _thread.Start();
        _ready.Wait();
    }

    /// <summary>Faux : touche Windows, Alt+Tab et Ctrl+Échap restent sur cet ordinateur.</summary>
    public volatile bool CaptureSystemKeys;

    private void Run()
    {
        _threadId = GetCurrentThreadId();
        using var yielded = PhysicalInput.YieldToHook(mouse: false); // sans quoi ce filtre ne serait jamais appelé
        _hook = SetWindowsHookExW(LowLevelKeyboard, _proc, GetModuleHandleW(0), 0);
        Msg m;
        _ready.Set();
        while (GetMessageW(&m, 0, 0, 0) > 0) { }
        if (_hook != 0) UnhookWindowsHookEx(_hook);
    }

    private bool IsDown(uint vk) => _captured.Any(k => k.Vk == vk);
    private bool Control => IsDown(0xA2) || IsDown(0xA3);
    private bool Alt => IsDown(0xA4) || IsDown(0xA5);

    private nint OnKey(int code, nint w, nint l)
    {
        if (code < 0) return CallNextHookEx(_hook, code, w, l);
        var k = *(KeyInfo*)l;
        if (k.Extra == InputInjector.Signature) return CallNextHookEx(_hook, code, w, l); // rejouée par nous sur cette même machine
        const uint fakeControl = 0x21D; // Ctrl fictif que Windows ajoute devant AltGr : l'autre machine l'ajoutera elle-même
        if (k.Scan == fakeControl) return 1;

        var id = (k.Vk, k.Scan);
        if ((k.Flags & Up) != 0)
        {
            // Le relâchement suit l'enfoncement : une touche enfoncée avant la capture doit se relâcher ici.
            if (!_captured.Remove(id)) return CallNextHookEx(_hook, code, w, l);
            Send(k, down: false);
            return 1;
        }

        PhysicalInput.KeySeenByHook(k.Flags);
        var alt = Alt || (k.Flags & AltDown) != 0;
        if (k.Vk == Enter && Control && alt) { _toggleFullScreen(); return 1; }
        var system = k.Vk is LeftWin or RightWin || alt && k.Vk is Tab or Escape or Space || Control && k.Vk == Escape;
        if (system && !CaptureSystemKeys) return CallNextHookEx(_hook, code, w, l);
        if (k.Vk == Delete && Control && alt) return CallNextHookEx(_hook, code, w, l); // toujours traité par le Windows local

        _captured.Add(id);
        Send(k, down: true);
        return 1;
    }

    private void Send(in KeyInfo k, bool down) => _key(new KeyMessage((ushort)k.Scan, (ushort)k.Vk, (k.Flags & Extended) != 0, down));

    public void Dispose()
    {
        PostThreadMessageW(_threadId, Quit, 0, 0);
        _thread.Join(500);
    }
}
