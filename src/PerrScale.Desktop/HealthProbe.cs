using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using PerrScale.Core.Monitoring;

namespace PerrScale.Desktop;

/// <summary>Relève l'état de cet ordinateur et l'historique de ses arrêts. Lecture seule, sans droits d'administrateur.</summary>
public static class HealthProbe
{
    public static readonly TimeSpan History = TimeSpan.FromDays(31);
    private const int MaxEvents = 1500;

    [StructLayout(LayoutKind.Sequential)] private struct PowerStatus { public byte AcLine, BatteryFlag, BatteryPercent, SystemStatus; public int BatteryLife, BatteryFullLife; }
    [StructLayout(LayoutKind.Sequential)] private struct MemoryStatus { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended; }
    [DllImport("kernel32")] private static extern bool GetSystemPowerStatus(out PowerStatus status);
    [DllImport("kernel32")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    private static readonly object Gate = new();
    private static (DateTimeOffset Read, DateTimeOffset From, PowerEvent[] Events)? _history;

    public static async Task<HealthReport> ReadAsync(CancellationToken ct = default)
    {
        var cpu = await CpuAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        GlobalMemoryStatusEx(ref memory);
        (DateTimeOffset Read, DateTimeOffset From, PowerEvent[] Events) history;
        lock (Gate)
        {
            // Le journal change rarement : inutile de le relire à chaque demande.
            if (_history is not { } cached || now - cached.Read > TimeSpan.FromMinutes(1)) _history = cached = ReadHistory(now);
            history = cached;
        }
        var disks = DriveInfo.GetDrives().Where(d => d is { DriveType: DriveType.Fixed, IsReady: true }).Select(d => new DiskInfo(d.Name.TrimEnd('\\'), d.AvailableFreeSpace, d.TotalSize)).ToArray();
        return new(Environment.MachineName, now, now - TimeSpan.FromMilliseconds(Environment.TickCount64), history.From, history.Events, Battery(), cpu, (long)(memory.TotalPhys - memory.AvailPhys), (long)memory.TotalPhys, disks);
    }

    private static async Task<int> CpuAsync(CancellationToken ct)
    {
        GetSystemTimes(out var idle, out var kernel, out var user);
        await Task.Delay(400, ct);
        GetSystemTimes(out var idle2, out var kernel2, out var user2);
        var total = kernel2 - kernel + (user2 - user); // le temps noyau comprend le temps d'inactivité
        return total <= 0 ? 0 : (int)Math.Clamp(Math.Round(100.0 * (total - (idle2 - idle)) / total), 0, 100);
    }

    private static BatteryInfo? Battery()
    {
        const byte noBattery = 128, unknown = 255;
        if (!GetSystemPowerStatus(out var s) || s.BatteryPercent > 100 || s.BatteryFlag == unknown || (s.BatteryFlag & noBattery) != 0) return null;
        return new(s.BatteryPercent, s.AcLine == 1, s.BatteryLife > 0 ? TimeSpan.FromSeconds(s.BatteryLife) : null);
    }

    private static (DateTimeOffset, DateTimeOffset, PowerEvent[]) ReadHistory(DateTimeOffset now)
    {
        var from = now - History;
        var events = new List<PowerEvent>();
        try
        {
            var oldest = OldestRecord();
            if (oldest > from) from = oldest.Value;
            string[] sources =
            [
                "Provider[@Name='Microsoft-Windows-Kernel-General'] and (EventID=12 or EventID=13)",
                "Provider[@Name='Microsoft-Windows-Kernel-Power'] and (EventID=42 or EventID=107 or EventID=506 or EventID=507)",
                "Provider[@Name='Microsoft-Windows-Kernel-Boot'] and EventID=27",
                "Provider[@Name='Microsoft-Windows-Power-Troubleshooter'] and EventID=1",
                "Provider[@Name='User32'] and EventID=1074",
                "Provider[@Name='EventLog'] and EventID=6008"
            ];
            var query = $"*[System[({string.Join(" or ", sources.Select(s => $"({s})"))}) and TimeCreated[timediff(@SystemTime) <= {(long)History.TotalMilliseconds}]]]";
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, query) { ReverseDirection = true });
            while (events.Count < MaxEvents && reader.ReadEvent() is { } record)
                using (record)
                    if (Translate(record) is { } e) events.Add(e);
            if (events.Count == MaxEvents) from = events[^1].Time;
        }
        catch (Exception e) when (e is EventLogException or UnauthorizedAccessException or InvalidOperationException) { from = now; } // journal désactivé ou vidé
        events.Reverse();
        return (now, from, [.. events.OrderBy(e => e.Time)]);
    }

    private static DateTimeOffset? OldestRecord()
    {
        using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName));
        using var first = reader.ReadEvent();
        return first?.TimeCreated is { } t ? new DateTimeOffset(t) : null;
    }

    private static PowerEvent? Translate(EventRecord record)
    {
        if (record.TimeCreated is not { } created) return null;
        var time = new DateTimeOffset(created).ToUniversalTime();
        return (record.ProviderName, record.Id) switch
        {
            ("Microsoft-Windows-Kernel-General", 12) => new(time, PowerEventKind.Started),
            ("Microsoft-Windows-Kernel-General", 13) => new(time, PowerEventKind.Stopped),
            ("User32", 1074) => new(time, PowerEventKind.StopRequested, DescribeRequest(record.ToXml())),
            ("EventLog", 6008) => new(CrashTime(record.ToXml()) ?? time, PowerEventKind.Crashed, "coupure brutale : courant, plantage ou bouton maintenu"),
            (_, 42 or 506) => new(time, PowerEventKind.Slept),
            _ => new(time, PowerEventKind.Woke)
        };
    }

    private static string[] Data(string xml) => [.. XDocument.Parse(xml).Descendants().Where(e => e.Name.LocalName == "Data").Select(e => e.Value)];

    internal static string DescribeRequest(string xml)
    {
        var data = Data(xml);
        var path = data.ElementAtOrDefault(0) ?? "";
        if (path.LastIndexOf(" (", StringComparison.Ordinal) is > 0 and var i) path = path[..i]; // « programme.exe (NOM-DU-PC) »
        var program = Path.GetFileNameWithoutExtension(path);
        return program.ToLowerInvariant() switch
        {
            "mousocoreworker" or "trustedinstaller" or "usoclient" or "wuauclt" or "musnotification" or "musnotificationux" or "tiworker" => "mise à jour de Windows",
            "winlogon" or "explorer" or "startmenuexperiencehost" or "runtimebroker" or "shellexperiencehost" or "logonui" => "demandé par l'utilisateur",
            "shutdown" or "perrscale" => "commande d'arrêt",
            "" => "arrêt demandé",
            _ => $"demandé par {program}"
        };
    }

    /// <summary>L'événement 6008 est écrit au redémarrage ; l'heure réelle de la coupure est dans ses données binaires (SYSTEMTIME locale, puis UTC).</summary>
    internal static DateTimeOffset? CrashTime(string xml)
    {
        var hex = XDocument.Parse(xml).Descendants().FirstOrDefault(e => e.Name.LocalName == "Binary")?.Value;
        if (hex is null || hex.Length < 64) return null;
        try
        {
            var b = Convert.FromHexString(hex);
            int Word(int n) => BitConverter.ToUInt16(b, 16 + n * 2);
            return new DateTimeOffset(Word(0), Word(1), Word(3), Word(4), Word(5), Word(6), TimeSpan.Zero);
        }
        catch (Exception e) when (e is FormatException or ArgumentOutOfRangeException) { return null; }
    }
}
