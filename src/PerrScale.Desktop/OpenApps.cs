using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PerrScale.Desktop;

/// <summary>Programme qui a au moins une fenêtre ouverte. Name : sa description, sinon le nom du fichier.</summary>
public sealed record OpenApp(string Path, string Name);

/// <summary>Programmes ouverts dans la session, ceux qu'affiche la barre des tâches, de la fenêtre la plus en avant à la plus en arrière.</summary>
public static class OpenApps
{
    private delegate bool EnumProc(nint window, nint data);
    [DllImport("user32")] private static extern bool EnumWindows(EnumProc proc, nint data);
    [DllImport("user32")] private static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32")] private static extern bool EnumChildWindows(nint parent, EnumProc proc, nint data);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern nint OpenDesktopW(string name, uint flags, bool inherit, uint access);
    [DllImport("user32")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    // Ne s'adresse pas à la fenêtre : ne bloque jamais, même sur un programme figé ou d'un autre bureau.
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int InternalGetWindowText(nint window, StringBuilder text, int max);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint window, StringBuilder name, int max);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint window, uint attribute, out int value, int size);
    [DllImport("kernel32")] private static extern nint OpenProcess(uint access, bool inherit, uint id);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(nint process, uint flags, StringBuilder path, ref int size);

    /// <summary>Le bureau et la barre des tâches de l'Explorateur, qui ne sont pas des fenêtres de programme.</summary>
    private static readonly HashSet<string> Shell = new(StringComparer.Ordinal) { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };

    /// <param name="desktop">Nom du bureau à parcourir, « Default » depuis l'écran de verrouillage ; null pour celui de l'appelant.</param>
    /// <param name="max">Nombre de programmes au plus.</param>
    public static OpenApp[] List(string? desktop = null, int max = 12)
    {
        if (desktop is not null) return OnDesktop(desktop, () => List(null, max)) ?? [];
        var windows = new List<nint>();
        EnumProc collect = (w, _) => { windows.Add(w); return true; };
        EnumWindows(collect, 0);
        GC.KeepAlive(collect);

        var paths = new Dictionary<uint, string?>();
        string? PathOf(uint pid) => paths.TryGetValue(pid, out var known) ? known : paths[pid] = ImagePath(pid);
        var found = new List<OpenApp>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var window in windows)
        {
            if (!Shown(window)) continue;
            GetWindowThreadProcessId(window, out var pid);
            if (pid == 0 || pid == Environment.ProcessId || PathOf(pid) is not { } path) continue;
            // Les applications du Store s'affichent dans un cadre commun : le vrai programme est celui de la fenêtre intérieure.
            if (string.Equals(System.IO.Path.GetFileName(path), "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
            {
                if (Inner(window, pid) is not { } inner || PathOf(inner) is not { } innerPath) continue;
                path = innerPath;
            }
            if (!seen.Add(path)) continue;
            found.Add(new OpenApp(path, NameOf(path)));
            if (found.Count == max) break;
        }
        return [.. found];
    }

    /// <summary>
    /// Un processus ne lit les fenêtres d'un bureau qu'à travers un fil rattaché à celui-ci : vues d'ailleurs, elles paraissent toutes
    /// cachées. Ce fil-là n'y crée rien et s'arrête aussitôt.
    /// </summary>
    private static T? OnDesktop<T>(string name, Func<T> read) where T : class
    {
        const uint readObjects = 0x0001, enumerate = 0x0040;
        var handle = OpenDesktopW(name, 0, false, readObjects | enumerate);
        if (handle == 0) return null;
        T? result = null;
        try
        {
            var thread = new Thread(() => { if (SetThreadDesktop(handle)) result = read(); }) { IsBackground = true, Name = "PerrScale programmes ouverts" };
            thread.Start();
            thread.Join();
        }
        finally { CloseDesktop(handle); }
        return result;
    }

    private static bool Shown(nint window)
    {
        const uint owner = 4, cloaked = 14;
        const int exStyle = -20;
        const long toolWindow = 0x80, appWindow = 0x40000;
        if (!IsWindowVisible(window) || GetWindow(window, owner) != 0) return false;
        var ex = (long)GetWindowLongPtr(window, exStyle);
        if ((ex & toolWindow) != 0 && (ex & appWindow) == 0) return false;
        if (InternalGetWindowText(window, new StringBuilder(2), 2) == 0) return false;
        var name = new StringBuilder(64);
        GetClassNameW(window, name, name.Capacity);
        if (Shell.Contains(name.ToString())) return false;
        return DwmGetWindowAttribute(window, cloaked, out var hidden, sizeof(int)) != 0 || hidden == 0; // masquée : autre bureau virtuel, application en pause
    }

    private static uint? Inner(nint frame, uint framePid)
    {
        uint inner = 0;
        EnumProc look = (child, _) =>
        {
            GetWindowThreadProcessId(child, out var pid);
            if (pid == framePid || pid == 0) return true;
            inner = pid;
            return false;
        };
        EnumChildWindows(frame, look, 0);
        GC.KeepAlive(look);
        return inner == 0 ? null : inner;
    }

    private static string? ImagePath(uint pid)
    {
        const uint limitedQuery = 0x1000;
        var process = OpenProcess(limitedQuery, false, pid);
        if (process == 0) return null;
        try
        {
            var path = new StringBuilder(1024);
            var size = path.Capacity;
            return QueryFullProcessImageNameW(process, 0, path, ref size) ? path.ToString() : null;
        }
        finally { CloseHandle(process); }
    }

    private static string NameOf(string path)
    {
        try { if (FileVersionInfo.GetVersionInfo(path).FileDescription is { Length: > 0 } description) return description.Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        return System.IO.Path.GetFileNameWithoutExtension(path);
    }
}
