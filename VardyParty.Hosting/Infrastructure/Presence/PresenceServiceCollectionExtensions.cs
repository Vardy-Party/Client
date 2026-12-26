using System.Net.WebSockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VardyParty.Auth;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;

namespace VardyParty.Hosting;

/// <summary>Viewer nicknames and who is watching. Both calls go by the first-party routing policy.</summary>
internal static class PresenceServiceCollectionExtensions
{
    public static IServiceCollection AddPresence(this IServiceCollection services, bool ignoreSslCertificateErrors)
    {
        services.TryAddSingleton<StreamHealthDataCollectionPreference>();
        services.TryAddSingleton<VpnReconnectToastPolicy>();
        services.TryAddSingleton<PresenceNoticeFeed>();
        services.TryAddSingleton<PresenceSession>();

        services.AddHttpClient<INicknameService, NicknameService>()
            .AddHttpMessageHandler<Auth0ApiTokenHandler>()
            .ConfigurePrimaryHttpMessageHandler(sp => FirstPartyApiRoutingHandler.Create(sp, ignoreSslCertificateErrors))
            .ConfigureHttpClient((sp, client) =>
            {
                var baseUrl = sp.GetRequiredService<IOptions<APISettings>>().Value.HeadlessBaseUrl?.Trim().TrimEnd('/');
                if (!string.IsNullOrWhiteSpace(baseUrl))
                {
                    client.BaseAddress = new Uri(baseUrl + "/");
                }

                client.Timeout = TimeSpan.FromSeconds(20);
            });

        services.TryAddSingleton(sp =>
        {
            var invoker = new HttpMessageInvoker(FirstPartyApiRoutingHandler.Create(sp, ignoreSslCertificateErrors));
            return new PresenceSocketClient(
                sp.GetRequiredService<PresenceSession>(),
                sp.GetRequiredService<IAuthTokenProvider>(),
                (uri, token, cancellationToken) => ConnectAsync(invoker, uri, token, cancellationToken),
                PresenceSocketClient.SocketUri(
                    sp.GetRequiredService<IOptions<APISettings>>().Value.HeadlessBaseUrl, Guid.NewGuid()),
                sp.GetRequiredService<ILogger<PresenceSocketClient>>());
        });
        services.TryAddSingleton<IPresenceRuntime, PresenceRuntime>();
        return services;
    }

    internal static async Task<WebSocket> ConnectAsync(
        HttpMessageInvoker invoker,
        Uri uri,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.SetRequestHeader("Authorization", "Bearer " + accessToken);
            // The loop sends its own pings.
            socket.Options.KeepAliveInterval = TimeSpan.Zero;
            await socket.ConnectAsync(uri, invoker, cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
