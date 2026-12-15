using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace PerrScale.Core.Protocol;

public enum MouseKind : byte { Move, Button, Wheel, HorizontalWheel }
public enum MouseButtonId : byte { Left, Right, Middle, X1, X2 }

/// <summary>Coordonnées normalisées (0..65535) dans l'écran affiché : indépendantes de l'échelle côté contrôleur.</summary>
public readonly record struct MouseMessage(MouseKind Kind, MouseButtonId Button, bool Down, ushort X, ushort Y, short Delta)
{
    public byte[] Write()
    {
        var b = new byte[9];
        b[0] = (byte)Kind;
        b[1] = (byte)Button;
        b[2] = Down ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(3), X);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(5), Y);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(7), Delta);
        return b;
    }

    public static MouseMessage Read(ReadOnlySpan<byte> b)
    {
        if (b.Length != 9 || b[0] > 3 || b[1] > 4) throw new InvalidDataException("Message souris invalide.");
        return new((MouseKind)b[0], (MouseButtonId)b[1], b[2] != 0, BinaryPrimitives.ReadUInt16LittleEndian(b[3..]),
            BinaryPrimitives.ReadUInt16LittleEndian(b[5..]), BinaryPrimitives.ReadInt16LittleEndian(b[7..]));
    }
}

public readonly record struct KeyMessage(ushort ScanCode, ushort VirtualKey, bool Extended, bool Down)
{
    public byte[] Write()
    {
        var b = new byte[5];
        BinaryPrimitives.WriteUInt16LittleEndian(b, ScanCode);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), VirtualKey);
        b[4] = (byte)((Extended ? 1 : 0) | (Down ? 2 : 0));
        return b;
    }

    public static KeyMessage Read(ReadOnlySpan<byte> b)
    {
        if (b.Length != 5) throw new InvalidDataException("Message clavier invalide.");
        return new(BinaryPrimitives.ReadUInt16LittleEndian(b), BinaryPrimitives.ReadUInt16LittleEndian(b[2..]), (b[4] & 1) != 0, (b[4] & 2) != 0);
    }
}

public enum RectCodec : byte { Solid = 0, Jpeg = 1 }

/// <summary>Zone modifiée de l'écran. Pour Solid, Data contient 4 octets BGRA.</summary>
public sealed record FrameRect(int X, int Y, int Width, int Height, RectCodec Codec, ReadOnlyMemory<byte> Data);

public sealed record VideoFrame(uint Id, int MonitorId, int Width, int Height, IReadOnlyList<FrameRect> Rects)
{
    private const int HeaderSize = 18, RectHeader = 13;

    public byte[] Write()
    {
        var b = new byte[HeaderSize + Rects.Sum(r => RectHeader + r.Data.Length)];
        BinaryPrimitives.WriteUInt32LittleEndian(b, Id);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), MonitorId);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), Width);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(12), Height);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(16), checked((ushort)Rects.Count));
        var at = HeaderSize;
        foreach (var r in Rects)
        {
            var h = b.AsSpan(at);
            BinaryPrimitives.WriteUInt16LittleEndian(h, checked((ushort)r.X));
            BinaryPrimitives.WriteUInt16LittleEndian(h[2..], checked((ushort)r.Y));
            BinaryPrimitives.WriteUInt16LittleEndian(h[4..], checked((ushort)r.Width));
            BinaryPrimitives.WriteUInt16LittleEndian(h[6..], checked((ushort)r.Height));
            h[8] = (byte)r.Codec;
            BinaryPrimitives.WriteInt32LittleEndian(h[9..], r.Data.Length);
            r.Data.Span.CopyTo(h[RectHeader..]);
            at += RectHeader + r.Data.Length;
        }
        return b;
    }

    /// <summary>Lecture défensive : un hôte compromis ne doit pas pouvoir faire écrire le décodeur hors de son image.</summary>
    public static VideoFrame Read(ReadOnlyMemory<byte> body)
    {
        var b = body.Span;
        if (b.Length < HeaderSize) throw new InvalidDataException("Image tronquée.");
        var width = BinaryPrimitives.ReadInt32LittleEndian(b[8..]);
        var height = BinaryPrimitives.ReadInt32LittleEndian(b[12..]);
        if (width is < 1 or > 32768 || height is < 1 or > 32768 || (long)width * height > 150_000_000) throw new InvalidDataException("Dimensions d'image invalides.");
        int count = BinaryPrimitives.ReadUInt16LittleEndian(b[16..]);
        var rects = new List<FrameRect>(count);
        var at = HeaderSize;
        for (var i = 0; i < count; i++)
        {
            if (b.Length - at < RectHeader) throw new InvalidDataException("Image tronquée.");
            var h = b[at..];
            int x = BinaryPrimitives.ReadUInt16LittleEndian(h), y = BinaryPrimitives.ReadUInt16LittleEndian(h[2..]);
            int w = BinaryPrimitives.ReadUInt16LittleEndian(h[4..]), hgt = BinaryPrimitives.ReadUInt16LittleEndian(h[6..]);
            var codec = (RectCodec)h[8];
            var length = BinaryPrimitives.ReadInt32LittleEndian(h[9..]);
            if (w == 0 || hgt == 0 || x + w > width || y + hgt > height || length < 0 || length > b.Length - at - RectHeader
                || codec > RectCodec.Jpeg || codec == RectCodec.Solid && length != 4) throw new InvalidDataException("Zone d'image invalide.");
            rects.Add(new FrameRect(x, y, w, hgt, codec, body.Slice(at + RectHeader, length)));
            at += RectHeader + length;
        }
        return new VideoFrame(BinaryPrimitives.ReadUInt32LittleEndian(b), BinaryPrimitives.ReadInt32LittleEndian(b[4..]), width, height, rects);
    }
}

/// <summary>Forme du pointeur : BGRA prémultiplié. Largeur nulle = pointeur masqué.</summary>
public sealed record CursorShapeMessage(int Width, int Height, int HotX, int HotY, byte[] Pixels)
{
    public byte[] Write()
    {
        var b = new byte[8 + Pixels.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)Width);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), (ushort)Height);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), (ushort)HotX);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(6), (ushort)HotY);
        Pixels.CopyTo(b, 8);
        return b;
    }

    public static CursorShapeMessage Read(ReadOnlySpan<byte> b)
    {
        if (b.Length < 8) throw new InvalidDataException("Pointeur invalide.");
        int w = BinaryPrimitives.ReadUInt16LittleEndian(b), h = BinaryPrimitives.ReadUInt16LittleEndian(b[2..]);
        if (w > 256 || h > 256 || b.Length != 8 + w * h * 4) throw new InvalidDataException("Pointeur invalide.");
        return new(w, h, BinaryPrimitives.ReadUInt16LittleEndian(b[4..]), BinaryPrimitives.ReadUInt16LittleEndian(b[6..]), b[8..].ToArray());
    }
}

public enum ClipboardKind : byte { Text = 1, Image = 2 }

/// <summary>Presse-papiers : texte, ou image au format DIB de Windows transmis tel quel.</summary>
public sealed record ClipboardContent(ClipboardKind Kind, byte[] Data)
{
    public const int MaxSize = 32 * 1024 * 1024;

    public static ClipboardContent FromText(string text) => new(ClipboardKind.Text, Encoding.UTF8.GetBytes(text));
    public string Text => Encoding.UTF8.GetString(Data);

    public byte[] Write()
    {
        using var output = new MemoryStream();
        output.WriteByte((byte)Kind);
        using (var deflate = new DeflateStream(output, CompressionLevel.Fastest)) deflate.Write(Data);
        return output.ToArray();
    }

    public static ClipboardContent Read(ReadOnlySpan<byte> b)
    {
        if (b.Length < 2 || b[0] is not (1 or 2)) throw new InvalidDataException("Presse-papiers invalide.");
        using var deflate = new DeflateStream(new MemoryStream(b[1..].ToArray()), CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = deflate.Read(buffer)) > 0)
        {
            if (output.Length + read > MaxSize) throw new InvalidDataException("Presse-papiers trop volumineux.");
            output.Write(buffer, 0, read);
        }
        return new((ClipboardKind)b[0], output.ToArray());
    }
}

public readonly record struct FileChunk(int Id, long Offset, ReadOnlyMemory<byte> Data)
{
    public byte[] Write()
    {
        var b = new byte[12 + Data.Length];
        BinaryPrimitives.WriteInt32LittleEndian(b, Id);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(4), Offset);
        Data.Span.CopyTo(b.AsSpan(12));
        return b;
    }

    public static FileChunk Read(ReadOnlyMemory<byte> b) => b.Length < 12
        ? throw new InvalidDataException("Morceau de fichier invalide.")
        : new(BinaryPrimitives.ReadInt32LittleEndian(b.Span), BinaryPrimitives.ReadInt64LittleEndian(b.Span[4..]), b[12..]);
}

public readonly record struct FileAck(int Id, long Received)
{
    public byte[] Write()
    {
        var b = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(b, Id);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(4), Received);
        return b;
    }

    public static FileAck Read(ReadOnlySpan<byte> b) => b.Length != 12
        ? throw new InvalidDataException("Accusé de fichier invalide.")
        : new(BinaryPrimitives.ReadInt32LittleEndian(b), BinaryPrimitives.ReadInt64LittleEndian(b[4..]));
}
