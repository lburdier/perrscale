using System.Collections.Concurrent;
using PerrScale.Core.Protocol;

namespace PerrScale.Desktop;

/// <summary>
/// Rejoue clavier et souris dans l'ordre reçu. Retient les touches enfoncées pour les relâcher si la connexion tombe :
/// un Ctrl ou un clic ne reste jamais « collé » sur la machine distante.
/// </summary>
public sealed unsafe class InputInjector : IDisposable
{
    /// <summary>Marque nos événements, pour que le contrôleur ne les renvoie pas en boucle s'il tourne sur la même machine.</summary>
    public const nint Signature = 0x5053_434C;

    private readonly BlockingCollection<Action> _queue = new(4096);
    private readonly Thread _thread;
    private readonly HashSet<(ushort Scan, ushort Vk, bool Extended)> _keysDown = [];
    private readonly HashSet<MouseButtonId> _buttonsDown = [];
    private volatile MonitorInfo _view = new(0, "", 0, 0, 1, 1, true);
    private string? _attached;

    private readonly Func<bool>? _allowed;

    /// <param name="allowed">Vérifié avant chaque action ; quand il refuse, rien n'est rejoué.</param>
    public InputInjector(Func<bool>? allowed = null)
    {
        _allowed = allowed;
        _thread = new Thread(Run) { IsBackground = true, Name = "PerrScale entrées", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Écran affiché par le contrôleur : sert à convertir ses coordonnées.</summary>
    public MonitorInfo View { set => _view = value; }

    public void Mouse(MouseMessage m) => Post(() => Inject(m));
    public void Key(KeyMessage k) => Post(() => Inject(k));
    public void ReleaseAll() => Post(Release);

    /// <summary>Touche désignée par son code virtuel, sans dépendre de la disposition du clavier ; <paramref name="guard"/> est vérifié juste avant.</summary>
    public void Press(Func<bool> guard, params ushort[] keys) => Post(() =>
    {
        if (!guard()) return;
        foreach (var k in keys) SendKey(0, k, 0);
        foreach (var k in keys.Reverse()) SendKey(0, k, Native.KEY_UP);
    });

    public void TypeText(string text, Func<bool>? guard = null) => Post(() =>
    {
        if (guard?.Invoke() == false) return;
        foreach (var c in text.Replace("\r\n", "\n"))
        {
            if (c == '\n') { SendKey(0x1C, 0x0D, 0); SendKey(0x1C, 0x0D, Native.KEY_UP); continue; }
            Send(new Native.INPUT { Type = 1, U = { Keyboard = new() { Scan = c, Flags = Native.KEY_UNICODE, Extra = Signature } } });
            Send(new Native.INPUT { Type = 1, U = { Keyboard = new() { Scan = c, Flags = Native.KEY_UNICODE | Native.KEY_UP, Extra = Signature } } });
        }
    });

    private void Post(Action action)
    {
        try { _queue.TryAdd(action); } catch (InvalidOperationException) { }
    }

    private void Run()
    {
        Native.SetThreadDpiAwarenessContext(Native.DPI_AWARENESS_PER_MONITOR_V2);
        foreach (var action in _queue.GetConsumingEnumerable())
        {
            FollowDesktop();
            if (_allowed?.Invoke() != false) action();
        }
        Release();
    }

    private void FollowDesktop()
    {
        using var desktop = InputDesktop.Open();
        if (desktop is null || desktop.Name == _attached) return;
        if (desktop.Attach()) _attached = desktop.Name;
    }

    private void Inject(MouseMessage m)
    {
        var v = _view;
        double x = v.X + m.X / 65535.0 * (v.Width - 1), y = v.Y + m.Y / 65535.0 * (v.Height - 1);
        int vx = Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN), vy = Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN);
        int vw = Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN), vh = Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN);
        var input = new Native.MOUSEINPUT
        {
            // +0,5 pixel : Windows tronque lors de la conversion inverse.
            X = (int)((x - vx + 0.5) * 65536 / Math.Max(1, vw)),
            Y = (int)((y - vy + 0.5) * 65536 / Math.Max(1, vh)),
            Flags = Native.MOUSE_MOVE | Native.MOUSE_ABSOLUTE | Native.MOUSE_VIRTUALDESK,
            Extra = Signature
        };
        switch (m.Kind)
        {
            case MouseKind.Button:
                if (m.Down) _buttonsDown.Add(m.Button); else _buttonsDown.Remove(m.Button);
                input.Flags |= ButtonFlag(m.Button, m.Down);
                input.Data = m.Button switch { MouseButtonId.X1 => 1, MouseButtonId.X2 => 2, _ => 0 };
                break;
            case MouseKind.Wheel: input.Flags |= Native.MOUSE_WHEEL; input.Data = m.Delta; break;
            case MouseKind.HorizontalWheel: input.Flags |= Native.MOUSE_HWHEEL; input.Data = m.Delta; break;
        }
        Send(new Native.INPUT { Type = 0, U = { Mouse = input } });
    }

    private static uint ButtonFlag(MouseButtonId b, bool down) => b switch
    {
        MouseButtonId.Left => down ? Native.MOUSE_LEFTDOWN : Native.MOUSE_LEFTUP,
        MouseButtonId.Right => down ? Native.MOUSE_RIGHTDOWN : Native.MOUSE_RIGHTUP,
        MouseButtonId.Middle => down ? Native.MOUSE_MIDDLEDOWN : Native.MOUSE_MIDDLEUP,
        _ => down ? Native.MOUSE_XDOWN : Native.MOUSE_XUP
    };

    private void Inject(KeyMessage k)
    {
        var key = (k.ScanCode, k.VirtualKey, k.Extended);
        if (k.Down) _keysDown.Add(key); else _keysDown.Remove(key);
        SendKey(k.ScanCode, k.VirtualKey, (k.Down ? 0 : Native.KEY_UP) | (k.Extended ? Native.KEY_EXTENDED : 0));
    }

    private static void SendKey(ushort scan, ushort vk, uint flags) => Send(new Native.INPUT
    {
        Type = 1,
        U = { Keyboard = new() { Scan = scan, Vk = scan == 0 ? vk : (ushort)0, Flags = flags | (scan == 0 ? 0 : Native.KEY_SCANCODE), Extra = Signature } }
    });

    private static void Send(Native.INPUT input) => Native.SendInput(1, &input, sizeof(Native.INPUT));

    private void Release()
    {
        foreach (var (scan, vk, extended) in _keysDown) SendKey(scan, vk, Native.KEY_UP | (extended ? Native.KEY_EXTENDED : 0));
        foreach (var b in _buttonsDown)
            Send(new Native.INPUT { Type = 0, U = { Mouse = new() { Flags = ButtonFlag(b, false), Data = b switch { MouseButtonId.X1 => 1, MouseButtonId.X2 => 2, _ => 0 }, Extra = Signature } } });
        _keysDown.Clear();
        _buttonsDown.Clear();
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _thread.Join(1000);
    }
}
