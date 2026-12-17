using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using PerrScale.Core.Monitoring;

namespace PerrScale.Desktop;

/// <summary>
/// Signale l'utilisation des claviers et souris physiques du bureau où l'objet est créé. Windows indique de quel appareil vient
/// chaque entrée ; celles que simule un programme, PerrScale compris, n'en ont aucun. Le contenu (touches, position) n'est jamais lu.
/// Windows n'appelle plus les filtres de clavier ou de souris d'un programme au premier plan s'il écoute aussi ces appareils : tant
/// qu'un filtre existe (<see cref="YieldToHook"/>), l'écoute s'arrête, et c'est lui qui signale les touches physiques.
/// </summary>
public sealed unsafe class PhysicalInput : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] private struct RawDevice { public ushort Page, Usage; public uint Flags; public nint Target; }
    [StructLayout(LayoutKind.Sequential)] private struct RawDeviceEntry { public nint Device; public uint Type; }
    [StructLayout(LayoutKind.Sequential)] private struct RawHeader { public uint Type, Size; public nint Device, W; }
    [StructLayout(LayoutKind.Sequential)] private struct RawMouse { public ushort Flags; private ushort _pad; public ushort ButtonFlags, ButtonData; public uint RawButtons; public int X, Y; public uint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct Msg { public nint Window; public uint Id; public nint W, L; public uint Time; public int X, Y; }
    private delegate nint WindowProc(nint window, uint message, nint w, nint l);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass { public uint Style; public WindowProc Proc; public int ClassExtra, WindowExtra; public nint Instance, Icon, Cursor, Brush; public string? Menu; public string Name; }

    [DllImport("user32", SetLastError = true)] private static extern bool RegisterRawInputDevices(RawDevice* devices, uint count, int size);
    [DllImport("user32")] private static extern uint GetRawInputData(nint input, uint command, void* data, ref uint size, int header);
    [DllImport("user32")] private static extern uint GetRawInputDeviceList(RawDeviceEntry* list, ref uint count, int size);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint GetRawInputDeviceInfoW(nint device, uint command, void* data, ref uint size);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassW(ref WindowClass c);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateWindowExW(uint ex, string name, string? title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern nint DefWindowProcW(nint window, uint message, nint w, nint l);
    [DllImport("user32")] private static extern int GetMessageW(Msg* m, nint window, uint min, uint max);
    [DllImport("user32")] private static extern nint DispatchMessageW(Msg* m);
    [DllImport("user32")] private static extern bool PostThreadMessageW(uint thread, uint id, nint w, nint l);
    [DllImport("user32")] private static extern bool PostMessageW(nint window, uint message, nint w, nint l);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateFileW(string path, uint access, uint share, nint security, uint mode, uint flags, nint template);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
    [DllImport("hid")] private static extern bool HidD_GetProductString(nint device, char* text, int bytes);

    private const uint TypeMouse = 0, TypeKeyboard = 1, TypeHid = 2, Input = 0xFF, Quit = 0x12;
    private const ushort Pen = 0x02, Touchpad = 0x05, TouchScreen = 0x04, Digitizer = 0x0D;
    private const uint KeySeen = 0x8000;
    private const int MinimumMove = 8; // une souris optique frémit toute seule, de quelques points

    private static readonly ConcurrentDictionary<string, string> Products = new();

    // Windows ne connaît qu'une écoute par programme : son état est donc commun à tout le processus.
    private static readonly object Gate = new();
    private static int _keyboardHooks, _mouseHooks;
    private static nint _target;

    private readonly Action<InputKind, string?> _used;
    private readonly WindowProc _proc;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private readonly Dictionary<nint, (InputKind Kind, string Name)?> _known = [];
    private readonly Dictionary<(InputKind, string?), long> _told = [];
    private (nint Device, long Since, long Distance) _move;
    private uint _threadId;

    /// <param name="used">Appelé au plus une fois par seconde et par appareil, sur un fil dédié. Le nom est null si l'appareil n'est pas connu.</param>
    public PhysicalInput(Action<InputKind, string?> used)
    {
        (_used, _proc) = (used, OnMessage);
        _thread = new Thread(Run) { IsBackground = true, Name = "PerrScale activité sur place" };
        _thread.Start();
        _ready.Wait();
    }

    private void Run()
    {
        _threadId = GetCurrentThreadId();
        var name = "PerrScaleActivite" + _threadId;
        var c = new WindowClass { Proc = _proc, Name = name };
        RegisterClassW(ref c);
        const nint messageOnly = -3;
        var window = CreateWindowExW(0, name, null, 0, 0, 0, 0, 0, messageOnly, 0, 0, 0);
        lock (Gate)
        {
            _target = window;
            foreach (var usage in new[] { Touchpad, TouchScreen, Pen }) Listen(Digitizer, usage, true);
            ListenUnlessHooked();
        }
        _ready.Set();
        Msg m;
        while (GetMessageW(&m, 0, 0, 0) > 0) DispatchMessageW(&m);
        lock (Gate) if (_target == window) _target = 0;
        DestroyWindow(window);
    }

    private static void Listen(ushort page, ushort usage, bool on)
    {
        const uint sink = 0x100, remove = 0x1; // sink : même quand une autre application est au premier plan
        var device = new RawDevice { Page = page, Usage = usage, Flags = on ? sink : remove, Target = on ? _target : 0 };
        RegisterRawInputDevices(&device, 1, sizeof(RawDevice));
    }

    private static void ListenUnlessHooked()
    {
        const ushort generic = 1, mouse = 2, keyboard = 6;
        if (_target == 0) return;
        Listen(generic, keyboard, _keyboardHooks == 0);
        Listen(generic, mouse, _mouseHooks == 0);
    }

    /// <summary>À appeler avant de poser un filtre de clavier (et de souris), et à libérer après l'avoir retiré.</summary>
    internal static IDisposable YieldToHook(bool mouse)
    {
        Change(1);
        return new Yield(() => Change(-1));

        void Change(int by)
        {
            lock (Gate)
            {
                _keyboardHooks += by;
                if (mouse) _mouseHooks += by;
                ListenUnlessHooked();
            }
        }
    }

    private sealed class Yield(Action end) : IDisposable
    {
        private Action? _end = end;
        public void Dispose() => Interlocked.Exchange(ref _end, null)?.Invoke();
    }

    /// <summary>Un filtre vient de voir une touche enfoncée. Rend la main aussitôt ; sans effet si rien n'écoute, ou si la touche est simulée.</summary>
    internal static void KeySeenByHook(uint hookFlags)
    {
        const uint injected = 0x10;
        const int remoteSession = 0x1000; // Bureau à distance : personne sur place
        if ((hookFlags & injected) == 0 && Volatile.Read(ref _target) is var window and not 0 && Native.GetSystemMetrics(remoteSession) == 0) PostMessageW(window, KeySeen, 0, 0);
    }

    private nint OnMessage(nint window, uint message, nint w, nint l)
    {
        if (message == Input) OnInput(l);
        else if (message == KeySeen) Tell(InputKind.Keyboard, null);
        return DefWindowProcW(window, message, w, l);
    }

    private void OnInput(nint input)
    {
        const uint getHeader = 0x10000005, getInput = 0x10000003;
        RawHeader header;
        var size = (uint)sizeof(RawHeader);
        if (GetRawInputData(input, getHeader, &header, ref size, sizeof(RawHeader)) == uint.MaxValue || header.Device == 0) return; // simulée par un programme
        if (!_known.TryGetValue(header.Device, out var device)) _known[header.Device] = device = Describe(header.Device, header.Type);
        if (device is not { } d) return;
        if (header.Type == TypeMouse)
        {
            var buffer = stackalloc byte[sizeof(RawHeader) + sizeof(RawMouse)];
            size = (uint)(sizeof(RawHeader) + sizeof(RawMouse));
            if (GetRawInputData(input, getInput, buffer, ref size, sizeof(RawHeader)) == uint.MaxValue) return;
            var mouse = (RawMouse*)(buffer + sizeof(RawHeader));
            if (mouse->ButtonFlags == 0 && !Moved(header.Device, mouse)) return;
        }
        Tell(d.Kind, d.Name);
    }

    private bool Moved(nint device, RawMouse* mouse)
    {
        const ushort absolute = 1;
        if ((mouse->Flags & absolute) != 0) return true;
        var now = Environment.TickCount64;
        if (_move.Device != device || now - _move.Since > 1000) _move = (device, now, 0);
        _move.Distance += Math.Abs((long)mouse->X) + Math.Abs((long)mouse->Y);
        return _move.Distance >= MinimumMove;
    }

    private void Tell(InputKind kind, string? name)
    {
        var now = Environment.TickCount64;
        if (_told.TryGetValue((kind, name), out var last) && now - last < 1000) return;
        _told[(kind, name)] = now;
        _used(kind, name);
    }

    // ---------------------------------------------------------------- appareils

    /// <summary>Claviers et souris branchés. Un même appareil se présente souvent plusieurs fois à Windows : il n'est compté qu'une fois.</summary>
    public static (InputKind Kind, string Name)[] Connected()
    {
        uint count = 0;
        GetRawInputDeviceList(null, ref count, sizeof(RawDeviceEntry));
        if (count == 0) return [];
        var list = new RawDeviceEntry[count];
        fixed (RawDeviceEntry* p = list)
        {
            var read = GetRawInputDeviceList(p, ref count, sizeof(RawDeviceEntry));
            if (read == uint.MaxValue) return [];
            return [.. list.Take((int)read).Select(d => Describe(d.Device, d.Type)).Where(d => d is not null).Select(d => d!.Value).Distinct()];
        }
    }

    private static (InputKind Kind, string Name)? Describe(nint device, uint type)
    {
        const uint getName = 0x20000007, getInfo = 0x2000000B;
        var buffer = stackalloc char[512];
        uint length = 512;
        if (GetRawInputDeviceInfoW(device, getName, buffer, ref length) is 0 or uint.MaxValue) return null;
        var path = new string(buffer);
        if (path.Contains("RDP_", StringComparison.OrdinalIgnoreCase)) return null; // Bureau à distance : personne sur place
        var (kind, label) = (type == TypeKeyboard ? InputKind.Keyboard : InputKind.Mouse, type == TypeKeyboard ? "Clavier" : "Souris");
        if (type == TypeHid)
        {
            var info = stackalloc uint[8]; // taille, type, fabricant, produit, version, puis page et usage sur 16 bits
            info[0] = 32;
            uint size = 32;
            if (GetRawInputDeviceInfoW(device, getInfo, info, ref size) is 0 or uint.MaxValue) return null;
            var (page, usage) = ((ushort)(info[5] & 0xFFFF), (ushort)(info[5] >> 16));
            if (page != Digitizer || usage is not (Touchpad or TouchScreen or Pen)) return null;
            label = usage switch { Touchpad => "Pavé tactile", Pen => "Stylet", _ => "Écran tactile" };
        }
        var product = Products.GetOrAdd(path, Product);
        return (kind, product.Length == 0 ? label : product);
    }

    /// <summary>Nom donné par le fabricant, ou vide.</summary>
    private static string Product(string path)
    {
        const uint shareAll = 3, openExisting = 3;
        var handle = CreateFileW(path, 0, shareAll, 0, openExisting, 0, 0); // aucun droit de lecture : seulement ses informations
        if (handle is 0 or -1) return "";
        try
        {
            var text = stackalloc char[128];
            return HidD_GetProductString(handle, text, 254) ? new string(text).Trim() : "";
        }
        finally { CloseHandle(handle); }
    }

    public void Dispose()
    {
        PostThreadMessageW(_threadId, Quit, 0, 0);
        _thread.Join(500);
    }
}

/// <summary>Suivi de l'utilisation sur place, unique dans le processus : Windows n'envoie ces signaux qu'à une fenêtre par programme.</summary>
public sealed class ActivityWatch
{
    private static readonly Lazy<ActivityWatch> Instance = new(() => new ActivityWatch());
    private readonly ActivityLog _log = new();
    private readonly PhysicalInput _input;

    private ActivityWatch() => _input = new PhysicalInput((kind, name) =>
    {
        _log.Record(kind, name, shielded: false);
        Used?.Invoke(kind, name);
    });

    /// <summary>Un clavier ou une souris physiques viennent de servir sur le bureau habituel. Appelé sur un fil dédié.</summary>
    public event Action<InputKind, string?>? Used;

    /// <summary>Le suivi commence au premier appel.</summary>
    public static ActivityWatch Shared => Instance.Value;
    public int Version => _log.Version;
    public ActivityReport Report() => _log.Report(PhysicalInput.Connected());

    /// <summary>Utilisation constatée sur l'écran de verrouillage PerrScale, qui la voit depuis son propre bureau.</summary>
    public void RecordShielded(InputKind kind, string? device) => _log.Record(kind, device, shielded: true);
}

/// <summary>Envoie un relevé au début, puis à chaque nouvelle utilisation, au plus une fois par seconde.</summary>
public sealed class ActivityMonitor : IDisposable
{
    private readonly ManualResetEventSlim _stop = new();

    public ActivityMonitor(Action<ActivityReport> report)
    {
        new Thread(() =>
        {
            var watch = ActivityWatch.Shared;
            int? sent = null;
            do
            {
                var version = watch.Version;
                if (version == sent) continue;
                try { report(watch.Report()); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { return; }
                sent = version;
            } while (!_stop.Wait(1000));
        }) { IsBackground = true, Name = "PerrScale activité (envoi)", Priority = ThreadPriority.BelowNormal }.Start();
    }

    public void Dispose() => _stop.Set();
}
