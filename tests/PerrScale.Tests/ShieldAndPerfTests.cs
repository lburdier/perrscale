using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using PerrScale.Core.Monitoring;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;
using PerrScale.Core.Transport;
using PerrScale.Desktop;
using PerrScale.Desktop.Capture;
using PerrScale.Host;
using Xunit.Abstractions;

namespace PerrScale.Tests;

/// <summary>Écran de verrouillage PerrScale : droits, compatibilité avec les versions précédentes, touches neutralisées.</summary>
public class ShieldTests
{
    [Fact]
    public void L_apparence_voyage_et_un_controleur_ancien_laisse_choisir_l_hote()
    {
        Assert.Equal(ShieldStyle.Default, Json.Read<ShieldRequest>(Encoding.UTF8.GetBytes("{\"on\":true}")).Style);
        Assert.Equal(ShieldStyle.Update, Json.Read<ShieldRequest>(Json.Write(new ShieldRequest(true) { Style = ShieldStyle.Update })).Style);
    }

    [Fact]
    public void Le_verrou_exige_le_droit_clavier_et_souris()
    {
        var body = Json.Write(new ShieldRequest(true));
        Assert.True(PermissionGate.AllowsIncoming(MessageType.Shield, body, SessionPermissions.ControlInput));
        Assert.False(PermissionGate.AllowsIncoming(MessageType.Shield, body, SessionPermissions.ViewScreen | SessionPermissions.Power | SessionPermissions.Clipboard));
    }

    [Fact]
    public void Un_hote_ancien_n_annonce_pas_le_verrou()
    {
        // Ce qu'envoie un hôte 1.0.5 : sans les nouveaux champs, rien n'est proposé au contrôleur.
        var old = Json.Read<DesktopState>(Encoding.UTF8.GetBytes("""{"status":"Normal","canUnlock":false}"""));
        Assert.False(old.CanShield);
        Assert.False(old.Shielded);

        var state = Json.Read<DesktopState>(Json.Write(new DesktopState(DesktopStatus.Normal) { CanShield = true, Shielded = true }));
        Assert.True(state is { CanShield: true, Shielded: true, Status: DesktopStatus.Normal });
    }

    [Fact]
    public async Task Sans_ecran_de_verrouillage_la_demande_est_ignoree_et_rien_n_est_annonce()
    {
        // Mode service ou aide de déverrouillage : aucune réponse, et l'état du bureau ne propose pas le verrou.
        var sent = new List<(MessageType Type, byte[] Body)>();
        await using var session = new DesktopSession((_, type, body) => { lock (sent) sent.Add((type, body.ToArray())); return default; });
        await session.HandleAsync(MessageType.Shield, Json.Write(new ShieldRequest(true)));
        lock (sent) Assert.DoesNotContain(sent, m => m.Type == MessageType.ShieldResult);
    }

    [Fact]
    public async Task La_reponse_du_verrou_revient_au_controleur()
    {
        var sent = new List<(MessageType Type, byte[] Body)>();
        var asked = new List<bool>();
        await using var session = new DesktopSession((_, type, body) => { lock (sent) sent.Add((type, body.ToArray())); return default; },
            new DesktopSessionOptions { Shield = r => { asked.Add(r.On); return r.On ? "refusé pour l'essai" : null; } });
        await session.HandleAsync(MessageType.Shield, Json.Write(new ShieldRequest(true)));
        await session.HandleAsync(MessageType.Shield, Json.Write(new ShieldRequest(false)));
        Assert.Equal([true, false], asked);
        ShieldResult[] results;
        lock (sent) results = [.. sent.Where(m => m.Type == MessageType.ShieldResult).Select(m => Json.Read<ShieldResult>(m.Body))];
        Assert.Equal([new ShieldResult(true, false, "refusé pour l'essai"), new ShieldResult(false, true)], results);
    }

    [Fact]
    public async Task La_garde_se_demande_a_distance_et_seul_un_refus_revient()
    {
        var body = Json.Write(new ShieldWatchRequest(true));
        Assert.True(PermissionGate.AllowsIncoming(MessageType.ShieldWatch, body, SessionPermissions.ControlInput));
        Assert.False(PermissionGate.AllowsIncoming(MessageType.ShieldWatch, body, SessionPermissions.ViewScreen | SessionPermissions.Power));
        Assert.Equal(56, (int)MessageType.ShieldWatch); // les valeurs voyagent sur le réseau
        Assert.False(Json.Read<DesktopState>(Encoding.UTF8.GetBytes("{\"status\":\"Normal\"}")).ShieldWatching);

        var sent = new List<(MessageType Type, byte[] Body)>();
        string? refusal = null;
        bool? asked = null;
        await using var session = new DesktopSession((_, type, b) => { lock (sent) sent.Add((type, b.ToArray())); return default; },
            new DesktopSessionOptions { WatchInput = on => { asked = on; return refusal; } });
        await session.HandleAsync(MessageType.ShieldWatch, body);
        Assert.True(asked);
        lock (sent) Assert.DoesNotContain(sent, m => m.Type == MessageType.ShieldResult);

        refusal = "pas accepté";
        await session.HandleAsync(MessageType.ShieldWatch, body);
        lock (sent) Assert.Equal(new ShieldResult(true, false, "pas accepté"), Json.Read<ShieldResult>(sent.Single(m => m.Type == MessageType.ShieldResult).Body));
    }

    [Theory]
    [InlineData(0x09, false, false, true)]  // Tab, Entrée, Espace, flèches : de quoi se servir des deux boutons
    [InlineData(0x0D, false, false, true)]
    [InlineData(0x20, false, false, true)]
    [InlineData(0x25, false, false, true)]
    [InlineData(0xA0, false, false, true)]  // Maj seule
    [InlineData(0x41, false, false, true)]  // lettres, chiffres et correction : pour le mot de passe
    [InlineData(0x31, false, false, true)]
    [InlineData(0x08, false, false, true)]
    [InlineData(0x5B, false, false, false)] // touche Windows
    [InlineData(0x5C, false, false, false)]
    [InlineData(0x5D, false, false, false)] // touche de menu
    [InlineData(0x09, true, false, false)]  // Alt+Tab
    [InlineData(0x73, true, false, false)]  // Alt+F4
    [InlineData(0x20, true, false, false)]  // Alt+Espace
    [InlineData(0x1B, true, false, false)]  // Alt+Échap
    [InlineData(0x1B, false, true, false)]  // Ctrl+Échap, Ctrl+Maj+Échap
    [InlineData(0x2C, false, false, false)] // Impr. écran
    [InlineData(0x70, false, false, false)] // F1
    [InlineData(0x41, false, true, false)]  // Ctrl+lettre
    [InlineData(0x41, true, true, false)]   // Ctrl+Alt+lettre : raccourci d'un autre programme
    public void Seules_passent_les_touches_utiles(uint key, bool alt, bool control, bool allowed) =>
        Assert.Equal(allowed, InputBlock.IsAllowed(key, alt, control));

    [Fact]
    public void AltGr_donne_les_caracteres_mais_aucun_raccourci()
    {
        Assert.True(InputBlock.IsAllowed(0x30, alt: true, control: true, altGr: true)); // « @ » sur un clavier français
        Assert.False(InputBlock.IsAllowed(0x73, alt: true, control: true, altGr: true));
        Assert.False(InputBlock.IsAllowed(0x09, alt: true, control: true, altGr: true));
    }

    [Fact]
    public void Le_verrou_n_est_pret_qu_avec_l_accord_et_un_mot_de_passe()
    {
        var permanent = PasswordVerifier.Create("mot de passe permanent", 1000);
        var own = PasswordVerifier.Create("mot de passe du verrou", 1000);
        Assert.False(new HostConfig { UnattendedPassword = permanent }.ShieldReady);           // jamais accepté
        Assert.False(new HostConfig { ShieldAccepted = true }.ShieldReady);                    // rien pour le lever sur place
        Assert.True(new HostConfig { ShieldAccepted = true, ShieldPassword = own }.ShieldReady);
        var both = new HostConfig { ShieldAccepted = true, ShieldPassword = own, UnattendedPassword = permanent };
        Assert.Same(permanent, both.ShieldVerifier);

        var saved = Json.Read<HostConfig>(Json.Write(both));
        Assert.True(saved.ShieldReady);
        Assert.True(saved.ShieldVerifier!.Matches("mot de passe permanent"));
        Assert.False(saved.ShieldVerifier.Matches("mot de passe du verrou"));
        Assert.False(saved.ShieldVerifier.Matches(""));
    }

    [Fact]
    public void L_ecran_de_verrouillage_refuse_de_se_lancer_hors_de_son_bureau()
    {
        // Les tests tournent sur le bureau habituel, ou sur aucun : jamais sur celui du verrou.
        Assert.False(ScreenShield.OnShieldDesktop);
    }
}

[CollectionDefinition("Verrou", DisableParallelization = true)]
public class ShieldCollection;

/// <summary>Le vrai écran de verrouillage, affiché quelques secondes sur tous les écrans de cet ordinateur. Ne verrouille jamais Windows.</summary>
[Collection("Verrou"), Trait("Category", "Bureau")]
public class ShieldScreenTests(ITestOutputHelper output)
{
    private delegate bool EnumProc(nint window, nint data);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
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
    [DllImport("user32")] private static extern bool EnumWindows(EnumProc proc, nint data);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32")] private static extern bool PostMessageW(nint window, uint message, nint w, nint l);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? application, StringBuilder command, nint a, nint b, bool inherit, uint flags, nint environment, string? directory, ref StartupInfo startup, out ProcessInfo info);

    [DllImport("kernel32")] private static extern uint WaitForSingleObject(nint handle, uint milliseconds);
    [DllImport("kernel32")] private static extern bool TerminateProcess(nint process, uint code);
    [DllImport("kernel32")] private static extern bool GetExitCodeProcess(nint process, out uint code);

    /// <summary>L'application compilée avec les tests, ou celle de PERRSCALE_EXE : pour essayer l'exécutable à distribuer.</summary>
    private static string AppPath => Environment.GetEnvironmentVariable("PERRSCALE_EXE") ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/PerrScale.App/bin",
        new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net8.0-windows/win-x64/PerrScale.exe"));

    private int _locked;
    private readonly ManualResetEventSlim _done = new();
    private ShieldEnd? _end;

    private readonly List<string> _typed = [];

    private ScreenShield NewShield()
    {
        var shield = new ScreenShield { Executable = AppPath, CheckPassword = p => { _typed.Add(p); return Task.FromResult(p == "Bon mot 2 passe!" ? null : "Mot de passe incorrect (essai)."); }, LockSession = () => Interlocked.Increment(ref _locked) };
        shield.Ended += e => { _end = e; _done.Set(); };
        return shield;
    }

    /// <summary>Un fil neuf, rattaché au bureau affiché : on y voit les mêmes fenêtres que la personne devant l'écran.</summary>
    private static void OnShownDesktop(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var desktop = InputDesktop.Open();
                Assert.True(desktop!.Attach());
                Native.SetThreadDpiAwarenessContext(Native.DPI_AWARENESS_PER_MONITOR_V2);
                action();
            }
            catch (Exception e) { failure = e; }
        });
        thread.Start();
        thread.Join();
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint window, StringBuilder name, int length);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint window, StringBuilder text, int length);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLong(nint window, int index);
    private static string Describe(nint window)
    {
        var (name, text) = (new StringBuilder(256), new StringBuilder(256));
        GetClassNameW(window, name, 256);
        GetWindowTextW(window, text, 256);
        return $"« {name} » « {text} » style étendu {GetWindowLong(window, -20):X}";
    }

    private static List<(nint Handle, int Process, Rect Area)> Visible()
    {
        var found = new List<(nint, int, Rect)>();
        EnumWindows((w, _) =>
        {
            if (IsWindowVisible(w)) { GetWindowThreadProcessId(w, out var process); GetWindowRect(w, out var r); found.Add((w, process, r)); }
            return true;
        }, 0);
        return found;
    }

    private static unsafe void Press(params ushort[] keys)
    {
        foreach (var (key, up) in keys.Select(k => (k, 0u)).Concat(keys.Reverse().Select(k => (k, Native.KEY_UP))))
        {
            var input = new Native.INPUT { Type = 1, U = { Keyboard = new() { Vk = key, Flags = up, Extra = InputInjector.Signature } } };
            Native.SendInput(1, &input, sizeof(Native.INPUT));
        }
    }

    [Fact]
    public void Il_couvre_tous_les_ecrans_et_ne_se_contourne_pas()
    {
        var hadShortcuts = AccessibilityShortcuts.AnyActive;
        var shield = NewShield();
        Assert.Null(shield.Raise("Test automatique", Environment.GetEnvironmentVariable("PERRSCALE_FOND")));
        try
        {
            Assert.True(shield.IsActive);
            Assert.True(ScreenShield.IsShieldDesktop(ScreenShield.InputDesktopName()));
            Assert.False(AccessibilityShortcuts.AnyActive);

            void AssertCovered()
            {
                var windows = Visible();
                output.WriteLine("---");
                foreach (var w in windows) output.WriteLine($"{Describe(w.Handle)} processus {w.Process}, {w.Area.Left},{w.Area.Top} {w.Area.Right - w.Area.Left}x{w.Area.Bottom - w.Area.Top}");
                Assert.Single(windows.Select(w => w.Process).Distinct());
                Assert.Equal(Monitors.Enumerate().Select(m => (m.X, m.Y, m.Width, m.Height)).Order(),
                    windows.Select(w => (w.Area.Left, w.Area.Top, w.Area.Right - w.Area.Left, w.Area.Bottom - w.Area.Top)).Order());
            }

            OnShownDesktop(() =>
            {
                Thread.Sleep(300); // Windows ajoute son indicateur de langue un peu après, et la garde le retire
                AssertCovered();

                // Vu à distance : la capture fonctionne sur ce bureau, sans droit d'administrateur.
                foreach (var monitor in Monitors.Enumerate())
                {
                    using var capturer = ScreenCapturer.Create(monitor);
                    var dirty = new TileMap(monitor.Width, monitor.Height);
                    var waited = Stopwatch.StartNew();
                    while (!ShowsSomething(capturer.Frame) && waited.ElapsedMilliseconds < 3000) capturer.Capture(100, dirty);
                    output.WriteLine($"écran {monitor.Id} ({capturer.GetType().Name}) vu en {waited.ElapsedMilliseconds} ms");
                    if (Environment.GetEnvironmentVariable("PERRSCALE_IMAGES") is { } folder) Save(capturer.Frame, Path.Combine(folder, $"verrou-{monitor.Id}.png"));
                    Assert.True(ShowsSomething(capturer.Frame), $"l'écran {monitor.Id} est capturé noir");
                }

                // Raccourcis et demandes de fermeture : sans effet.
                Press(0x12, 0x73);             // Alt+F4
                Press(0x5B);                   // touche Windows
                Press(0x12, 0x09);             // Alt+Tab
                var managers = Process.GetProcessesByName("Taskmgr").Length;
                Press(0x11, 0x10, 0x1B);       // Ctrl+Maj+Échap : Windows le traite avant le filtre, mais le bureau est scellé
                for (var i = 0; i < 6; i++) Press(0xA0); // Maj, six fois : touches rémanentes
                foreach (var w in Visible()) { PostMessageW(w.Handle, 0x10 /* WM_CLOSE */, 0, 0); PostMessageW(w.Handle, 0x112 /* WM_SYSCOMMAND */, 0xF060, 0); PostMessageW(w.Handle, 0x112, 0xF020 /* réduire */, 0); }
                Thread.Sleep(2500);
                Assert.Empty(Process.GetProcessesByName("sethc"));
                output.WriteLine($"gestionnaires des tâches : {managers} avant, {Process.GetProcessesByName("Taskmgr").Length} après");
                AssertCovered();

                // Un programme lancé de force sur ce bureau : Windows lui en refuse l'accès.
                var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = @"WinSta0\" + ScreenShield.InputDesktopName() };
                Assert.True(CreateProcessW(null, new StringBuilder("charmap.exe"), 0, 0, false, 0, 0, null, ref startup, out var info));
                using var stranger = new Microsoft.Win32.SafeHandles.SafeProcessHandle(info.Process, true); // par son descripteur : il peut déjà être terminé
                try
                {
                    WaitForSingleObject(info.Process, 5000);
                    GetExitCodeProcess(info.Process, out var code);
                    output.WriteLine($"programme étranger : 0x{code:X}");
                    Assert.Equal(0xC0000142, code); // Windows n'a pas pu l'initialiser sur ce bureau
                    AssertCovered();
                }
                finally { TerminateProcess(info.Process, 1); }
            });

            // Windows revient au bureau habituel, comme après Ctrl+Alt+Suppr : le verrou reprend la place.
            ScreenShield.ReturnToDefault();
            var clock = Stopwatch.StartNew();
            while (!ScreenShield.IsShieldDesktop(ScreenShield.InputDesktopName())) Assert.True(clock.ElapsedMilliseconds < 1000, "le verrou n'est pas revenu");
            output.WriteLine($"verrou revenu en {clock.ElapsedMilliseconds} ms");
            Assert.True(shield.IsActive);
        }
        finally { shield.Lower(); }
        Assert.True(_done.Wait(5000));
        Assert.Equal(ShieldEnd.Lifted, _end);
        Assert.Equal(0, _locked);
        Assert.Equal("Default", ScreenShield.InputDesktopName());
        Assert.Equal(hadShortcuts, AccessibilityShortcuts.AnyActive);
    }

    private static unsafe void TypeText(string text)
    {
        foreach (var c in text)
        foreach (var up in new[] { 0u, Native.KEY_UP })
        {
            var input = new Native.INPUT { Type = 1, U = { Keyboard = new() { Scan = c, Flags = Native.KEY_UNICODE | up, Extra = InputInjector.Signature } } };
            Native.SendInput(1, &input, sizeof(Native.INPUT));
        }
    }

    [Fact]
    public void Le_mot_de_passe_PerrScale_le_leve_sur_place()
    {
        var shield = NewShield();
        Assert.Null(shield.Raise(null));
        try
        {
            OnShownDesktop(() =>
            {
                Thread.Sleep(500);
                TypeText("mauvais");
                Press(0x0D);
                Thread.Sleep(800);
                Assert.True(shield.IsActive);
                Assert.True(ScreenShield.IsShieldDesktop(ScreenShield.InputDesktopName()));
                if (Environment.GetEnvironmentVariable("PERRSCALE_IMAGES") is { } folder)
                {
                    var main = Monitors.Enumerate().First(m => m.Primary);
                    using var capturer = ScreenCapturer.Create(main);
                    var dirty = new TileMap(main.Width, main.Height);
                    for (var i = 0; i < 10; i++) capturer.Capture(50, dirty);
                    Save(capturer.Frame, Path.Combine(folder, "verrou-refus.png"));
                }
                TypeText("Bon mot 2 passe!");
                Press(0x0D);
            });
            Assert.True(_done.Wait(5000));
        }
        finally { shield.Lower(); }
        Assert.Equal(["mauvais", "Bon mot 2 passe!"], _typed);
        Assert.Equal(ShieldEnd.Password, _end);
        Assert.Equal(0, _locked);
        Assert.Equal("Default", ScreenShield.InputDesktopName());
    }

    [DllImport("user32")] private static extern short VkKeyScanExW(char c, nint layout);
    [DllImport("user32")] private static extern uint MapVirtualKeyExW(uint code, uint type, nint layout);
    [DllImport("user32")] private static extern nint GetKeyboardLayout(uint thread);
    [DllImport("user32")] private static extern nint GetForegroundWindow();

    /// <summary>Les touches telles que le contrôleur les envoie : codes matériels, Maj comprise.</summary>
    private static void TypeRemotely(InputInjector input, string text, nint layout)
    {
        foreach (var c in text)
        {
            var key = VkKeyScanExW(c, layout);
            var (vk, scan) = ((ushort)(key & 0xFF), (ushort)MapVirtualKeyExW((uint)(key & 0xFF), 0, layout));
            var (shift, altGr) = ((key & 0x100) != 0, (key & 0x600) == 0x600);
            if (shift) input.Key(new KeyMessage(0x2A, 0xA0, false, true));
            if (altGr) input.Key(new KeyMessage(0x38, 0xA5, true, true));
            input.Key(new KeyMessage(scan, vk, false, true));
            input.Key(new KeyMessage(scan, vk, false, false));
            if (altGr) input.Key(new KeyMessage(0x38, 0xA5, true, false));
            if (shift) input.Key(new KeyMessage(0x2A, 0xA0, false, false));
        }
        input.Key(new KeyMessage(0x1C, 0x0D, false, true));
        input.Key(new KeyMessage(0x1C, 0x0D, false, false));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)] // après un clic sur un autre écran : c'est la fenêtre de celui-ci qui a été activée
    [InlineData(false, true)] // apparence de mise à jour : la première lettre l'ouvre et compte déjà
    [InlineData(true, true)]  // un clic sur un écran secondaire l'ouvre partout
    public void Le_mot_de_passe_se_tape_a_distance(bool clickElsewhere, bool update)
    {
        using var input = new InputInjector(); // créé avant le verrou, comme dans une session déjà ouverte
        input.Key(new KeyMessage(0, 0xFF, false, false));
        var shield = NewShield();
        Assert.Null(shield.Raise(null, update: update));
        try
        {
            Thread.Sleep(700);
            if (clickElsewhere && Monitors.Enumerate().FirstOrDefault(m => !m.Primary) is { } other)
            {
                input.View = other;
                input.Mouse(new MouseMessage(MouseKind.Button, MouseButtonId.Left, true, 32768, 32768, 0));
                input.Mouse(new MouseMessage(MouseKind.Button, MouseButtonId.Left, false, 32768, 32768, 0));
                Thread.Sleep(300);
            }
            var layout = nint.Zero;
            OnShownDesktop(() =>
            {
                var front = GetForegroundWindow();
                layout = GetKeyboardLayout(GetWindowThreadProcessId(front, out _));
                output.WriteLine($"premier plan : {Describe(front)}, disposition {layout:X}");
            });
            input.Key(new KeyMessage(0x0F, 0x09, false, true)); // Tab : le clavier passe sur un bouton, mais taper revient au champ
            input.Key(new KeyMessage(0x0F, 0x09, false, false));
            TypeRemotely(input, "Faux @#9", layout);
            Assert.True(SpinWait.SpinUntil(() => _typed.Count > 0, 5000), "rien n'a été saisi");
            Thread.Sleep(500);
            TypeRemotely(input, "Bon mot 2 passe!", layout);
            Assert.True(_done.Wait(5000), "le verrou n'a pas été levé ; reçu : " + string.Join(" | ", _typed));
        }
        finally { shield.Lower(); }
        Assert.Equal(["Faux @#9", "Bon mot 2 passe!"], _typed);
        Assert.Equal(ShieldEnd.Password, _end);
    }

    /// <summary>Couleur moyenne d'une bande en haut de l'écran principal, là où il n'y a ni texte ni horloge.</summary>
    private static unsafe (int R, int G, int B) TopColor()
    {
        (int, int, int) found = default;
        OnShownDesktop(() =>
        {
            var main = Monitors.Enumerate().First(m => m.Primary);
            using var capturer = ScreenCapturer.Create(main);
            var dirty = new TileMap(main.Width, main.Height);
            for (var i = 0; i < 40 && (i < 4 || !ShowsSomething(capturer.Frame)); i++) capturer.Capture(50, dirty);
            long r = 0, g = 0, b = 0, n = 0;
            var f = capturer.Frame;
            for (var y = 4; y < 24; y += 2)
            for (var x = f.Width / 3; x < f.Width * 2 / 3; x += 7, n++)
            {
                var p = f.Data + y * f.Stride + x * 4;
                (b, g, r) = (b + p[0], g + p[1], r + p[2]);
            }
            found = ((int)(r / n), (int)(g / n), (int)(b / n));
        });
        return found;
    }

    [Fact]
    public void En_mise_a_jour_un_clic_montre_le_verrouillage_sans_rien_lever()
    {
        using var input = new InputInjector();
        var shield = NewShield();
        Assert.Null(shield.Raise(null, update: true));
        try
        {
            Thread.Sleep(600);
            var before = TopColor();
            output.WriteLine($"écran de mise à jour : {before}");
            Assert.Equal((0x00, 0x37, 0x7A), before);
            if (Environment.GetEnvironmentVariable("PERRSCALE_IMAGES") is { } folder) OnShownDesktop(() => { for (var k = 0; k < 9; k++) SaveMain(Path.Combine(folder, $"verrou-maj-{k}.png")); }); // les points, à différents moments

            var main = Monitors.Enumerate().First(m => m.Primary);
            input.View = main;
            input.Mouse(new MouseMessage(MouseKind.Button, MouseButtonId.Left, true, 52000, 12000, 0));
            input.Mouse(new MouseMessage(MouseKind.Button, MouseButtonId.Left, false, 52000, 12000, 0));
            Thread.Sleep(600);
            var after = TopColor();
            output.WriteLine($"après le clic : {after}");
            Assert.NotEqual(before, after);
            Assert.True(shield.IsActive); // seulement montré : rien n'est levé
            Assert.Empty(_typed);
        }
        finally { shield.Lower(); }
        Assert.True(_done.Wait(5000));
        Assert.Equal(ShieldEnd.Lifted, _end);
        Assert.Equal(0, _locked);
    }

    [Fact]
    public void Ses_ajouts_s_affichent_et_defilent()
    {
        var picture = new[] { @"C:\Windows\Web\Wallpaper\Windows\img0.jpg", @"C:\Windows\Web\Screen\img100.jpg" }.FirstOrDefault(File.Exists);
        var extras = Path.Combine(Path.GetTempPath(), $"perrscale-verrou-{Guid.NewGuid():N}.json");
        File.WriteAllText(extras, System.Text.Json.JsonSerializer.Serialize(new
        {
            showApps = true,
            showTasks = true,
            tasks = new[] { "Relire le rapport de stage", "Envoyer la facture de novembre", "Préparer la démo PerrScale pour jeudi", "Appeler le support", "Sauvegarder le NAS", "Mettre à jour les postes", "Commander les écrans", "Ranger le bureau" },
            showProjects = true,
            projects = new object[]
            {
                new { title = "PerrScale 1.0.9", text = "Écran de verrouillage personnalisable : applications ouvertes, tâches et projets.", image = picture },
                new { title = "Site de l'association", text = "Maquettes validées, intégration en cours." },
                new { title = "Rendu 3D du hall", image = picture }
            },
            projectSeconds = 3
        }));
        using var app = Process.Start(new ProcessStartInfo(@"C:\Windows\System32\charmap.exe") { UseShellExecute = false })!; // un programme ouvert, pour ses icônes
        try
        {
            var shield = NewShield();
            Assert.Null(shield.Raise("Test automatique", Environment.GetEnvironmentVariable("PERRSCALE_FOND"), extras: extras));
            try
            {
                Thread.Sleep(1500);
                var folder = Environment.GetEnvironmentVariable("PERRSCALE_IMAGES");
                for (var k = 0; k < 3; k++)
                {
                    if (folder is not null) OnShownDesktop(() => SaveMain(Path.Combine(folder, $"verrou-ajouts-{k}.png")));
                    Thread.Sleep(2600);
                }
                Assert.True(shield.IsActive);
            }
            finally { shield.Lower(); }
            Assert.True(_done.Wait(5000));
            Assert.Equal(ShieldEnd.Lifted, _end);
            Assert.Equal(0, _locked);
        }
        finally
        {
            try { app.Kill(); } catch (InvalidOperationException) { }
            File.Delete(extras);
        }
    }

    private static unsafe void SaveMain(string path)
    {
        var main = Monitors.Enumerate().First(m => m.Primary);
        using var capturer = ScreenCapturer.Create(main);
        var dirty = new TileMap(main.Width, main.Height);
        for (var i = 0; i < 12; i++) capturer.Capture(50, dirty);
        Save(capturer.Frame, path);
    }

    [Fact]
    public void S_il_est_tue_la_session_est_verrouillee_par_Windows()
    {
        var hadShortcuts = AccessibilityShortcuts.AnyActive;
        var shield = NewShield();
        Assert.Null(shield.Raise(null));
        try
        {
            var process = 0;
            OnShownDesktop(() => process = Visible()[0].Process);
            using var screen = Process.GetProcessById(process);
            screen.Kill();
            Assert.True(_done.Wait(5000));
        }
        finally { shield.Lower(); }
        Assert.Equal(ShieldEnd.Failed, _end);
        Assert.Equal(1, _locked);
        Assert.False(shield.IsActive);
        Assert.Equal("Default", ScreenShield.InputDesktopName());
        Assert.Equal(hadShortcuts, AccessibilityShortcuts.AnyActive);
    }

    private static unsafe bool ShowsSomething(FrameBuffer frame)
    {
        for (var y = 0; y < frame.Height; y += 3)
        for (var x = 0; x < frame.Width; x += 3)
            if (frame.Data[y * frame.Stride + x * 4] > 120) return true;
        return false;
    }

    private static unsafe void Save(FrameBuffer frame, string path)
    {
        var info = new SkiaSharp.SKImageInfo(frame.Width, frame.Height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Opaque);
        using var image = SkiaSharp.SKImage.FromPixelCopy(info, (nint)frame.Data, frame.Stride);
        using var png = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, png.ToArray());
    }
}

/// <summary>Performances en temps réel : relevé, droits et écriture des grandeurs.</summary>
public class PerfTests(ITestOutputHelper output)
{
    [Fact]
    public void Le_releve_est_plausible()
    {
        using var probe = new PerfProbe();
        Thread.Sleep(1100); // les débits se mesurent entre deux lectures
        var sample = probe.Read();
        output.WriteLine(Encoding.UTF8.GetString(Json.Write(sample)));

        Assert.Equal(Environment.MachineName, sample.Computer);
        Assert.InRange(sample.CpuPercent, 0, 100);
        Assert.True(sample.Threads >= 1);
        Assert.True(sample.MemoryTotal > 0);
        Assert.InRange(sample.MemoryUsed, 1, sample.MemoryTotal);
        Assert.NotEmpty(sample.Cpu);
        Assert.All(sample.Disks, d => { Assert.StartsWith("Disque ", d.Name); Assert.InRange(d.Active, 0, 100); Assert.True(d.ReadBytes >= 0 && d.WriteBytes >= 0); });
        Assert.All(sample.Networks, n => Assert.True(n.ReceiveBits >= 0 && n.SendBits >= 0));
        Assert.All(sample.Gpus, g =>
        {
            Assert.NotEmpty(g.Name);
            Assert.InRange(g.Percent, 0, 100);
            Assert.True(g.Percent >= g.Render && g.Percent >= g.Decode);
            Assert.True(g.DedicatedUsed >= 0 && g.SharedUsed >= 0);
            if (g.Temperature is { } t) Assert.InRange(t, 1, 150);
        });

        var again = Json.Read<PerfSample>(Json.Write(sample));
        Assert.Equal(sample.Disks, again.Disks);
        Assert.Equal(sample.CpuPercent, again.CpuPercent);
    }

    [Fact]
    public async Task Les_releves_ne_partent_que_tant_qu_ils_sont_demandes()
    {
        var reports = 0;
        await using var session = new DesktopSession((_, type, _) => { if (type == MessageType.PerfReport) Interlocked.Increment(ref reports); return default; });
        await session.HandleAsync(MessageType.PerfRequest, new byte[] { 1 });
        for (var i = 0; i < 60 && Volatile.Read(ref reports) == 0; i++) await Task.Delay(100);
        Assert.True(Volatile.Read(ref reports) >= 1);

        await session.HandleAsync(MessageType.PerfRequest, new byte[] { 0 });
        await Task.Delay(1300); // un relevé déjà en route peut encore arriver
        var after = Volatile.Read(ref reports);
        await Task.Delay(2200);
        Assert.Equal(after, Volatile.Read(ref reports));
    }

    [Fact]
    public void Voir_les_performances_exige_le_droit_de_voir_l_ecran()
    {
        Assert.True(PermissionGate.AllowsIncoming(MessageType.PerfRequest, new byte[] { 1 }, SessionPermissions.ViewScreen));
        Assert.False(PermissionGate.AllowsIncoming(MessageType.PerfRequest, new byte[] { 1 }, SessionPermissions.FileRead | SessionPermissions.Clipboard));
    }

    [Fact]
    public void Les_grandeurs_s_ecrivent_a_la_francaise()
    {
        Assert.Equal("7 %", PerfFormat.Percent(7.4));
        Assert.Equal("100 %", PerfFormat.Percent(180));
        Assert.Equal("9,4 Go", PerfFormat.Bytes(9.4 * 1024 * 1024 * 1024));
        Assert.Equal("512 o", PerfFormat.Bytes(512));
        Assert.Equal("175 Mo", PerfFormat.Bytes(175d * 1024 * 1024));
        Assert.Equal("1,1 Mbit/s", PerfFormat.Bits(1_100_000));
        Assert.Equal("12,3 Mo/s", PerfFormat.Rate(12.3 * 1024 * 1024));
        Assert.Equal("3 j 4 h 05", PerfFormat.Duration(new TimeSpan(3, 4, 5, 0)));
        Assert.Equal("4 h 05", PerfFormat.Duration(new TimeSpan(4, 5, 0)));
    }

    [Theory]
    [InlineData(0, 100, 100)]
    [InlineData(50, 100, 100)]
    [InlineData(101, 100, 200)]
    [InlineData(1_100_000, 100_000, 2_000_000)]
    [InlineData(4_300_000, 100_000, 5_000_000)]
    [InlineData(5_000_001, 100_000, 10_000_000)]
    public void L_echelle_d_un_graphique_se_cale_sur_une_valeur_ronde(double max, double floor, double expected) =>
        Assert.Equal(expected, PerfFormat.Ceiling(max, floor), 3);
}
