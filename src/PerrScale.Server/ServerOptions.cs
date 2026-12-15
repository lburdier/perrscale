namespace PerrScale.Server;

/// <summary>Section « PerrScale » de appsettings.json, ou variables d'environnement PerrScale__NomOption.</summary>
public sealed class ServerOptions
{
    /// <summary>Clé partagée exigée des clients. Vide = serveur ouvert à tous (à éviter sur Internet).</summary>
    public string? AccessKey { get; set; }

    public bool EnableSignaling { get; set; } = true;
    public bool EnableRelay { get; set; } = true;

    /// <summary>Port UDP du service STUN intégré ; 0 pour le désactiver.</summary>
    public int StunPort { get; set; } = 3478;

    /// <summary>Serveurs STUN supplémentaires annoncés aux clients, au format « hôte:port ».</summary>
    public string[] StunServers { get; set; } = [];

    /// <summary>Adresse publique du relais s'il est hébergé sur une autre machine que la signalisation.</summary>
    public string? RelayUrl { get; set; }

    /// <summary>Secret de signature des jetons de relais. À partager entre les deux machines si le relais est séparé.</summary>
    public string? RelaySecret { get; set; }

    public int MaxRelaySessions { get; set; } = 200;

    /// <summary>Débit maximal par session relayée, en Mbit/s ; 0 = illimité.</summary>
    public double RelayMbpsPerSession { get; set; }

    /// <summary>À activer uniquement derrière un proxy inverse de confiance (lit X-Forwarded-For).</summary>
    public bool TrustForwardedHeaders { get; set; }
}
