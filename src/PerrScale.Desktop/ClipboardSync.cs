using System.Security.Cryptography;
using System.Text;
using PerrScale.Core.Protocol;

namespace PerrScale.Desktop;

/// <summary>
/// Synchronise texte et images. Seuls les changements survenus pendant la session sont transmis, et les contenus marqués
/// confidentiels par les gestionnaires de mots de passe sont ignorés.
/// </summary>
public sealed unsafe class ClipboardSync : IDisposable
{
    private static readonly uint ExcludeFormat = Native.RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
    private readonly Action<ClipboardContent> _changed;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _wake = new();
    private volatile bool _stop;
    private ClipboardContent? _incoming;
    private byte[]? _lastHash;

    public ClipboardSync(Action<ClipboardContent> changed)
    {
        _changed = changed;
        _thread = new Thread(Run) { IsBackground = true, Name = "PerrScale presse-papiers" };
        _thread.Start();
    }

    /// <summary>Contenu reçu de l'autre machine, à placer dans le presse-papiers local.</summary>
    public void Set(ClipboardContent content)
    {
        Interlocked.Exchange(ref _incoming, content);
        _wake.Set();
    }

    private void Run()
    {
        var sequence = Native.GetClipboardSequenceNumber();
        while (!_stop)
        {
            _wake.Wait(400);
            _wake.Reset();
            if (_stop) return;
            if (Interlocked.Exchange(ref _incoming, null) is { } incoming)
            {
                _lastHash = Hash(incoming);
                if (!TryWrite(incoming)) continue;
                sequence = Native.GetClipboardSequenceNumber();
                continue;
            }
            var current = Native.GetClipboardSequenceNumber();
            if (current == sequence) continue;
            sequence = current;
            if (TryRead() is not { } content) continue;
            var hash = Hash(content);
            if (_lastHash is not null && hash.AsSpan().SequenceEqual(_lastHash)) continue; // écho de ce qu'on vient de recevoir
            _lastHash = hash;
            _changed(content);
        }
    }

    private static byte[] Hash(ClipboardContent c) => SHA256.HashData(c.Data);

    private static bool Open()
    {
        // Une autre application peut le tenir ouvert un court instant.
        for (var i = 0; i < 10; i++)
        {
            if (Native.OpenClipboard(0)) return true;
            Thread.Sleep(20);
        }
        return false;
    }

    private static ClipboardContent? TryRead()
    {
        if (!Open()) return null;
        try
        {
            if (Native.IsClipboardFormatAvailable(ExcludeFormat)) return null;
            if (Native.IsClipboardFormatAvailable(Native.CF_UNICODETEXT))
            {
                var bytes = ReadGlobal(Native.CF_UNICODETEXT);
                if (bytes is null) return null;
                var text = Encoding.Unicode.GetString(bytes);
                var end = text.IndexOf('\0');
                return ClipboardContent.FromText(end < 0 ? text : text[..end]);
            }
            if (Native.IsClipboardFormatAvailable(Native.CF_DIB) && ReadGlobal(Native.CF_DIB) is { } dib) return new ClipboardContent(ClipboardKind.Image, dib);
            return null;
        }
        finally { Native.CloseClipboard(); }
    }

    private static byte[]? ReadGlobal(uint format)
    {
        var handle = Native.GetClipboardData(format);
        if (handle == 0) return null;
        var size = Native.GlobalSize(handle);
        if (size is 0 or > ClipboardContent.MaxSize) return null;
        var pointer = Native.GlobalLock(handle);
        if (pointer is null) return null;
        try { return new Span<byte>(pointer, (int)size).ToArray(); }
        finally { Native.GlobalUnlock(handle); }
    }

    private static bool TryWrite(ClipboardContent content)
    {
        var format = content.Kind == ClipboardKind.Text ? Native.CF_UNICODETEXT : Native.CF_DIB;
        var data = content.Kind == ClipboardKind.Text ? Encoding.Unicode.GetBytes(content.Text + "\0") : content.Data;
        if (content.Kind == ClipboardKind.Image && data.Length < sizeof(Native.BITMAPINFOHEADER)) return false;
        if (!Open()) return false;
        try
        {
            Native.EmptyClipboard();
            var handle = Native.GlobalAlloc(0x0002, (nuint)data.Length);
            if (handle == 0) return false;
            data.CopyTo(new Span<byte>(Native.GlobalLock(handle), data.Length));
            Native.GlobalUnlock(handle);
            if (Native.SetClipboardData(format, handle) != 0) return true;
            Native.GlobalFree(handle);
            return false;
        }
        finally { Native.CloseClipboard(); }
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        _thread.Join(1000);
    }
}
