using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PerrScale.Core.Protocol;
using PerrScale.Core.Transport;
using PerrScale.Desktop;
using PerrScale.Host;
using PerrScale.Service;

namespace PerrScale.Tests;

/// <summary>Le mécanisme du service, avec le vrai PerrScale.exe, mais lancé sous le compte courant plutôt que SYSTEM.</summary>
[Trait("Category", "Bureau")]
public class WorkerTests
{
    private static string AppPath => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/PerrScale.App/bin",
        new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net8.0-windows/win-x64/PerrScale.exe"));

    [Fact]
    public async Task La_session_distante_survit_au_changement_de_session_Windows()
    {
        var launched = new ConcurrentQueue<(uint Session, int Process)>();
        uint active = 1;
        await using var supervisor = new WorkerSupervisor((session, pipe) =>
        {
            var p = Process.Start(AppPath, ["--worker", pipe]);
            launched.Enqueue((session, p.Id));
            return p.Id;
        }, () => active);
        Assert.Empty(launched); // aucun processus tant que personne n'est connecté

        var received = new ConcurrentQueue<MessageType>();
        IDesktopSession? session = null;
        session = supervisor.CreateSession(new SessionContext(1, "123456789012", "Test", async (_, type, body) =>
        {
            received.Enqueue(type);
            if (type == MessageType.VideoFrame) await session!.HandleAsync(MessageType.FrameAck, BitConverter.GetBytes(VideoFrame.Read(body).Id));
        }));
        session.Start();
        await UntilAsync(() => received.Contains(MessageType.VideoFrame));
        Assert.Contains(MessageType.ScreenInfo, received);

        // Verrouillage ou fermeture de session : Windows affiche une autre session, le processus de bureau doit y suivre.
        received.Clear();
        active = 2;
        supervisor.SessionChanged();
        await UntilAsync(() => launched.Count == 2 && received.Contains(MessageType.VideoFrame));
        Assert.Equal([1u, 2u], launched.Select(l => l.Session));
        Assert.Contains(MessageType.DesktopState, received); // le contrôleur est prévenu
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(launched.First().Process)); // l'ancien est bien arrêté

        await session.DisposeAsync();
        await supervisor.DisposeAsync();
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(launched.Last().Process));
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(25), "délai dépassé");
            await Task.Delay(50);
        }
    }
}

/// <summary>Injection réelle, limitée à F24 (sans effet) et à un aller-retour du pointeur.</summary>
[Collection("Entrées réelles")]
[Trait("Category", "Bureau")]
public class InjectionTests
{
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] private static extern bool GetCursorPos(out Point p);
    [DllImport("user32")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] private static extern nint SetThreadDpiAwarenessContext(nint context);

    private static bool IsDown => (GetAsyncKeyState(0x87) & 0x8000) != 0;

    [Fact]
    public void Une_touche_oubliee_est_relachee_a_la_deconnexion()
    {
        using (var input = new InputInjector())
        {
            input.Key(new KeyMessage(0x76, 0x87, false, true));
            Assert.True(SpinWait.SpinUntil(() => IsDown, 3000));
        } // connexion perdue touche enfoncée
        Assert.True(SpinWait.SpinUntil(() => !IsDown, 3000));
    }

    [DllImport("user32")] private static extern void keybd_event(byte vk, byte scan, uint flags, nint extra);

    [Fact]
    public void Le_capteur_clavier_transmet_la_touche_sans_la_laisser_agir_ici()
    {
        var keys = new ConcurrentQueue<KeyMessage>();
        using (new KeyboardHook(keys.Enqueue, () => { }, captureSystemKeys: true))
        {
            keybd_event(0x87, 0x76, 0, 0);
            Assert.True(SpinWait.SpinUntil(() => keys.Contains(new KeyMessage(0x76, 0x87, false, true)), 3000));
            Assert.False(IsDown); // interceptée
            keybd_event(0x87, 0x76, 2, 0);
            Assert.True(SpinWait.SpinUntil(() => keys.Contains(new KeyMessage(0x76, 0x87, false, false)), 3000));

            // Nos propres frappes rejouées passent, sinon un contrôle en boucle sur la même machine tournerait à vide.
            var seen = keys.Count;
            using var input = new InputInjector();
            input.Key(new KeyMessage(0x76, 0x87, false, true));
            Assert.True(SpinWait.SpinUntil(() => IsDown, 3000));
            Assert.Equal(seen, keys.Count);
        }
        Assert.True(SpinWait.SpinUntil(() => !IsDown, 3000));
    }

    [StructLayout(LayoutKind.Sequential)] private struct Message { public nint Window; public uint Id; public nint W, L; public uint Time; public int X, Y; }
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(uint ex, string name, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern bool PeekMessageW(out Message m, nint window, uint min, uint max, uint remove);
    [DllImport("user32")] private static extern nint DispatchMessageW(ref Message m);

    [StructLayout(LayoutKind.Sequential)] private struct RawDevice { public ushort Page, Usage; public uint Flags; public nint Target; }
    [DllImport("user32", SetLastError = true)] private static extern uint GetRegisteredRawInputDevices([Out] RawDevice[]? devices, ref uint count, int size);

    private static bool WatchesKeyboard()
    {
        uint count = 16;
        var devices = new RawDevice[count];
        var read = GetRegisteredRawInputDevices(devices, ref count, Marshal.SizeOf<RawDevice>());
        return read != uint.MaxValue && devices.Take((int)read).Any(d => d is { Page: 1, Usage: 6 });
    }

    /// <summary>
    /// Comme dans une vraie session : la fenêtre au premier plan est celle du programme qui capte le clavier. Windows n'appelle plus
    /// cette capture si le même programme écoute aussi les claviers physiques.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Le_capteur_clavier_marche_dans_sa_propre_fenetre(bool watched)
    {
        using var physical = watched ? new PhysicalInput((_, _) => { }) : null;
        var keys = new ConcurrentQueue<KeyMessage>();
        var (stop, front) = (false, false);
        var thread = new Thread(() =>
        {
            const uint popupVisible = 0x90000000;
            var window = CreateWindowExW(0, "STATIC", "Essai du clavier", popupVisible, 0, 0, 300, 100, 0, 0, 0, 0);
            while (!Volatile.Read(ref stop))
            {
                if (GetForegroundWindow() != window) { keybd_event(0x87, 0x76, 0, InputInjector.Signature); keybd_event(0x87, 0x76, 2, InputInjector.Signature); SetForegroundWindow(window); }
                Volatile.Write(ref front, GetForegroundWindow() == window);
                while (PeekMessageW(out var m, 0, 0, 0, 1)) DispatchMessageW(ref m);
                Thread.Sleep(5);
            }
            DestroyWindow(window);
        });
        thread.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref front), 5000), "la fenêtre n'est pas passée au premier plan");
            Assert.Equal(watched, WatchesKeyboard());
            using var hook = new KeyboardHook(keys.Enqueue, () => { }, captureSystemKeys: true);
            for (var i = 0; i < 5; i++) { keybd_event(0x86, 0x6E, 0, 0); keybd_event(0x86, 0x6E, 2, 0); Thread.Sleep(50); }
            Thread.Sleep(200);
            Assert.True(Volatile.Read(ref front));
            Assert.Equal(5, keys.Count(k => k is { VirtualKey: 0x86, Down: true }));
            hook.Dispose();
            Assert.Equal(watched, WatchesKeyboard()); // la surveillance reprend après la capture
        }
        finally { Volatile.Write(ref stop, true); thread.Join(); }
    }

    [Fact]
    public void Le_pointeur_atteint_la_position_demandee()
    {
        SetThreadDpiAwarenessContext(-4);
        var screen = Monitors.Enumerate().First(m => m.Primary);
        GetCursorPos(out var before);
        using var input = new InputInjector { View = screen };
        try
        {
            // Plusieurs essais : la personne devant l'écran peut bouger la souris au même moment.
            for (var attempt = 0; attempt < 5; attempt++)
            {
                input.Mouse(new MouseMessage(MouseKind.Move, MouseButtonId.Left, false, 16384, 49151, 0));
                if (SpinWait.SpinUntil(() => GetCursorPos(out var p) && Math.Abs(p.X - screen.X - screen.Width * 0.25) < 3 && Math.Abs(p.Y - screen.Y - screen.Height * 0.75) < 3, 400)) return;
            }
            Assert.Fail("Le pointeur n'a pas atteint sa cible.");
        }
        finally { SetCursorPos(before.X, before.Y); }
    }
}
