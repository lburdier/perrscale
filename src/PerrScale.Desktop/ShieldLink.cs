using System.IO.Pipes;
using System.Text;
using PerrScale.Core.Monitoring;

namespace PerrScale.Desktop;

/// <summary>
/// Liaison entre l'écran de verrouillage et PerrScale, réservée au même compte Windows. L'écran y transmet le mot de passe saisi
/// (il ne sait pas le vérifier lui-même) et signale que le clavier ou la souris ont servi.
/// </summary>
public sealed class ShieldLink : IDisposable
{
    private const string Password = "P ", Keyboard = "K ", Mouse = "M ", Accepted = "O", Refused = "E ";
    private static string PipeName(string id) => "PerrScale.Verrou." + id;
    private static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    private static string Decode(string line) => Encoding.UTF8.GetString(Convert.FromBase64String(line[2..]));

    private readonly NamedPipeClientStream _pipe;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _writing = new(1, 1);

    private ShieldLink(NamedPipeClientStream pipe) => (_pipe, _reader, _writer) = (pipe, new StreamReader(pipe), new StreamWriter(pipe) { AutoFlush = true });

    // ---------------------------------------------------------------- côté écran

    public static ShieldLink Connect(string id)
    {
        var pipe = new NamedPipeClientStream(".", PipeName(id), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        pipe.Connect(5000);
        return new ShieldLink(pipe);
    }

    /// <summary>Null si le mot de passe est accepté, sinon l'explication à afficher. Une seule demande à la fois.</summary>
    public async Task<string?> CheckAsync(string password)
    {
        await WriteAsync(Password + Encode(password));
        var answer = await _reader.ReadLineAsync() ?? throw new EndOfStreamException();
        return answer == Accepted ? null : Decode(answer);
    }

    public async void Report(InputKind kind, string? device)
    {
        try { await WriteAsync((kind == InputKind.Keyboard ? Keyboard : Mouse) + Encode(device ?? "")); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { /* PerrScale s'est arrêté */ }
    }

    private async Task WriteAsync(string line)
    {
        await _writing.WaitAsync();
        try { await _writer.WriteLineAsync(line); }
        finally { _writing.Release(); }
    }

    public void Dispose() => _pipe.Dispose();

    // ---------------------------------------------------------------- côté PerrScale

    internal static NamedPipeServerStream CreateServer(string id) =>
        new(PipeName(id), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <param name="check">Vérifie un mot de passe : null s'il est accepté, sinon l'explication.</param>
    internal static async Task ServeAsync(NamedPipeServerStream pipe, Func<string, Task<string?>> check, Action<InputKind, string?> used)
    {
        try
        {
            await pipe.WaitForConnectionAsync();
            using var reader = new StreamReader(pipe, leaveOpen: true);
            await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            while (await reader.ReadLineAsync() is { Length: >= 2 } line)
            {
                var text = Decode(line);
                switch (line[..2])
                {
                    case Password: await writer.WriteLineAsync(await check(text) is { } refusal ? Refused + Encode(refusal) : Accepted); break;
                    case Keyboard: used(InputKind.Keyboard, text.Length == 0 ? null : text); break;
                    case Mouse: used(InputKind.Mouse, text.Length == 0 ? null : text); break;
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or FormatException or InvalidOperationException) { /* l'écran est terminé */ }
    }
}
