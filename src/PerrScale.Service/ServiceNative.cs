using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PerrScale.Service;

internal static class ServiceNative
{
    public const uint NoSession = 0xFFFFFFFF;

    [DllImport("kernel32")] public static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32", SetLastError = true)] public static extern bool WTSQueryUserToken(uint session, out SafeAccessTokenHandle token);
    [DllImport("wtsapi32", SetLastError = true)] public static extern bool WTSLogoffSession(nint server, uint session, bool wait);
    [DllImport("sas")] public static extern void SendSAS(bool asUser);
    [DllImport("kernel32", SetLastError = true)] public static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
    [DllImport("kernel32", SetLastError = true)] public static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
    [DllImport("shell32")] private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, SafeAccessTokenHandle token, out nint path);

    [DllImport("advapi32", SetLastError = true)] private static extern bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);
    [DllImport("kernel32")] private static extern nint GetCurrentProcess();
    [DllImport("advapi32", SetLastError = true)] private static extern bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access, nint attributes, int level, int type, out SafeAccessTokenHandle copy);
    [DllImport("advapi32", SetLastError = true)] private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int infoClass, in uint value, int length);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short ShowWindow, Reserved2Size;
        public nint Reserved2, StdIn, StdOut, StdErr;
    }
    [StructLayout(LayoutKind.Sequential)] private struct PROCESS_INFORMATION { public nint Process, Thread; public int ProcessId, ThreadId; }
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, string? application, [In, Out] char[] commandLine, nint processAttributes, nint threadAttributes,
        bool inherit, uint flags, nint environment, string? directory, ref STARTUPINFO startup, out PROCESS_INFORMATION info);

    [DllImport("userenv", SetLastError = true)] private static extern bool CreateEnvironmentBlock(out nint environment, SafeAccessTokenHandle token, bool inherit);
    [DllImport("userenv")] private static extern bool DestroyEnvironmentBlock(nint environment);

    private const uint CREATE_NO_WINDOW = 0x08000000, CREATE_NEW_CONSOLE = 0x10, CREATE_UNICODE_ENVIRONMENT = 0x400;
    private const uint MAXIMUM_ALLOWED = 0x02000000;

    /// <summary>
    /// Lance un programme sous le compte SYSTEM, mais dans la session affichée à l'écran. C'est ce qui permet de voir
    /// l'écran de connexion Windows ; il faut déjà être SYSTEM (donc service installé par un administrateur) pour le faire.
    /// </summary>
    public static int LaunchInSession(uint session, string commandLine)
    {
        if (!OpenProcessToken(GetCurrentProcess(), MAXIMUM_ALLOWED, out var own)) throw new Win32Exception();
        using (own)
        {
            if (!DuplicateTokenEx(own, MAXIMUM_ALLOWED, 0, 2, 1, out var token)) throw new Win32Exception();
            using (token)
            {
                const int tokenSessionId = 12;
                if (!SetTokenInformation(token, tokenSessionId, session, sizeof(uint))) throw new Win32Exception();
                return Launch(token, commandLine);
            }
        }
    }

    /// <summary>Lance un programme avec l'identité (non élevée) de l'utilisateur connecté.</summary>
    public static int LaunchAsUser(uint session, string commandLine)
    {
        if (!WTSQueryUserToken(session, out var token)) throw new InvalidOperationException("Aucun utilisateur n'est connecté.");
        using (token) return Launch(token, commandLine);
    }

    /// <summary>Ouvre une fenêtre de commandes visible, avec l'identité et les variables d'environnement de l'utilisateur connecté.</summary>
    public static int LaunchConsoleAsUser(uint session, string commandLine, string directory, IReadOnlyDictionary<string, string> variables)
    {
        if (!WTSQueryUserToken(session, out var token)) throw new InvalidOperationException("Aucun utilisateur n'est connecté.");
        using (token)
        {
            var block = Marshal.StringToHGlobalUni(EnvironmentBlock(token, variables));
            try
            {
                const int useShowWindow = 1, showNoActivate = 4;
                var startup = new STARTUPINFO { Desktop = @"winsta0\default", Title = "PerrScale - rendu", Flags = useShowWindow, ShowWindow = showNoActivate };
                return Create(token, commandLine, CREATE_NEW_CONSOLE | CREATE_UNICODE_ENVIRONMENT, block, directory, startup);
            }
            finally { Marshal.FreeHGlobal(block); }
        }
    }

    /// <summary>Environnement de l'utilisateur complété par nos variables : suite de « NOM=valeur » terminées par un caractère nul.</summary>
    internal static string EnvironmentBlock(SafeAccessTokenHandle token, IReadOnlyDictionary<string, string> variables)
    {
        if (!CreateEnvironmentBlock(out var native, token, false)) throw new Win32Exception();
        var all = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (var p = native; Marshal.PtrToStringUni(p) is { Length: > 0 } entry; p += (entry.Length + 1) * sizeof(char))
                if (entry.IndexOf('=', 1) is > 0 and var i) all[entry[..i]] = entry[(i + 1)..]; // « =C: » commence par un signe égal
        }
        finally { DestroyEnvironmentBlock(native); }
        foreach (var (name, value) in variables) all[name] = value;
        return string.Concat(all.Select(v => $"{v.Key}={v.Value}\0")) + "\0";
    }

    private static int Launch(SafeAccessTokenHandle token, string commandLine) =>
        Create(token, commandLine, CREATE_NO_WINDOW, 0, Environment.SystemDirectory, new STARTUPINFO { Desktop = @"winsta0\default" });

    private static int Create(SafeAccessTokenHandle token, string commandLine, uint flags, nint environment, string directory, STARTUPINFO startup)
    {
        startup.Size = Marshal.SizeOf(startup);
        if (!CreateProcessAsUserW(token, null, (commandLine + "\0").ToCharArray(), 0, 0, false, flags, environment, directory, ref startup, out var info)) throw new Win32Exception();
        CloseHandle(info.Thread);
        CloseHandle(info.Process);
        return info.ProcessId;
    }

    public static bool UserLoggedOn(uint session)
    {
        if (session == NoSession || !WTSQueryUserToken(session, out var token)) return false;
        token.Dispose();
        return true;
    }

    public static string? KnownFolder(Guid id, SafeAccessTokenHandle token)
    {
        if (SHGetKnownFolderPath(id, 0, token, out var pointer) != 0) return null;
        try { return Marshal.PtrToStringUni(pointer); } finally { Marshal.FreeCoTaskMem(pointer); }
    }
}
