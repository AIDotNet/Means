using Means.Core;
using Means.Configuration;
using Means.Infrastructure.XlFs;
using Means.Protocol.S3;
using Means.Security;
using Means.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
#if MEANS_OPENTELEMETRY
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
#endif

namespace Means.Composition;

/// <summary>
/// Dependency-injection registration for the Means data plane.
/// The host project owns wiring decisions, while Core, Protocol, and Infrastructure projects stay
/// independent from ASP.NET Core bootstrapping concerns.
/// </summary>
public static class MeansDataPlaneServiceCollectionExtensions
{
    public static IServiceCollection AddMeansDataPlane(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        ValidateConsoleDefaults(configuration, environment);

        // Configuration sections intentionally mirror project boundaries:
        // Means:S3 configures protocol/address behavior, while Means:Storage configures local durability.
        services.Configure<S3AddressingOptions>(configuration.GetSection("Means:S3"));
        services.Configure<XlFsOptions>(configuration.GetSection("Means:Storage"));
        services.Configure<ClusterOptions>(configuration.GetSection("Means:Cluster"));
        services.Configure<ConsoleOptions>(configuration.GetSection("Means:Console"));
        services.Configure<EncryptionOptions>(configuration.GetSection("Means:Encryption"));
        services.Configure<RequestLimitsOptions>(configuration.GetSection("Means:RequestLimits"));
        services.Configure<MeansRateLimitOptions>(configuration.GetSection("Means:RateLimits"));
        services.Configure<TelemetryOptions>(configuration.GetSection("Means:Telemetry"));
#if MEANS_OPENTELEMETRY
        AddMeansOpenTelemetry(services, configuration);
#endif

        services.AddSingleton<IKmsKeyProvider>(sp =>
        {
            var encryptionOptions = sp.GetRequiredService<IOptions<EncryptionOptions>>().Value;
            var storageOptions = sp.GetRequiredService<IOptions<XlFsOptions>>().Value;
            var firstRoot = storageOptions.Disks
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(ResolveStoragePath)
                .FirstOrDefault() ?? ResolveStoragePath(storageOptions.ObjectsPath);
            var fallbackKeyPath = Path.Combine(firstRoot, ".means.sys", "meta", "kms-master.key");
            return new LocalKmsKeyProvider(
                encryptionOptions.MasterKeyBase64,
                encryptionOptions.KmsKeys,
                encryptionOptions.DefaultKmsKeyId,
                fallbackKeyPath);
        });
        services.AddSingleton<IServerSideEncryptionProvider>(sp =>
        {
            var encryptionOptions = sp.GetRequiredService<IOptions<EncryptionOptions>>().Value;
            return new ChunkedAesGcmEncryptionProvider(
                sp.GetRequiredService<IKmsKeyProvider>(),
                encryptionOptions.ChunkSizeBytes);
        });

        // XlFs is the storage backend; metadata is handled by the in-process MeansLogDb.
        services.AddSingleton<IStorageClassPolicy>(IStorageClassPolicy.Default);
        services.AddSingleton(sp =>
        {
            var clusterOpts = sp.GetRequiredService<IOptions<ClusterOptions>>().Value;
            return new HybridLogicalClock(clusterOpts.ResolveSelfNodeId());
        });
        services.AddSingleton<IClusterHttpClientFactory, DefaultClusterHttpClientFactory>();
        services.AddSingleton<ClusterPeerStateRegistry>();
        services.AddSingleton<IClusterPeerClient, HttpClusterPeerClient>();
        services.AddSingleton(sp =>
        {
            var seed = configuration["Means:Cluster:PlacementSeed"] ?? "means-v1";
            return new FreeSpaceWeightedPoolPlanner(seed);
        });
        services.AddSingleton<IObjectPlacementPlanner>(sp =>
        {
            var strategy = configuration["Means:Cluster:PlacementStrategy"];
            var seed = configuration["Means:Cluster:PlacementSeed"] ?? "means-v1";
            return string.Equals(strategy, "DeterministicHash", StringComparison.OrdinalIgnoreCase)
                ? new DeterministicObjectPlacementPlanner(seed)
                : sp.GetRequiredService<FreeSpaceWeightedPoolPlanner>();
        });
        services.AddSingleton<XlFsStore>();
        services.AddSingleton<IClusterControlPlaneCoordinator, ClusterControlPlaneCoordinator>();
        services.AddSingleton<ClusterRoutingObjectStore>();
        services.AddSingleton<IObjectStore>(services => services.GetRequiredService<ClusterRoutingObjectStore>());
        services.AddSingleton<IObjectLockStore>(services => services.GetRequiredService<ClusterRoutingObjectStore>());
        services.AddSingleton<IQuotaStore>(services => services.GetRequiredService<XlFsStore>());
        services.AddSingleton<IAccessKeyStore>(services => services.GetRequiredService<XlFsStore>());
        services.AddSingleton<IBucketEncryptionStore>(services => services.GetRequiredService<XlFsStore>());
        services.AddSingleton<IIamStore>(services => services.GetRequiredService<XlFsStore>());
        services.AddSingleton<IBucketPolicyRepository>(services => services.GetRequiredService<XlFsStore>());
        services.AddSingleton<IConsoleStore>(services => services.GetRequiredService<XlFsStore>());
        services.AddSingleton<IClusterStore>(services => services.GetRequiredService<XlFsStore>());
        services.AddSingleton<IClusterShardStore>(services => services.GetRequiredService<XlFsStore>());
        services.AddSingleton<IClusterShardTransport, HttpClusterShardTransport>();
        services.AddSingleton<IErasureCodingProfileStore>(services => services.GetRequiredService<XlFsStore>());
        services.AddSingleton<IMetadataMaintenanceStore>(services => services.GetRequiredService<XlFsStore>());
        services.AddSingleton<IStorageMaintenanceOperations>(services => services.GetRequiredService<XlFsStore>());
        services.AddSingleton<IReplicationStore>(services => services.GetRequiredService<XlFsStore>());
        services.AddSingleton<IObjectReplicationClient, HttpObjectReplicationClient>();
        services.AddSingleton<ReplicationWorkerService>();
        services.AddSingleton<IBackgroundTaskRegistry, BackgroundTaskRegistry>();
        services.AddSingleton<IBackgroundTaskManager, BackgroundTaskManager>();
        services.AddSingleton<LocalClusterNodeHeartbeatService>();
        services.AddSingleton<PoolDrainMigrationService>();
        services.AddSingleton<UploadConcurrencyLimiter>();
        services.AddSingleton<ApiRateLimitStore>();
        services.AddSingleton<LoginAttemptTracker>();

        services.AddSingleton<BucketPolicyEvaluator>();
        services.AddSingleton<SigV4RequestVerifier>();
        services.AddSingleton<SystemSettingsService>();
        services.AddHostedService<MetadataStoreWarmupService>();
        services.AddHostedService(sp => sp.GetRequiredService<LocalClusterNodeHeartbeatService>());
        services.AddHostedService(sp => sp.GetRequiredService<PoolDrainMigrationService>());
        services.AddHostedService<DiskHealthIsolationService>();
        services.AddHostedService<ReplicaRepairService>();
        services.AddHostedService<StorageMaintenanceService>();
        services.AddHostedService<MultipartUploadCleanupService>();
        services
            .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "Means.Console";
                options.Cookie.HttpOnly = true;
                options.Cookie.IsEssential = true;
                options.Cookie.SameSite = SameSiteMode.Strict;
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                options.Cookie.Path = "/";
                options.SlidingExpiration = true;
                options.LoginPath = "/";
                options.Events.OnRedirectToLogin = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
                options.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
                options.Events.OnValidatePrincipal = async context =>
                {
                    // Invalidates existing cookies as soon as the configured credentials or IAM user state change.
                    var consoleOptions = context.HttpContext.RequestServices
                        .GetRequiredService<IOptions<ConsoleOptions>>().Value;
                    var userName = context.Principal?.Identity?.Name;
                    var stamp = context.Principal?.FindFirst(ConsoleCredentials.SecurityStampClaim)?.Value;
                    var authSource = context.Principal?.FindFirst(ConsoleCredentials.AuthSourceClaim)?.Value;

                    if (string.Equals(authSource, ConsoleCredentials.IamAuthSource, StringComparison.Ordinal))
                    {
                        if (!string.IsNullOrWhiteSpace(userName))
                        {
                            var iamStore = context.HttpContext.RequestServices.GetRequiredService<IIamStore>();
                            var iamUser = await iamStore.GetUserAsync(userName, context.HttpContext.RequestAborted);
                            if (iamUser is { Enabled: true, ConsoleRole: not null }
                                && !string.IsNullOrWhiteSpace(iamUser.ConsolePasswordHash))
                            {
                                var expected = ConsoleCredentials.ComputeUserSecurityStamp(
                                    iamUser.UserName,
                                    iamUser.ConsolePasswordHash,
                                    iamUser.ConsoleRole.Value);
                                if (ConsoleCredentials.SecurityStampMatchesExpected(expected, stamp))
                                {
                                    return;
                                }
                            }
                        }
                    }
                    else if (ConsoleCredentials.SecurityStampMatchesForUser(consoleOptions, userName, stamp))
                    {
                        return;
                    }

                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                };
            });
        services.AddAuthorization(options =>
        {
            options.AddPolicy(
                ConsolePolicyNames.Admin,
                policy => policy.RequireRole(nameof(ConsoleUserRole.Admin)));
            options.AddPolicy(
                ConsolePolicyNames.Operator,
                policy => policy.RequireRole(
                    nameof(ConsoleUserRole.Admin),
                    nameof(ConsoleUserRole.Operator)));
            options.AddPolicy(
                ConsolePolicyNames.Auditor,
                policy => policy.RequireRole(
                    nameof(ConsoleUserRole.Admin),
                    nameof(ConsoleUserRole.Auditor)));
            options.AddPolicy(
                ConsolePolicyNames.ReadOnly,
                policy => policy.RequireRole(
                    nameof(ConsoleUserRole.Admin),
                    nameof(ConsoleUserRole.Operator),
                    nameof(ConsoleUserRole.Auditor),
                    nameof(ConsoleUserRole.ReadOnly)));
        });

        return services;
    }

#if MEANS_OPENTELEMETRY
    private static void AddMeansOpenTelemetry(IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection("Means:Telemetry").Get<TelemetryOptions>() ?? new TelemetryOptions();
        if (!options.Enabled)
        {
            return;
        }

        var serviceName = string.IsNullOrWhiteSpace(options.ServiceName) ? "Means" : options.ServiceName.Trim();
        var serviceVersion = string.IsNullOrWhiteSpace(options.ServiceVersion)
            ? MeansVersion.Current
            : options.ServiceVersion.Trim();
        var sampleRatio = Math.Clamp(options.SampleRatio, 0.0, 1.0);
        services.AddOpenTelemetry()
            .WithTracing(tracing =>
            {
                tracing
                    .SetResourceBuilder(ResourceBuilder.CreateDefault().AddService(
                        serviceName: serviceName,
                        serviceVersion: serviceVersion,
                        serviceInstanceId: Environment.MachineName))
                    .AddSource(MeansTelemetry.ActivitySourceName)
                    .AddAspNetCoreInstrumentation(instrumentation =>
                    {
                        instrumentation.RecordException = true;
                        instrumentation.EnrichWithHttpRequest = (activity, request) =>
                        {
                            activity.SetTag("means.http.path", request.Path.Value);
                            activity.SetTag("means.http.host", request.Host.Value);
                        };
                    });

                if (sampleRatio < 1.0)
                {
                    tracing.SetSampler(new TraceIdRatioBasedSampler(sampleRatio));
                }

                if (!string.IsNullOrWhiteSpace(options.OtlpEndpoint))
                {
                    tracing.AddOtlpExporter(exporter => exporter.Endpoint = new Uri(options.OtlpEndpoint.Trim()));
                }
            });
    }
#endif

    private static void ValidateConsoleDefaults(IConfiguration configuration, IHostEnvironment environment)
    {
        if (environment.IsDevelopment())
        {
            return;
        }

        var user = configuration["Means:Console:AdminUser"] ?? ConsoleOptions.DefaultAdminUser;
        var password = configuration["Means:Console:AdminPassword"] ?? ConsoleOptions.DefaultAdminPassword;
        if (user == ConsoleOptions.DefaultAdminUser || password == ConsoleOptions.DefaultAdminPassword)
        {
            throw new InvalidOperationException("Means:Console admin credentials must be changed outside Development.");
        }

        if (password.Length < ConsoleOptions.MinimumAdminPasswordLength)
        {
            throw new InvalidOperationException(
                $"Means:Console:AdminPassword must be at least {ConsoleOptions.MinimumAdminPasswordLength} characters outside Development.");
        }

        if (string.Equals(user, password, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Means:Console admin password must not equal the admin user name.");
        }
    }

    private static string ResolveStoragePath(string path)
    {
        return Path.IsPathRooted(path)
            ? path
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));
    }
}
