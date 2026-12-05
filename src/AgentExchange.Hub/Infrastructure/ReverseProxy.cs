using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace AgentExchange.Hub.Infrastructure;

/// <summary>
/// Opt-in support for running behind a TLS-terminating reverse proxy (Caddy, nginx, Tailscale serve):
/// <c>Hub:ForwardedHeaders:Enabled=true</c> makes the client IP and scheme come from <c>X-Forwarded-*</c>, but only
/// when the request arrives from loopback or a configured <c>KnownProxies</c>/<c>KnownNetworks</c> entry.
/// </summary>
public static class ReverseProxy
{
    public static bool Configure(IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection($"{HubOptions.Section}:{nameof(HubOptions.ForwardedHeaders)}").Get<ForwardedHeadersSettings>();
        if (settings is not { Enabled: true })
        {
            return false;
        }

        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.ForwardLimit = 1;
            foreach (var proxy in settings.KnownProxies)
            {
                o.KnownProxies.Add(IPAddress.Parse(proxy));
            }

            foreach (var network in settings.KnownNetworks)
            {
                o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
            }
        });
        return true;
    }
}
