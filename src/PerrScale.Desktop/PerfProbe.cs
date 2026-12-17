using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using PerrScale.Core.Monitoring;
using Vortice.DXGI;

namespace PerrScale.Desktop;

/// <summary>
/// Relève les performances de cet ordinateur avec les compteurs de Windows, ceux que lit le Gestionnaire des tâches.
/// Lecture seule, sans droit d'administrateur. Les débits se calculent entre deux lectures : la première ne compte pas.
/// </summary>
public sealed unsafe class PerfProbe : IDisposable
{
    [DllImport("pdh", CharSet = CharSet.Unicode)] private static extern int PdhOpenQueryW(string? source, nint user, out nint query);
    [DllImport("pdh", CharSet = CharSet.Unicode)] private static extern int PdhAddEnglishCounterW(nint query, string path, nint user, out nint counter);
    [DllImport("pdh")] private static extern int PdhCollectQueryData(nint query);
    [DllImport("pdh")] private static extern int PdhGetFormattedCounterArrayW(nint counter, uint format, ref int size, out int count, byte* buffer);
    [DllImport("pdh")] private static extern int PdhCloseQuery(nint query);

    [StructLayout(LayoutKind.Sequential)] private struct MemoryStatus { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended; }
    [DllImport("kernel32")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    // Température : donnée par le pilote graphique lui-même (WDDM 2.4 et suivants), sans outil du constructeur.
    [StructLayout(LayoutKind.Sequential)] private struct OpenAdapter { public uint LuidLow; public int LuidHigh; public uint Handle; }
    [StructLayout(LayoutKind.Sequential)] private struct QueryAdapter { public uint Handle; public int Type; public void* Data; public uint Size; }
    [StructLayout(LayoutKind.Sequential)] private struct AdapterPerf { public uint Index; public ulong MemoryFrequency, MaxMemoryFrequency, MaxMemoryFrequencyOc, MemoryBandwidth, PcieBandwidth; public uint FanRpm, Power, Temperature; public byte PowerState; }
    [DllImport("gdi32")] private static extern int D3DKMTOpenAdapterFromLuid(ref OpenAdapter open);
    [DllImport("gdi32")] private static extern int D3DKMTQueryAdapterInfo(ref QueryAdapter query);
    [DllImport("gdi32")] private static extern int D3DKMTCloseAdapter(ref uint handle);

    private const uint FormatDouble = 0x200, NoCap100 = 0x8000;
    private const int MoreData = unchecked((int)0x800007D2);

    private sealed record Adapter(string Name, string Luid, uint LuidLow, int LuidHigh, long Dedicated, long Shared);

    private readonly nint _query;
    private readonly nint _cpu, _speed, _processes, _diskIdle, _diskRead, _diskWrite, _gpuEngine, _gpuDedicated, _gpuShared;
    private readonly string _cpuName;
    private readonly double _nominalMhz;
    private Adapter[] _adapters = [];
    private long _adaptersRead = long.MinValue;
    private Dictionary<string, (long Received, long Sent)> _traffic = [];
    private long _trafficAt;
    private byte[] _buffer = new byte[16 * 1024];

    public PerfProbe()
    {
        using (var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
        {
            _cpuName = string.Join(' ', ((key?.GetValue("ProcessorNameString") as string) ?? "Processeur").Split(' ', StringSplitOptions.RemoveEmptyEntries));
            _nominalMhz = key?.GetValue("~MHz") is int mhz ? mhz : 0;
        }
        if (PdhOpenQueryW(null, 0, out _query) != 0) { _query = 0; return; }
        nint Add(string path) => PdhAddEnglishCounterW(_query, path, 0, out var counter) == 0 ? counter : 0;
        // « Utility » tient compte de la fréquence réelle, comme le Gestionnaire des tâches ; absent des très vieux Windows.
        _cpu = Add(@"\Processor Information(_Total)\% Processor Utility") is var utility and not 0 ? utility : Add(@"\Processor(_Total)\% Processor Time");
        _speed = Add(@"\Processor Information(_Total)\% Processor Performance");
        _processes = Add(@"\System\Processes");
        _diskIdle = Add(@"\PhysicalDisk(*)\% Idle Time");
        _diskRead = Add(@"\PhysicalDisk(*)\Disk Read Bytes/sec");
        _diskWrite = Add(@"\PhysicalDisk(*)\Disk Write Bytes/sec");
        _gpuEngine = Add(@"\GPU Engine(*)\Utilization Percentage");
        _gpuDedicated = Add(@"\GPU Adapter Memory(*)\Dedicated Usage");
        _gpuShared = Add(@"\GPU Adapter Memory(*)\Shared Usage");
        PdhCollectQueryData(_query);
        Traffic(); // point de départ des débits
    }

    /// <summary>Valeurs d'un compteur, par instance. Vide si le compteur n'existe pas sur cette machine.</summary>
    private Dictionary<string, double> Values(nint counter, bool sum = false)
    {
        var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (counter == 0) return values;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var size = _buffer.Length;
            int status, count;
            fixed (byte* buffer = _buffer)
            {
                status = PdhGetFormattedCounterArrayW(counter, FormatDouble | NoCap100, ref size, out count, buffer);
                if (status == 0)
                {
                    // Chaque élément : pointeur vers le nom, état, puis la valeur alignée sur 8 octets.
                    int valueAt = nint.Size == 8 ? 16 : 8, step = valueAt + 8;
                    for (var i = 0; i < count; i++)
                    {
                        var item = buffer + i * step;
                        if (*(uint*)(item + nint.Size) > 1) continue; // ni valide ni « nouvelle donnée »
                        var name = new string(*(char**)item);
                        var value = *(double*)(item + valueAt);
                        if (double.IsFinite(value)) values[name] = sum && values.TryGetValue(name, out var before) ? before + value : value;
                    }
                    return values;
                }
            }
            if (status != MoreData) return values;
            _buffer = new byte[Math.Max(size, _buffer.Length * 2)];
        }
        return values;
    }

    private static double Single(Dictionary<string, double> values) => values.Count == 0 ? 0 : values.Values.First();

    public PerfSample Read()
    {
        if (_query != 0) PdhCollectQueryData(_query);
        var memory = new MemoryStatus { Length = (uint)sizeof(MemoryStatus) };
        GlobalMemoryStatusEx(ref memory);
        var performance = Single(Values(_speed));
        return new(DateTimeOffset.UtcNow, Environment.MachineName, _cpuName, Environment.ProcessorCount,
            Math.Clamp(Single(Values(_cpu)), 0, 100), _nominalMhz > 0 && performance > 0 ? _nominalMhz * performance / 100_000 : null,
            (int)Single(Values(_processes)), TimeSpan.FromMilliseconds(Environment.TickCount64),
            (long)(memory.TotalPhys - memory.AvailPhys), (long)memory.TotalPhys, Disks(), Traffic(), Gpus());
    }

    private PerfDisk[] Disks()
    {
        Dictionary<string, double> idle = Values(_diskIdle), read = Values(_diskRead), write = Values(_diskWrite);
        // Instances : « 0 C: », « 1 D: E: », « 2 » sans lettre, et « _Total » qui n'est pas un disque.
        return [.. idle.Where(d => d.Key != "_Total").OrderBy(d => d.Key, StringComparer.Ordinal).Select(d =>
        {
            var parts = d.Key.Split(' ', 2);
            var name = parts.Length == 2 ? $"Disque {parts[0]} ({parts[1]})" : $"Disque {parts[0]}";
            return new PerfDisk(name, Math.Clamp(100 - d.Value, 0, 100), read.GetValueOrDefault(d.Key), write.GetValueOrDefault(d.Key));
        })];
    }

    private PerfNetwork[] Traffic()
    {
        var now = Environment.TickCount64;
        var seconds = Math.Max(0.2, (now - _trafficAt) / 1000.0);
        var totals = new Dictionary<string, (long, long)>();
        var result = new List<PerfNetwork>();
        try
        {
            foreach (var card in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (card.OperationalStatus != OperationalStatus.Up || card.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var stats = card.GetIPStatistics();
                totals[card.Id] = (stats.BytesReceived, stats.BytesSent);
                if (!_traffic.TryGetValue(card.Id, out var before)) continue; // vue pour la première fois : pas encore de débit
                result.Add(new(card.Name, card.Description, Math.Max(0, stats.BytesReceived - before.Received) * 8 / seconds, Math.Max(0, stats.BytesSent - before.Sent) * 8 / seconds));
            }
        }
        catch (NetworkInformationException) { }
        (_traffic, _trafficAt) = (totals, now);
        return [.. result.OrderBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    private void ReadAdapters()
    {
        // La liste des cartes change rarement (station d'accueil, carte externe) : relue toutes les 30 secondes.
        if (Environment.TickCount64 - _adaptersRead < 30_000) return;
        _adaptersRead = Environment.TickCount64;
        var adapters = new List<Adapter>();
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
                using (adapter)
                {
                    var d = adapter.Description1;
                    if ((d.Flags & AdapterFlags.Software) != 0) continue;
                    adapters.Add(new(d.Description.Trim(), $"luid_0x{d.Luid.HighPart:X8}_0x{d.Luid.LowPart:X8}", d.Luid.LowPart, d.Luid.HighPart, (long)(ulong)d.DedicatedVideoMemory, (long)(ulong)d.SharedSystemMemory));
                }
        }
        catch (SharpGen.Runtime.SharpGenException) { }
        _adapters = [.. adapters];
    }

    private PerfGpu[] Gpus()
    {
        ReadAdapters();
        if (_adapters.Length == 0) return [];
        // Instances : « pid_1234_luid_0x00000000_0x0000D4A1_phys_0_eng_3_engtype_VideoDecode ». Un moteur se partage entre
        // les programmes : leurs parts s'additionnent. Plusieurs moteurs du même type : le plus chargé compte.
        var engines = new Dictionary<(string Luid, string Engine, string Type), double>();
        foreach (var (name, value) in Values(_gpuEngine, sum: true))
        {
            int luid = name.IndexOf("luid_", StringComparison.Ordinal), phys = name.IndexOf("_phys_", StringComparison.Ordinal), eng = name.IndexOf("_eng_", StringComparison.Ordinal), type = name.IndexOf("_engtype_", StringComparison.Ordinal);
            if (luid < 0 || phys < luid || eng < phys || type < eng) continue;
            var key = (name[luid..phys], name[(eng + 5)..type], name[(type + 9)..]);
            engines[key] = engines.GetValueOrDefault(key) + value;
        }
        Dictionary<string, double> dedicated = Values(_gpuDedicated), shared = Values(_gpuShared);
        return [.. _adapters.Select(a =>
        {
            var mine = engines.Where(e => e.Key.Luid.Equals(a.Luid, StringComparison.OrdinalIgnoreCase)).ToList();
            double Of(string type) => Math.Clamp(mine.Where(e => e.Key.Type.Equals(type, StringComparison.OrdinalIgnoreCase)).Select(e => e.Value).DefaultIfEmpty().Max(), 0, 100);
            long Memory(Dictionary<string, double> values) => (long)values.Where(v => v.Key.StartsWith(a.Luid, StringComparison.OrdinalIgnoreCase)).Sum(v => v.Value);
            return new PerfGpu(a.Name, Math.Clamp(mine.Select(e => e.Value).DefaultIfEmpty().Max(), 0, 100), Of("3D"), Of("Copy"), Of("VideoEncode"), Of("VideoDecode"),
                Memory(dedicated), a.Dedicated, Memory(shared), a.Shared, Temperature(a));
        })];
    }

    private static double? Temperature(Adapter adapter)
    {
        const int adapterPerfData = 62;
        var open = new OpenAdapter { LuidLow = adapter.LuidLow, LuidHigh = adapter.LuidHigh };
        try
        {
            if (D3DKMTOpenAdapterFromLuid(ref open) != 0) return null;
            var data = new AdapterPerf();
            var query = new QueryAdapter { Handle = open.Handle, Type = adapterPerfData, Data = &data, Size = (uint)sizeof(AdapterPerf) };
            var status = D3DKMTQueryAdapterInfo(ref query);
            D3DKMTCloseAdapter(ref open.Handle);
            // En dixièmes de degré. Zéro : le pilote ne mesure rien (carte virtuelle, vieux pilote).
            return status == 0 && data.Temperature is > 0 and < 2000 ? data.Temperature / 10.0 : null;
        }
        catch (EntryPointNotFoundException) { return null; }
    }

    public void Dispose() { if (_query != 0) PdhCloseQuery(_query); }
}

/// <summary>Un relevé par seconde tant que l'objet existe, sur son propre fil. Rien n'est mesuré quand personne ne regarde.</summary>
public sealed class PerfMonitor : IDisposable
{
    private readonly ManualResetEventSlim _stop = new();

    public PerfMonitor(Action<PerfSample> sample)
    {
        new Thread(() =>
        {
            using var probe = new PerfProbe();
            while (!_stop.Wait(1000))
            {
                try { sample(probe.Read()); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { return; }
            }
        }) { IsBackground = true, Name = "PerrScale performances", Priority = ThreadPriority.BelowNormal }.Start();
    }

    public void Dispose() => _stop.Set();
}
