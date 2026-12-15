namespace PerrScale.Core.Transport;

public enum TransportKind { Direct, Relay }

/// <summary>Canal bidirectionnel fiable, ordonné et orienté message. Il ne chiffre rien : c'est le rôle de SecureChannel.</summary>
public interface ITransport : IAsyncDisposable
{
    TransportKind Kind { get; }
    string Description { get; }

    /// <summary>Se bloque tant que le réseau n'absorbe pas les données (contre-pression).</summary>
    ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct);

    /// <summary>Renvoie null quand le canal est fermé.</summary>
    ValueTask<byte[]?> ReceiveAsync(CancellationToken ct);
}
