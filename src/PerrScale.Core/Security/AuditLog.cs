using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PerrScale.Core.Security;

public sealed record AuditEntry(DateTimeOffset Time, string Event, string? PeerId, string? PeerName, string? Detail, string Previous, string Hash);

/// <summary>
/// Journal des connexions (une ligne JSON par événement). Chaque ligne contient l'empreinte de la précédente :
/// supprimer ou modifier une ligne au milieu rompt la chaîne et devient détectable.
/// </summary>
public sealed class AuditLog
{
    private readonly string _path;
    private readonly object _gate = new();
    private string? _last;
    private const string Genesis = "0";

    public AuditLog(string path) => _path = path;

    public event Action<AuditEntry>? Written;

    public void Write(string @event, string? peerId = null, string? peerName = null, string? detail = null)
    {
        AuditEntry entry;
        lock (_gate)
        {
            _last ??= ReadAll().LastOrDefault()?.Hash ?? Genesis;
            var time = DateTimeOffset.Now;
            entry = new AuditEntry(time, @event, peerId, peerName, detail, _last, ComputeHash(time, @event, peerId, peerName, detail, _last));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            using (var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                stream.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry) + "\n"));
            _last = entry.Hash;
        }
        Written?.Invoke(entry);
    }

    public IReadOnlyList<AuditEntry> ReadAll()
    {
        if (!File.Exists(_path)) return [];
        var entries = new List<AuditEntry>();
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            try { if (JsonSerializer.Deserialize<AuditEntry>(line) is { } e) entries.Add(e); }
            catch (JsonException) { /* ligne altérée : VerifyChain le signalera */ }
        }
        return entries;
    }

    public bool VerifyChain()
    {
        var previous = Genesis;
        foreach (var e in ReadAll())
        {
            if (e.Previous != previous || e.Hash != ComputeHash(e.Time, e.Event, e.PeerId, e.PeerName, e.Detail, e.Previous)) return false;
            previous = e.Hash;
        }
        return true;
    }

    private static string ComputeHash(DateTimeOffset time, string ev, string? id, string? name, string? detail, string previous) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new object?[] { time.ToUnixTimeMilliseconds(), ev, id, name, detail, previous })));
}
