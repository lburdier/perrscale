using Microsoft.AspNetCore.HttpOverrides;
using PerrScale.Server;

await ServerApp.Build(args).RunAsync();

public static class ServerApp
{
    /// <summary>Construit l'application ; utilisé tel quel par les tests d'intégration.</summary>
    public static WebApplication Build(string[] args, Action<ServerOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
        var options = builder.Configuration.GetSection("PerrScale").Get<ServerOptions>() ?? new ServerOptions();
        configure?.Invoke(options);

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<RelayTokens>();
        builder.Services.AddSingleton<SignalingHub>();
        builder.Services.AddSingleton<RelayHub>();
        if (options.EnableSignaling) builder.Services.AddHostedService<StunService>();
        if (options.TrustForwardedHeaders)
            builder.Services.Configure<ForwardedHeadersOptions>(o =>
            {
                o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                o.KnownNetworks.Clear();
                o.KnownProxies.Clear();
            });

        var app = builder.Build();
        if (options.TrustForwardedHeaders) app.UseForwardedHeaders();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });

        app.MapGet("/", () => "Serveur PerrScale");
        app.MapGet("/health", (SignalingHub signaling, RelayHub relay) => new
        {
            status = "ok", devices = signaling.OnlineDevices, relaySessions = relay.ActiveSessions, relayedBytes = relay.BytesRelayed
        });
        if (options.EnableSignaling) app.Map("/ws", (HttpContext c, SignalingHub hub) => hub.HandleAsync(c));
        if (options.EnableRelay) app.Map("/relay", (HttpContext c, RelayHub hub) => hub.HandleAsync(c));

        if (string.IsNullOrEmpty(options.AccessKey))
            app.Logger.LogWarning("Aucune clé d'accès définie (PerrScale:AccessKey) : n'importe qui peut utiliser ce serveur.");
        return app;
    }
}
