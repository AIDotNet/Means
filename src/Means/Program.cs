using System.Net;
using Means.Composition;
using Means.Configuration;
using Means.Endpoints.Cluster;
using Means.Endpoints.Console;
using Means.Endpoints.Metrics;
using Means.Endpoints.S3;
using Means.Middleware;
using Means.Serialization;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateSlimBuilder(args);
builder.ConfigureMeansStructuredLogging();

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, MeansJsonContext.Default);
});

// Forwarded headers are opt-in. Trusting them unconditionally lets any client forge
// X-Forwarded-For and rotate its rate-limit/lockout partition on every login attempt.
// The decision is made lazily so test hosts and late configuration sources are honored.
builder.Services.AddOptions<ForwardedHeadersOptions>()
    .Configure<IConfiguration>((options, configuration) =>
    {
        var network = configuration.GetSection("Means:Network").Get<NetworkOptions>() ?? new NetworkOptions();
        var trustForwardedHeaders = network.TrustAllProxies
            || network.TrustedProxies is { Length: > 0 }
            || network.TrustedNetworks is { Length: > 0 };
        if (!trustForwardedHeaders)
        {
            options.ForwardedHeaders = ForwardedHeaders.None;
            return;
        }

        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedHost | ForwardedHeaders.XForwardedProto;
        options.ForwardLimit = 1;
        if (network.TrustAllProxies)
        {
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            return;
        }

        foreach (var proxy in network.TrustedProxies ?? [])
        {
            if (IPAddress.TryParse(proxy, out var address))
            {
                options.KnownProxies.Add(address);
            }
        }

        foreach (var trustedNetwork in network.TrustedNetworks ?? [])
        {
            if (System.Net.IPNetwork.TryParse(trustedNetwork, out var parsed))
            {
                options.KnownIPNetworks.Add(parsed);
            }
        }
    });

builder.Services.AddMeansDataPlane(builder.Configuration, builder.Environment);

var app = builder.Build();

app.UseForwardedHeaders();
app.UseMeansStructuredRequestLogging();
app.UseConsoleSecurityHeaders();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();
app.UseMeansApiRateLimits();
app.UseConsoleApiErrors();
app.UseMeansRequestBodyLimits();

app.MapConsoleApi();
app.MapMeansMetrics();
app.MapMeansClusterDataPlane();

// All S3-compatible data-plane requests are resolved by the S3 endpoint router.
// Keeping route mapping behind an extension makes Program.cs stay as the composition root only.
app.MapMeansS3DataPlane(app.Configuration);

app.MapFallbackToFile("index.html");

await app.RunAsync();

public partial class Program;
