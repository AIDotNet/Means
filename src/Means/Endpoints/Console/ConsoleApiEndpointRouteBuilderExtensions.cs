using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Means.Configuration;
using Means.Core;
using Means.Endpoints.Iam;
using Means.Infrastructure.XlFs;
using Means.Protocol.S3;
using Means.Security;
using Means.Serialization;
using Means.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;

namespace Means.Endpoints.Console;

/// <summary>
/// JSON management API consumed by the built-in React console.
/// The console API is deliberately cookie-authenticated so browser code never handles S3 secrets.
/// </summary>
public static class ConsoleApiEndpointRouteBuilderExtensions
{
    public static IEndpointRouteBuilder MapConsoleApi(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/console");
        api.MapPost("/auth/login", LoginAsync).AllowAnonymous();

        var authenticated = api.MapGroup("").RequireAuthorization();
        authenticated.MapPost("/auth/logout", LogoutAsync);
        authenticated.MapGet("/auth/session", Session);
        // Read-only routes: Admin, Operator, Auditor, ReadOnly
        var readOnly = api.MapGroup("").RequireAuthorization(ConsolePolicyNames.ReadOnly);
        readOnly.MapGet("/overview", OverviewAsync);
        readOnly.MapGet("/dashboard-stats", DashboardStatsAsync);
        readOnly.MapGet("/cluster", ClusterAsync);
        readOnly.MapGet("/cluster/pools/{poolId}/drain-status", GetPoolDrainStatusAsync);
        readOnly.MapGet("/diagnostics", DiagnosticsAsync);
        readOnly.MapGet("/background-tasks", BackgroundTasksAsync);
        readOnly.MapGet("/ec-profiles", ListErasureCodingProfilesAsync);
        readOnly.MapGet("/storage-classes", ListStorageClasses);
        readOnly.MapGet("/buckets", BucketsAsync);
        readOnly.MapGet("/buckets/{bucketName}/summary", BucketSummaryAsync);
        readOnly.MapGet("/buckets/{bucketName}/settings", BucketSettingsAsync);
        readOnly.MapGet("/buckets/{bucketName}/versioning", GetBucketVersioningAsync);
        readOnly.MapGet("/buckets/{bucketName}/lifecycle", GetBucketLifecycleAsync);
        readOnly.MapGet("/buckets/{bucketName}/encryption", GetBucketEncryptionAsync);
        readOnly.MapGet("/buckets/{bucketName}/quota", GetBucketQuotaAsync);
        readOnly.MapGet("/tenants/{tenantId}/quota", GetTenantQuotaAsync);
        readOnly.MapGet("/buckets/{bucketName}/replication", GetBucketReplicationAsync);
        readOnly.MapGet("/replication/tasks", GetReplicationTasksAsync);
        readOnly.MapGet("/buckets/{bucketName}/policy", GetPolicyAsync);
        readOnly.MapGet("/buckets/{bucketName}/objects", ListObjectsAsync);
        readOnly.MapGet("/buckets/{bucketName}/objects/versions", ListObjectVersionsAsync);
        readOnly.MapGet("/buckets/{bucketName}/objects/detail", HeadObjectAsync);

        // Operator routes: Admin, Operator
        var operatorGroup = api.MapGroup("").RequireAuthorization(ConsolePolicyNames.Operator);
        operatorGroup.MapPost("/background-tasks/{taskId}/run", RunBackgroundTaskAsync);
        operatorGroup.MapPost("/cluster/pools/{poolId}/drain", DrainPoolAsync);
        operatorGroup.MapPost("/cluster/pools/{poolId}/resume", ResumePoolAsync);
        operatorGroup.MapPost("/cluster/rebalance", RebalancePoolsAsync);
        operatorGroup.MapPost("/buckets", CreateBucketAsync);
        operatorGroup.MapDelete("/buckets/{bucketName}", DeleteBucketAsync);
        operatorGroup.MapPut("/buckets/{bucketName}/settings", UpdateBucketSettingsAsync);
        operatorGroup.MapPut("/buckets/{bucketName}/versioning", PutBucketVersioningAsync);
        operatorGroup.MapPut("/buckets/{bucketName}/lifecycle", PutBucketLifecycleAsync);
        operatorGroup.MapDelete("/buckets/{bucketName}/lifecycle", DeleteBucketLifecycleAsync);
        operatorGroup.MapPut("/buckets/{bucketName}/encryption", PutBucketEncryptionAsync);
        operatorGroup.MapDelete("/buckets/{bucketName}/encryption", DeleteBucketEncryptionAsync);
        operatorGroup.MapPut("/buckets/{bucketName}/quota", PutBucketQuotaAsync);
        operatorGroup.MapDelete("/buckets/{bucketName}/quota", DeleteBucketQuotaAsync);
        operatorGroup.MapPut("/buckets/{bucketName}/replication", PutBucketReplicationAsync);
        operatorGroup.MapDelete("/buckets/{bucketName}/replication", DeleteBucketReplicationAsync);
        operatorGroup.MapPost("/replication/tasks/{taskId}/retry", RetryReplicationTaskAsync);
        operatorGroup.MapPut("/buckets/{bucketName}/policy", PutPolicyAsync);
        operatorGroup.MapDelete("/buckets/{bucketName}/policy", DeletePolicyAsync);
        operatorGroup.MapDelete("/buckets/{bucketName}/objects", DeleteObjectAsync);
        operatorGroup.MapPost("/buckets/{bucketName}/objects/batch-delete", BatchDeleteObjectsAsync);
        operatorGroup.MapPost("/buckets/{bucketName}/objects/copy", CopyObjectAsync);
        operatorGroup.MapPost("/buckets/{bucketName}/objects/presign-upload", PresignUpload);
        operatorGroup.MapPost("/buckets/{bucketName}/objects/presign-download", PresignDownload);
        operatorGroup.MapPost("/buckets/{bucketName}/objects/multipart/initiate", InitiateMultipartUploadAsync);
        operatorGroup.MapPost("/buckets/{bucketName}/objects/multipart/presign-part", PresignMultipartPart);
        operatorGroup.MapPost("/buckets/{bucketName}/objects/multipart/complete", CompleteMultipartUploadAsync);
        operatorGroup.MapPost("/buckets/{bucketName}/objects/multipart/abort", AbortMultipartUploadAsync);

        // Auditor routes: Admin, Auditor
        var auditorGroup = api.MapGroup("").RequireAuthorization(ConsolePolicyNames.Auditor);
        auditorGroup.MapGet("/audit", AuditAsync);
        auditorGroup.MapGet("/audit/verify", VerifyAuditChainAsync);

        // Admin routes: Admin only
        var adminGroup = api.MapGroup("").RequireAuthorization(ConsolePolicyNames.Admin);
        adminGroup.MapPut("/ec-profiles/{profileId}", SaveErasureCodingProfileAsync);
        adminGroup.MapDelete("/ec-profiles/{profileId}", DeleteErasureCodingProfileAsync);
        adminGroup.MapPut("/tenants/{tenantId}/quota", PutTenantQuotaAsync);
        adminGroup.MapDelete("/tenants/{tenantId}/quota", DeleteTenantQuotaAsync);
        adminGroup.MapGet("/access-keys", AccessKeysAsync);
        adminGroup.MapPost("/access-keys", CreateAccessKeyAsync);
        adminGroup.MapDelete("/access-keys/{accessKey}", DeleteAccessKeyAsync);
        adminGroup.MapPut("/access-keys/{accessKey}/status", SetAccessKeyStatusAsync);
        adminGroup.MapGet("/access-keys/{accessKey}/policy", GetAccessKeyPolicyAsync);
        adminGroup.MapPut("/access-keys/{accessKey}/policy", PutAccessKeyPolicyAsync);
        adminGroup.MapDelete("/access-keys/{accessKey}/policy", DeleteAccessKeyPolicyAsync);
        adminGroup.MapPost("/access-keys/{accessKey}/rotate", RotateAccessKeyAsync);
        adminGroup.MapGet("/settings", SettingsAsync);
        adminGroup.MapPut("/settings", UpdateSettingsAsync);

        // Console IAM management routes: Admin only
        var iamGroup = adminGroup.MapGroup("/iam");
        iamGroup.MapGet("/users", ListIamUsersAsync);
        iamGroup.MapPost("/users", CreateIamUserAsync);
        iamGroup.MapGet("/users/{userName}", GetIamUserAsync);
        iamGroup.MapDelete("/users/{userName}", DeleteIamUserAsync);
        iamGroup.MapPost("/users/{userName}/access-keys", CreateIamUserAccessKeyAsync);
        iamGroup.MapGet("/roles", ListIamRolesAsync);
        iamGroup.MapPost("/roles", CreateIamRoleAsync);
        iamGroup.MapGet("/roles/{roleName}", GetIamRoleAsync);
        iamGroup.MapDelete("/roles/{roleName}", DeleteIamRoleAsync);
        iamGroup.MapGet("/policies", ListIamPoliciesAsync);
        iamGroup.MapGet("/policies/{policyName}", GetIamPolicyAsync);
        iamGroup.MapPut("/policies/{policyName}", PutIamPolicyAsync);
        iamGroup.MapDelete("/policies/{policyName}", DeleteIamPolicyAsync);
        iamGroup.MapGet("/tenants", ListIamTenantsAsync);
        iamGroup.MapPost("/tenants", CreateIamTenantAsync);
        iamGroup.MapDelete("/tenants/{tenantId}", DeleteIamTenantAsync);
        return endpoints;
    }

    private static async Task<IResult> LoginAsync(
        HttpContext context,
        LoginRequest? request,
        IConsoleStore consoleStore,
        IIamStore iamStore,
        IOptions<ConsoleOptions> options,
        LoginAttemptTracker attempts,
        CancellationToken cancellationToken)
    {
        var configured = options.Value;
        var userName = request?.UserName ?? string.Empty;
        var password = request?.Password ?? string.Empty;
        var clientIp = ClientIpResolver.Resolve(context);
        var now = DateTimeOffset.UtcNow;

        // Reject locked-out sources before doing any credential work so brute-force attempts cannot
        // use response timing to learn whether a user name exists.
        if (attempts.Check(clientIp, userName, now, configured) is LoginAttemptLockedOut lockedOut)
        {
            return TooManyAttempts(context, lockedOut.RetryAfter);
        }

        AuthenticatedConsoleUser? authenticated = ConsoleCredentials.Authenticate(configured, userName, password) switch
        {
            AuthenticatedConsoleUser matchedUser => matchedUser,
            InvalidConsoleCredentials => null
        };

        if (authenticated is null)
        {
            var iamUser = await iamStore.AuthenticateConsoleUserAsync(userName, password, cancellationToken);
            if (iamUser is { ConsoleRole: not null } && !string.IsNullOrWhiteSpace(iamUser.ConsolePasswordHash))
            {
                authenticated = new AuthenticatedConsoleUser(
                    iamUser.UserName,
                    iamUser.ConsoleRole.Value,
                    ConsoleCredentials.ComputeUserSecurityStamp(iamUser.UserName, iamUser.ConsolePasswordHash, iamUser.ConsoleRole.Value),
                    ConsoleCredentials.IamAuthSource,
                    iamUser.TenantId);
            }
        }

        if (authenticated is null)
        {
            var failureStatus = attempts.RecordFailure(clientIp, userName, now, configured);
            await AppendAuditAsync(
                consoleStore,
                ConsoleCredentials.NormalizeActor(userName),
                "auth.login",
                "console",
                "denied",
                "Invalid credentials.",
                cancellationToken);
            await ApplyFailedLoginDelayAsync(configured, cancellationToken);

            return failureStatus switch
            {
                LoginAttemptAllowed => Results.Unauthorized(),
                LoginAttemptLockedOut failedLockout => TooManyAttempts(context, failedLockout.RetryAfter)
            };
        }

        attempts.RecordSuccess(clientIp, userName);

        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, authenticated.UserName),
            new(ClaimTypes.Role, authenticated.Role.ToString()),
            new(ConsoleCredentials.SecurityStampClaim, authenticated.SecurityStamp),
            new(ConsoleCredentials.AuthSourceClaim, authenticated.AuthSource)
        };
        if (!string.IsNullOrWhiteSpace(authenticated.TenantId))
        {
            claims.Add(new Claim(ConsoleCredentials.TenantClaim, authenticated.TenantId));
        }

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        await context.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity),
            new AuthenticationProperties
            {
                IsPersistent = true,
                ExpiresUtc = DateTimeOffset.UtcNow.AddHours(Math.Clamp(configured.SessionHours, 1, 24))
            });

        await AppendAuditAsync(consoleStore, authenticated.UserName, "auth.login", "console", "success", $"Role={authenticated.Role}.", cancellationToken);
        return Results.Ok(new SessionResponse(true, authenticated.UserName, authenticated.Role.ToString()));
    }

    private static async Task<IResult> LogoutAsync(HttpContext context, IConsoleStore consoleStore, CancellationToken cancellationToken)
    {
        var actor = Actor(context);
        await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        await AppendAuditAsync(consoleStore, actor, "auth.logout", "console", "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static IResult Session(HttpContext context)
    {
        var role = context.User.FindFirst(ClaimTypes.Role)?.Value ?? nameof(ConsoleUserRole.Admin);
        return Results.Ok(new SessionResponse(true, Actor(context), role));
    }

    private static async Task<IResult> OverviewAsync(
        HttpContext context,
        IConsoleStore consoleStore,
        ClusterPeerStateRegistry peerStates,
        IOptions<XlFsOptions> storageOptions,
        IOptions<S3AddressingOptions> addressingOptions,
        IOptions<ClusterOptions> clusterOptions,
        CancellationToken cancellationToken)
    {
        var metrics = await consoleStore.GetStorageMetricsAsync(cancellationToken);
        var localBuckets = await consoleStore.ListBucketUsageAsync(cancellationToken);
        var buckets = AggregateClusterBucketUsage(localBuckets, peerStates, clusterOptions.Value);
        var totalObjects = clusterOptions.Value.IsMultiPoolEnabled
            ? buckets.Sum(bucket => bucket.ObjectCount)
            : metrics.ObjectCount;
        var totalBytes = clusterOptions.Value.IsMultiPoolEnabled
            ? buckets.Sum(bucket => bucket.TotalBytes)
            : metrics.TotalBytes;
        var storage = storageOptions.Value;
        var addressing = addressingOptions.Value;
        var version = MeansVersion.Current;
        await AppendAuditAsync(consoleStore, Actor(context), "overview.read", "console", "success", null, cancellationToken);
        return Results.Ok(new OverviewResponse(
            metrics.BucketCount,
            totalObjects,
            totalBytes,
            ResolveMetadataPath(storage),
            ResolvePath(storage.ObjectsPath),
            addressing.ServiceHost,
            addressing.DomainSuffix,
            addressing.AliasPrefix,
            version,
            buckets.Take(5).ToArray()));
    }

    private static async Task<IResult> DashboardStatsAsync(
        int? hours,
        IConsoleStore consoleStore,
        IClusterStore clusterStore,
        ClusterPeerStateRegistry peerStates,
        IOptions<XlFsOptions> storageOptions,
        IOptions<S3AddressingOptions> addressingOptions,
        IOptions<ClusterOptions> clusterOptions,
        CancellationToken cancellationToken)
    {
        var requestedHours = Math.Clamp(hours ?? 24, 1, 168);
        var endUtc = TruncateToHour(DateTimeOffset.UtcNow).AddHours(1);
        var startUtc = endUtc.AddHours(-requestedHours);

        var metrics = await consoleStore.GetStorageMetricsAsync(cancellationToken);
        var localBucketUsage = await consoleStore.ListBucketUsageAsync(cancellationToken);
        var bucketUsage = AggregateClusterBucketUsage(localBucketUsage, peerStates, clusterOptions.Value);
        var aggregatedObjects = clusterOptions.Value.IsMultiPoolEnabled
            ? bucketUsage.Sum(bucket => bucket.ObjectCount)
            : metrics.ObjectCount;
        var aggregatedBytes = clusterOptions.Value.IsMultiPoolEnabled
            ? bucketUsage.Sum(bucket => bucket.TotalBytes)
            : metrics.TotalBytes;
        var hourlyMetrics = await consoleStore.ListHourlyMetricsAsync(startUtc, endUtc, cancellationToken);
        var bucketActivity = await consoleStore.ListBucketActivityAsync(startUtc, endUtc, 5, cancellationToken);

        var storage = storageOptions.Value;
        var addressing = addressingOptions.Value;
        var metadataPath = ResolveMetadataPath(storage);
        var objectsPath = ResolvePath(storage.ObjectsPath);
        var capacity = GetCapacity(objectsPath, aggregatedBytes);
        var pathStatuses = new[]
        {
            GetPathStatus("LogDb Metadata", metadataPath, isFilePath: false),
            GetPathStatus("Object Blobs", objectsPath, isFilePath: false)
        };
        var onlineDrives = pathStatuses.Count(path => path.Online);
        var topology = await clusterStore.GetClusterTopologyAsync(ClusterOfflineBefore(clusterOptions.Value), cancellationToken);
        var onlineNodes = topology.Nodes.Count(node => node.Status == ClusterNodeStatuses.Online);
        var offlineNodes = topology.Nodes.Count - onlineNodes;
        var clusterDisks = topology.Nodes.SelectMany(node => node.Disks).ToArray();
        var clusterOnlineDrives = clusterDisks.Count(disk => disk.Status == StorageDiskStatuses.Online);
        var clusterOfflineDrives = clusterDisks.Length - clusterOnlineDrives;
        var poolResponses = BuildDashboardPools(topology, capacity, aggregatedBytes, pathStatuses.Length, onlineDrives);
        var paddedHourly = PadHourlyMetrics(startUtc, requestedHours, hourlyMetrics);
        var usageByBucket = bucketUsage.ToDictionary(bucket => bucket.BucketName, StringComparer.Ordinal);
        var recentBuckets = BuildRecentBuckets(bucketActivity, bucketUsage, usageByBucket);
        var version = MeansVersion.Current;

        return Results.Ok(new DashboardStatsResponse(
            new DashboardRangeResponse(requestedHours, startUtc, endUtc),
            capacity,
            new DashboardSummaryResponse(
                metrics.BucketCount,
                aggregatedObjects,
                aggregatedBytes,
                paddedHourly.Sum(point => point.RequestCount),
                paddedHourly.Sum(point => point.ErrorCount),
                version),
            new DashboardNodesResponse(
                ServersOnline: topology.Nodes.Count > 0 ? onlineNodes : 1,
                ServersOffline: topology.Nodes.Count > 0 ? offlineNodes : 0,
                DrivesOnline: clusterDisks.Length > 0 ? clusterOnlineDrives : onlineDrives,
                DrivesOffline: clusterDisks.Length > 0 ? clusterOfflineDrives : pathStatuses.Length - onlineDrives,
                MetadataPath: metadataPath,
                ObjectsPath: objectsPath,
                ServiceHost: addressing.ServiceHost,
                DomainSuffix: addressing.DomainSuffix,
                AliasPrefix: addressing.AliasPrefix,
                Paths: pathStatuses),
            paddedHourly,
            recentBuckets,
            poolResponses));
    }

    private static async Task<IResult> ClusterAsync(
        HttpContext context,
        IClusterStore clusterStore,
        IConsoleStore consoleStore,
        IOptions<ClusterOptions> clusterOptions,
        CancellationToken cancellationToken)
    {
        var topology = await clusterStore.GetClusterTopologyAsync(ClusterOfflineBefore(clusterOptions.Value), cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "cluster.read", topology.Cluster.ClusterId, "success", null, cancellationToken);
        return Results.Ok(topology);
    }

    private static async Task<IResult> GetPoolDrainStatusAsync(
        string poolId,
        PoolDrainMigrationService drainService,
        CancellationToken cancellationToken)
    {
        var status = await drainService.GetDrainStatusAsync(poolId, cancellationToken);
        return Results.Ok(status);
    }

    private static async Task<IResult> DrainPoolAsync(
        HttpContext context,
        string poolId,
        PoolDrainMigrationService drainService,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var status = await drainService.StartDrainPoolAsync(poolId, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "cluster.pool.drain", poolId, "success", null, cancellationToken);
        return Results.Ok(status);
    }

    private static async Task<IResult> ResumePoolAsync(
        HttpContext context,
        string poolId,
        PoolDrainMigrationService drainService,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var status = await drainService.ResumePoolAsync(poolId, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "cluster.pool.resume", poolId, "success", null, cancellationToken);
        return Results.Ok(status);
    }

    private static async Task<IResult> RebalancePoolsAsync(
        HttpContext context,
        PoolDrainMigrationService drainService,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var summary = await drainService.RebalanceAcrossPoolsAsync(maxObjects: 100, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "cluster.rebalance", summary, "success", null, cancellationToken);
        return Results.Ok(new PoolDrainStatusResponse("cluster", summary, null));
    }

    private static async Task<IResult> DiagnosticsAsync(
        HttpContext context,
        IConsoleStore consoleStore,
        IBackgroundTaskManager backgroundTasks,
        IOptions<ClusterOptions> clusterOptions,
        CancellationToken cancellationToken)
    {
        var configuredCluster = clusterOptions.Value;
        var diagnostics = await consoleStore.GetClusterDiagnosticsAsync(ClusterOfflineBefore(configuredCluster), cancellationToken);
        diagnostics = diagnostics with
        {
            InternalTransport = new ClusterInternalTransportDiagnostics(
                !string.IsNullOrWhiteSpace(configuredCluster.InternalAuthToken),
                Math.Max(0, configuredCluster.MaxShardTransferBytes),
                Math.Clamp(configuredCluster.ShardRpcMaxConnectionsPerNode, 1, 1024),
                Math.Clamp(configuredCluster.ShardRpcRequestTimeoutSeconds, 5, 86_400),
                Math.Clamp(configuredCluster.ShardRpcPooledConnectionLifetimeSeconds, 30, 86_400)),
            BackgroundTasks = backgroundTasks.ListTasks()
        };
        await AppendAuditAsync(
            consoleStore,
            Actor(context),
            "diagnostics.read",
            diagnostics.Topology.Cluster.ClusterId,
            "success",
            null,
            cancellationToken);
        return Results.Ok(diagnostics);
    }

    private static async Task<IResult> BackgroundTasksAsync(
        HttpContext context,
        IBackgroundTaskManager backgroundTasks,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var response = new BackgroundTaskManagementResponse(
            backgroundTasks.ListGroups(),
            backgroundTasks.ListTasks(),
            backgroundTasks.ListHistory(taskId: null, limit: 50));
        await AppendAuditAsync(consoleStore, Actor(context), "background-task.read", "background-tasks", "success", null, cancellationToken);
        return Results.Ok(response);
    }

    private static async Task<IResult> RunBackgroundTaskAsync(
        HttpContext context,
        string taskId,
        IBackgroundTaskManager backgroundTasks,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await backgroundTasks.RunTaskAsync(taskId, cancellationToken);
            await AppendAuditAsync(
                consoleStore,
                Actor(context),
                "background-task.run",
                snapshot.TaskId,
                snapshot.Status == BackgroundTaskStatuses.Succeeded ? "success" : snapshot.Status.ToLowerInvariant(),
                snapshot.LastResult ?? snapshot.LastError,
                cancellationToken);
            return Results.Ok(snapshot);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await AppendAuditAsync(consoleStore, Actor(context), "background-task.run", taskId, "failed", ex.Message, cancellationToken);
            throw;
        }
    }

    private static async Task<IResult> ListErasureCodingProfilesAsync(
        IErasureCodingProfileStore profiles,
        CancellationToken cancellationToken)
    {
        return Results.Ok(await profiles.ListErasureCodingProfilesAsync(cancellationToken));
    }

    private static async Task<IResult> SaveErasureCodingProfileAsync(
        HttpContext context,
        string profileId,
        SaveErasureCodingProfileRequest request,
        IErasureCodingProfileStore profiles,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var saved = await profiles.SaveErasureCodingProfileAsync(
            new ErasureCodingProfile(
                profileId,
                request.DataShards,
                request.ParityShards,
                request.CellSizeBytes,
                request.Enabled,
                DateTimeOffset.MinValue,
                DateTimeOffset.MinValue),
            cancellationToken);
        await AppendAuditAsync(
            consoleStore,
            Actor(context),
            "ec-profile.save",
            saved.ProfileId,
            "success",
            $"Data={saved.DataShards}; Parity={saved.ParityShards}; Cell={saved.CellSizeBytes}; Enabled={saved.Enabled}.",
            cancellationToken);
        return Results.Ok(saved);
    }

    private static async Task<IResult> DeleteErasureCodingProfileAsync(
        HttpContext context,
        string profileId,
        IErasureCodingProfileStore profiles,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        await profiles.DeleteErasureCodingProfileAsync(profileId, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "ec-profile.delete", profileId, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> BucketsAsync(
        IConsoleStore consoleStore,
        ClusterPeerStateRegistry peerStates,
        IOptions<ClusterOptions> clusterOptions,
        CancellationToken cancellationToken)
    {
        var local = await consoleStore.ListBucketUsageAsync(cancellationToken);
        return Results.Ok(AggregateClusterBucketUsage(local, peerStates, clusterOptions.Value));
    }

    private static IReadOnlyList<BucketUsageInfo> AggregateClusterBucketUsage(
        IReadOnlyList<BucketUsageInfo> localBuckets,
        ClusterPeerStateRegistry peerStates,
        ClusterOptions clusterOptions)
    {
        if (!clusterOptions.IsMultiPoolEnabled)
        {
            return localBuckets;
        }

        var selfNodeId = clusterOptions.ResolveSelfNodeId();
        var offlineBefore = ClusterOfflineBefore(clusterOptions);
        var merged = localBuckets.ToDictionary(
            bucket => bucket.BucketName,
            bucket => bucket,
            StringComparer.Ordinal);
        foreach (var peer in peerStates.GetAll())
        {
            if (string.Equals(peer.NodeId, selfNodeId, StringComparison.Ordinal)
                || peer.UpdatedAtUtc < offlineBefore)
            {
                continue;
            }

            foreach (var remoteBucket in peer.BucketUsages)
            {
                if (merged.TryGetValue(remoteBucket.BucketName, out var existing))
                {
                    merged[remoteBucket.BucketName] = existing with
                    {
                        ObjectCount = existing.ObjectCount + remoteBucket.ObjectCount,
                        TotalBytes = existing.TotalBytes + remoteBucket.TotalBytes
                    };
                }
                else
                {
                    merged[remoteBucket.BucketName] = remoteBucket;
                }
            }
        }

        return merged.Values.OrderBy(bucket => bucket.BucketName, StringComparer.Ordinal).ToArray();
    }

    private static async Task<IResult> CreateBucketAsync(
        HttpContext context,
        CreateBucketRequest request,
        IObjectStore store,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(request.BucketName);
        var bucket = await store.CreateBucketAsync(request.BucketName, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "bucket.create", request.BucketName, "success", null, cancellationToken);
        return Results.Created(
            $"/api/console/buckets/{request.BucketName}",
            new BucketUsageInfo(bucket.Name, bucket.CreatedAt, ObjectCount: 0, TotalBytes: 0));
    }

    private static async Task<IResult> DeleteBucketAsync(
        HttpContext context,
        string bucketName,
        IObjectStore store,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        await store.DeleteBucketAsync(bucketName, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "bucket.delete", bucketName, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> BucketSummaryAsync(
        string bucketName,
        int? hours,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var requestedHours = Math.Clamp(hours ?? 24, 1, 168);
        var endUtc = TruncateToHour(DateTimeOffset.UtcNow).AddHours(1);
        var startUtc = endUtc.AddHours(-requestedHours);
        var summary = await consoleStore.GetBucketSummaryAsync(bucketName, startUtc, endUtc, cancellationToken);
        return Results.Ok(new BucketSummaryResponse(requestedHours, startUtc, endUtc, summary));
    }

    private static async Task<IResult> BucketSettingsAsync(
        string bucketName,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        return Results.Ok(await consoleStore.GetBucketSettingsAsync(bucketName, cancellationToken));
    }

    private static async Task<IResult> UpdateBucketSettingsAsync(
        HttpContext context,
        string bucketName,
        UpdateBucketSettingsRequest request,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var settings = NormalizeBucketSettings(bucketName, request);
        await consoleStore.SaveBucketSettingsAsync(settings, cancellationToken);
        await AppendAuditAsync(
            consoleStore,
            Actor(context),
            "bucket.settings.update",
            bucketName,
            "success",
            $"Default response headers: {settings.DefaultResponseHeaders.Count}; default metadata: {settings.DefaultMetadata.Count}.",
            cancellationToken);
        return Results.Ok(settings);
    }

    private static async Task<IResult> GetBucketVersioningAsync(
        string bucketName,
        IObjectStore store,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        return Results.Ok(await store.GetBucketVersioningAsync(bucketName, cancellationToken));
    }

    private static async Task<IResult> PutBucketVersioningAsync(
        HttpContext context,
        string bucketName,
        BucketVersioningConsoleRequest request,
        IObjectStore store,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        var result = await store.PutBucketVersioningAsync(bucketName, request.Status, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "bucket.versioning.put", bucketName, "success", result.Status, cancellationToken);
        return Results.Ok(result);
    }

    private static async Task<IResult> GetBucketLifecycleAsync(
        string bucketName,
        IObjectStore store,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        var lifecycle = await store.GetBucketLifecycleAsync(bucketName, cancellationToken)
            ?? new BucketLifecycleConfiguration([]);
        return Results.Ok(lifecycle);
    }

    private static async Task<IResult> PutBucketLifecycleAsync(
        HttpContext context,
        string bucketName,
        BucketLifecycleConsoleRequest request,
        IObjectStore store,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        if (request.Rules is null)
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "Lifecycle rules are required.", 400);
        }

        var configuration = new BucketLifecycleConfiguration(
            request.Rules.Select(rule => new LifecycleRule(
                rule.Id,
                rule.Status,
                rule.Prefix ?? "",
                rule.ExpirationDays,
                rule.NoncurrentVersionExpirationDays,
                rule.AbortIncompleteMultipartUploadDays)).ToArray());
        await store.PutBucketLifecycleAsync(bucketName, configuration, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "bucket.lifecycle.put", bucketName, "success", $"{configuration.Rules.Count} rule(s).", cancellationToken);
        return Results.Ok(configuration);
    }

    private static async Task<IResult> DeleteBucketLifecycleAsync(
        HttpContext context,
        string bucketName,
        IObjectStore store,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        await store.DeleteBucketLifecycleAsync(bucketName, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "bucket.lifecycle.delete", bucketName, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> GetBucketEncryptionAsync(
        string bucketName,
        IBucketEncryptionStore encryptionStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        var configuration = await encryptionStore.GetBucketEncryptionAsync(bucketName, cancellationToken);
        return Results.Ok(new BucketEncryptionConsoleResponse(
            configuration is not null,
            configuration?.SseAlgorithm,
            configuration?.KmsMasterKeyId,
            configuration?.BucketKeyEnabled ?? false));
    }

    private static async Task<IResult> PutBucketEncryptionAsync(
        HttpContext context,
        string bucketName,
        BucketEncryptionConsoleRequest request,
        IBucketEncryptionStore encryptionStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        if (string.IsNullOrWhiteSpace(request.SseAlgorithm))
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "SseAlgorithm is required.", 400);
        }

        var spec = IServerSideEncryptionProvider.ParseSpec(request.SseAlgorithm, request.KmsMasterKeyId);

        var configuration = new BucketEncryptionConfiguration(spec.Algorithm, spec.KmsKeyId, request.BucketKeyEnabled);
        await encryptionStore.PutBucketEncryptionAsync(bucketName, configuration, cancellationToken);
        await AppendAuditAsync(
            consoleStore,
            Actor(context),
            "bucket.encryption.put",
            bucketName,
            "success",
            spec.KmsKeyId is null ? spec.Algorithm : $"{spec.Algorithm} ({spec.KmsKeyId})",
            cancellationToken);
        return Results.Ok(new BucketEncryptionConsoleResponse(
            true,
            configuration.SseAlgorithm,
            configuration.KmsMasterKeyId,
            configuration.BucketKeyEnabled));
    }

    private static async Task<IResult> DeleteBucketEncryptionAsync(
        HttpContext context,
        string bucketName,
        IBucketEncryptionStore encryptionStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        await encryptionStore.DeleteBucketEncryptionAsync(bucketName, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "bucket.encryption.delete", bucketName, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> GetBucketQuotaAsync(
        string bucketName,
        IQuotaStore quotaStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        var quota = await quotaStore.GetBucketQuotaAsync(bucketName, cancellationToken);
        var usage = await quotaStore.GetBucketUsageAsync(bucketName, cancellationToken);
        return Results.Ok(new BucketQuotaConsoleResponse(bucketName, quota, usage));
    }

    private static async Task<IResult> PutBucketQuotaAsync(
        HttpContext context,
        string bucketName,
        BucketQuotaConsoleRequest request,
        IQuotaStore quotaStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        var quota = new BucketQuota(request.MaxBytes, request.MaxObjects, request.Mode ?? QuotaModes.Hard);
        await quotaStore.PutBucketQuotaAsync(bucketName, quota, cancellationToken);
        var saved = await quotaStore.GetBucketQuotaAsync(bucketName, cancellationToken);
        var usage = await quotaStore.GetBucketUsageAsync(bucketName, cancellationToken);
        await AppendAuditAsync(
            consoleStore,
            Actor(context),
            "bucket.quota.put",
            bucketName,
            "success",
            $"Mode={saved?.Mode}; MaxBytes={saved?.MaxBytes}; MaxObjects={saved?.MaxObjects}.",
            cancellationToken);
        return Results.Ok(new BucketQuotaConsoleResponse(bucketName, saved, usage));
    }

    private static async Task<IResult> DeleteBucketQuotaAsync(
        HttpContext context,
        string bucketName,
        IQuotaStore quotaStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        await quotaStore.DeleteBucketQuotaAsync(bucketName, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "bucket.quota.delete", bucketName, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> GetTenantQuotaAsync(
        string tenantId,
        IQuotaStore quotaStore,
        CancellationToken cancellationToken)
    {
        var quota = await quotaStore.GetTenantQuotaAsync(tenantId, cancellationToken);
        var usage = await quotaStore.GetTenantUsageAsync(tenantId, cancellationToken);
        return Results.Ok(new TenantQuotaConsoleResponse(tenantId.Trim(), quota, usage));
    }

    private static async Task<IResult> PutTenantQuotaAsync(
        HttpContext context,
        string tenantId,
        TenantQuotaConsoleRequest request,
        IQuotaStore quotaStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var quota = new TenantQuota(tenantId, request.MaxBytes, request.MaxObjects, request.Mode ?? QuotaModes.Hard);
        await quotaStore.PutTenantQuotaAsync(tenantId, quota, cancellationToken);
        var saved = await quotaStore.GetTenantQuotaAsync(tenantId, cancellationToken);
        var usage = await quotaStore.GetTenantUsageAsync(tenantId, cancellationToken);
        await AppendAuditAsync(
            consoleStore,
            Actor(context),
            "tenant.quota.put",
            tenantId.Trim(),
            "success",
            $"Mode={saved?.Mode}; MaxBytes={saved?.MaxBytes}; MaxObjects={saved?.MaxObjects}.",
            cancellationToken);
        return Results.Ok(new TenantQuotaConsoleResponse(tenantId.Trim(), saved, usage));
    }

    private static async Task<IResult> DeleteTenantQuotaAsync(
        HttpContext context,
        string tenantId,
        IQuotaStore quotaStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        await quotaStore.DeleteTenantQuotaAsync(tenantId, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "tenant.quota.delete", tenantId.Trim(), "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static IResult ListStorageClasses(IStorageClassPolicy storageClassPolicy)
    {
        return Results.Ok(storageClassPolicy.ListProfiles());
    }

    private static async Task<IResult> GetBucketReplicationAsync(
        string bucketName,
        IReplicationStore replicationStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        var replication = await replicationStore.GetBucketReplicationAsync(bucketName, cancellationToken)
            ?? new BucketReplicationConfiguration(string.Empty, []);
        return Results.Ok(replication);
    }

    private static async Task<IResult> PutBucketReplicationAsync(
        HttpContext context,
        string bucketName,
        BucketReplicationConsoleRequest request,
        IReplicationStore replicationStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        if (request.Rules is null)
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "Replication rules are required.", 400);
        }

        var configuration = new BucketReplicationConfiguration(
            request.Role ?? string.Empty,
            request.Rules.Select(rule => new BucketReplicationRule(
                rule.Id ?? string.Empty,
                rule.Priority ?? 1,
                rule.Status ?? ReplicationRuleStatuses.Enabled,
                rule.Prefix ?? string.Empty,
                rule.Tags,
                rule.DeleteMarkerReplicationStatus ?? ReplicationRuleStatuses.Disabled,
                new ReplicationDestination(
                    rule.Destination?.Bucket ?? string.Empty,
                    rule.Destination?.StorageClass,
                    rule.Destination?.Endpoint,
                    rule.Destination?.Region,
                    rule.Destination?.AccessKey,
                    rule.Destination?.SecretKey))).ToArray());
        await replicationStore.PutBucketReplicationAsync(bucketName, configuration, cancellationToken);
        var saved = await replicationStore.GetBucketReplicationAsync(bucketName, cancellationToken) ?? configuration;
        await AppendAuditAsync(
            consoleStore,
            Actor(context),
            "bucket.replication.put",
            bucketName,
            "success",
            $"{saved.Rules.Count} rule(s).",
            cancellationToken);
        return Results.Ok(saved);
    }

    private static async Task<IResult> DeleteBucketReplicationAsync(
        HttpContext context,
        string bucketName,
        IReplicationStore replicationStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        await replicationStore.DeleteBucketReplicationAsync(bucketName, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "bucket.replication.delete", bucketName, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> GetReplicationTasksAsync(
        string? status,
        int? limit,
        IReplicationStore replicationStore,
        CancellationToken cancellationToken)
    {
        var summary = await replicationStore.GetReplicationSummaryAsync(
            status,
            Math.Clamp(limit ?? 1000, 1, 10_000),
            cancellationToken);
        return Results.Ok(summary);
    }

    private static async Task<IResult> RetryReplicationTaskAsync(
        HttpContext context,
        string taskId,
        IReplicationStore replicationStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var retried = await replicationStore.RetryReplicationTaskAsync(taskId, cancellationToken);
        await AppendAuditAsync(
            consoleStore,
            Actor(context),
            "replication.task.retry",
            retried.TaskId,
            "success",
            $"{retried.SourceBucket}/{retried.Key} -> {retried.DestinationBucket}",
            cancellationToken);
        return Results.Ok(retried);
    }
    private static async Task<IResult> GetPolicyAsync(string bucketName, IBucketPolicyRepository policies, CancellationToken cancellationToken)
    {
        return Results.Ok(new PolicyResponse(await policies.GetPolicyAsync(bucketName, cancellationToken) ?? ""));
    }

    private static async Task<IResult> PutPolicyAsync(
        HttpContext context,
        string bucketName,
        PolicyRequest request,
        IBucketPolicyRepository policies,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        using var _ = JsonDocument.Parse(request.Policy);
        await policies.PutPolicyAsync(bucketName, request.Policy, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "policy.put", bucketName, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> DeletePolicyAsync(
        HttpContext context,
        string bucketName,
        IBucketPolicyRepository policies,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        await policies.DeletePolicyAsync(bucketName, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "policy.delete", bucketName, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> ListObjectsAsync(
        string bucketName,
        string? prefix,
        string? delimiter,
        string? continuationToken,
        int? maxKeys,
        IObjectStore store,
        CancellationToken cancellationToken)
    {
        var result = await store.ListObjectsAsync(
            bucketName,
            new ListObjectsOptions(prefix, delimiter, continuationToken, maxKeys ?? 10_000),
            cancellationToken);
        return Results.Ok(result);
    }

    private static async Task<IResult> ListObjectVersionsAsync(
        string bucketName,
        string? prefix,
        string? delimiter,
        string? keyMarker,
        string? versionIdMarker,
        int? maxKeys,
        IObjectStore store,
        CancellationToken cancellationToken)
    {
        var result = await store.ListObjectVersionsAsync(
            bucketName,
            new ListObjectVersionsOptions(prefix, delimiter, keyMarker, versionIdMarker, maxKeys ?? 1000),
            cancellationToken);
        return Results.Ok(result);
    }

    private static async Task<IResult> HeadObjectAsync(string bucketName, string key, string? versionId, IObjectStore store, CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateObjectKey(key);
        return Results.Ok(await store.HeadObjectAsync(bucketName, key, versionId, cancellationToken));
    }

    private static async Task<IResult> DeleteObjectAsync(
        HttpContext context,
        string bucketName,
        string key,
        string? versionId,
        IObjectStore store,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateObjectKey(key);
        var deleted = await store.DeleteObjectAsync(bucketName, key, versionId, cancellationToken);
        await AppendAuditAsync(
            consoleStore,
            Actor(context),
            "object.delete",
            $"{bucketName}/{key}",
            "success",
            deleted.VersionId is null ? null : $"VersionId={deleted.VersionId}; DeleteMarker={deleted.DeleteMarker}.",
            cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> BatchDeleteObjectsAsync(
        HttpContext context,
        string bucketName,
        BatchDeleteObjectsRequest request,
        IObjectStore store,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        if (request.Objects is null || request.Objects.Count == 0)
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Objects list is required.", 400);
        }

        if (request.Objects.Count > 10_000)
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Batch delete supports at most 10000 objects.", 400);
        }

        foreach (var item in request.Objects)
        {
            S3NameValidator.ValidateObjectKey(item.Key);
        }

        var identifiers = request.Objects
            .Select(item => new BatchDeleteObjectIdentifier(item.Key, item.VersionId))
            .ToArray();
        var result = await store.DeleteObjectsAsync(bucketName, identifiers, cancellationToken);
        await AppendAuditAsync(
            consoleStore,
            Actor(context),
            "object.batch-delete",
            bucketName,
            result.Errors.Count == 0 ? "success" : "partial",
            $"Deleted={result.Deleted.Count}; Errors={result.Errors.Count}.",
            cancellationToken);
        return Results.Ok(result);
    }

    private static async Task<IResult> CopyObjectAsync(
        HttpContext context,
        string bucketName,
        CopyObjectConsoleRequest request,
        IObjectStore store,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateObjectKey(request.DestinationKey);
        var copied = await store.CopyObjectAsync(
            new CopyObjectRequest(
                request.SourceBucket,
                request.SourceKey,
                SourceVersionId: null,
                bucketName,
                request.DestinationKey,
                new Dictionary<string, string>(),
                CopyMetadataDirectives.Copy,
                ContentType: null,
                CacheControl: null,
                ContentDisposition: null),
            cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "object.copy", $"{bucketName}/{request.DestinationKey}", "success", null, cancellationToken);
        return Results.Ok(copied);
    }

    private static async Task<IResult> PresignUpload(
        HttpContext context,
        string bucketName,
        PresignRequest request,
        IOptions<XlFsOptions> storageOptions,
        SystemSettingsService settings,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var response = CreatePresignedResponse(
            context,
            bucketName,
            request.Key,
            HttpMethod.Put,
            request.ExpiresSeconds,
            storageOptions.Value,
            await settings.GetAsync(cancellationToken));
        await AppendAuditAsync(consoleStore, Actor(context), "object.presign-upload", $"{bucketName}/{request.Key}", "success", null, cancellationToken);
        return Results.Ok(response);
    }

    private static async Task<IResult> InitiateMultipartUploadAsync(
        HttpContext context,
        string bucketName,
        InitiateMultipartConsoleRequest request,
        IObjectStore store,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        S3NameValidator.ValidateObjectKey(request.Key);
        var upload = await store.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest(
                bucketName,
                request.Key,
                string.IsNullOrWhiteSpace(request.ContentType) ? "application/octet-stream" : request.ContentType,
                request.Metadata ?? new Dictionary<string, string>(),
                request.CacheControl,
                request.ContentDisposition),
            cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "object.multipart.initiate", $"{bucketName}/{request.Key}", "success", upload.UploadId, cancellationToken);
        return Results.Ok(new MultipartUploadConsoleResponse(upload.BucketName, upload.Key, upload.UploadId));
    }

    private static async Task<IResult> PresignMultipartPart(
        HttpContext context,
        string bucketName,
        PresignMultipartPartRequest request,
        IOptions<XlFsOptions> storageOptions,
        SystemSettingsService settings,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        S3NameValidator.ValidateObjectKey(request.Key);
        if (request.PartNumber is < 1 or > 10000)
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Part number must be between 1 and 10000.", 400);
        }

        var response = CreatePresignedResponse(
            context,
            bucketName,
            request.Key,
            HttpMethod.Put,
            request.ExpiresSeconds,
            storageOptions.Value,
            await settings.GetAsync(cancellationToken),
            new Dictionary<string, string>
            {
                ["partNumber"] = request.PartNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["uploadId"] = request.UploadId
            });
        await AppendAuditAsync(consoleStore, Actor(context), "object.multipart.presign-part", $"{bucketName}/{request.Key}", "success", $"UploadId={request.UploadId}; Part={request.PartNumber}.", cancellationToken);
        return Results.Ok(response);
    }

    private static async Task<IResult> CompleteMultipartUploadAsync(
        HttpContext context,
        string bucketName,
        CompleteMultipartConsoleRequest request,
        IObjectStore store,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        S3NameValidator.ValidateObjectKey(request.Key);
        var completed = await store.CompleteMultipartUploadAsync(
            new CompleteMultipartUploadRequest(
                bucketName,
                request.Key,
                request.UploadId,
                request.Parts.Select(part => new CompletedMultipartPart(part.PartNumber, part.ETag)).ToArray()),
            cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "object.multipart.complete", $"{bucketName}/{request.Key}", "success", request.UploadId, cancellationToken);
        return Results.Ok(completed);
    }

    private static async Task<IResult> AbortMultipartUploadAsync(
        HttpContext context,
        string bucketName,
        AbortMultipartConsoleRequest request,
        IObjectStore store,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        S3NameValidator.ValidateObjectKey(request.Key);
        await store.AbortMultipartUploadAsync(bucketName, request.Key, request.UploadId, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "object.multipart.abort", $"{bucketName}/{request.Key}", "success", request.UploadId, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> PresignDownload(
        HttpContext context,
        string bucketName,
        PresignRequest request,
        IOptions<XlFsOptions> storageOptions,
        SystemSettingsService settings,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var query = string.IsNullOrWhiteSpace(request.VersionId)
            ? null
            : new Dictionary<string, string> { ["versionId"] = request.VersionId };
        var response = CreatePresignedResponse(
            context,
            bucketName,
            request.Key,
            HttpMethod.Get,
            request.ExpiresSeconds,
            storageOptions.Value,
            await settings.GetAsync(cancellationToken),
            query);
        await AppendAuditAsync(consoleStore, Actor(context), "object.presign-download", $"{bucketName}/{request.Key}", "success", null, cancellationToken);
        return Results.Ok(response);
    }

    private static async Task<IResult> AccessKeysAsync(IConsoleStore consoleStore, CancellationToken cancellationToken)
    {
        return Results.Ok(await consoleStore.ListAccessKeysAsync(cancellationToken));
    }

    private static async Task<IResult> CreateAccessKeyAsync(
        HttpContext context,
        CreateAccessKeyRequest request,
        IConsoleStore consoleStore,
        IIamStore iamStore,
        CancellationToken cancellationToken)
    {
        ValidateOptionalPolicyJson(request.Policy);
        var created = !string.IsNullOrWhiteSpace(request.TenantId) || !string.IsNullOrWhiteSpace(request.UserName)
            ? await iamStore.CreateTenantAccessKeyAsync(request.AccessKey, request.Policy, request.TenantId, request.UserName, cancellationToken)
            : await consoleStore.CreateAccessKeyAsync(request.AccessKey, request.Policy, cancellationToken);
        var note = created.HasPolicy
            ? "Secret was returned once. Policy was attached."
            : "Secret was returned once.";
        await AppendAuditAsync(consoleStore, Actor(context), "access-key.create", created.AccessKey, "success", note, cancellationToken);
        return Results.Created($"/api/console/access-keys/{created.AccessKey}", created);
    }

    private static async Task<IResult> DeleteAccessKeyAsync(
        HttpContext context,
        string accessKey,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        await consoleStore.DeleteAccessKeyAsync(accessKey, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "access-key.delete", accessKey, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> SetAccessKeyStatusAsync(
        HttpContext context,
        string accessKey,
        SetAccessKeyStatusRequest request,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        await consoleStore.SetAccessKeyEnabledAsync(accessKey, request.Enabled, cancellationToken);
        await AppendAuditAsync(
            consoleStore,
            Actor(context),
            request.Enabled ? "access-key.enable" : "access-key.disable",
            accessKey,
            "success",
            null,
            cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> GetAccessKeyPolicyAsync(
        string accessKey,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var policy = await consoleStore.GetAccessKeyPolicyAsync(accessKey, cancellationToken);
        if (policy is null)
        {
            return Results.NotFound();
        }

        return Results.Ok(new PolicyResponse(policy));
    }

    private static async Task<IResult> PutAccessKeyPolicyAsync(
        HttpContext context,
        string accessKey,
        PolicyRequest request,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        ValidateRequiredPolicyJson(request.Policy);
        await consoleStore.PutAccessKeyPolicyAsync(accessKey, request.Policy, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "access-key.policy.put", accessKey, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteAccessKeyPolicyAsync(
        HttpContext context,
        string accessKey,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        await consoleStore.DeleteAccessKeyPolicyAsync(accessKey, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "access-key.policy.delete", accessKey, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> RotateAccessKeyAsync(
        HttpContext context,
        string accessKey,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var request = await IamEndpointRouteBuilderExtensions.ReadOptionalJsonAsync(
            context,
            MeansJsonContext.Default.RotateAccessKeyRequest,
            cancellationToken);
        var result = await consoleStore.RotateAccessKeyAsync(accessKey, request?.EffectiveDisableOldKey ?? true, cancellationToken);
        return Results.Ok(result);
    }

    private static async Task<IResult> ListIamUsersAsync(string? tenantId, IIamStore iamStore, CancellationToken cancellationToken)
    {
        var users = await iamStore.ListUsersAsync(tenantId, cancellationToken);
        return Results.Ok(users.Select(IamUserDto.From).ToArray());
    }

    private static async Task<IResult> CreateIamUserAsync(
        HttpContext context,
        CreateIamUserRequest request,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var created = await iamStore.CreateUserAsync(
            request.UserName,
            request.TenantId,
            request.EffectiveAttachedPolicies,
            request.InlinePolicyJson,
            request.ConsoleRole,
            request.ConsolePassword,
            cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "iam.user.create", created.UserName, "success", created.TenantId, cancellationToken);
        return Results.Created($"/api/console/iam/users/{created.UserName}", IamUserDto.From(created));
    }

    private static async Task<IResult> GetIamUserAsync(string userName, IIamStore iamStore, CancellationToken cancellationToken)
    {
        var user = await iamStore.GetUserAsync(userName, cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.NoSuchEntity, $"IAM user '{userName}' does not exist.", 404);
        return Results.Ok(IamUserDto.From(user));
    }

    private static async Task<IResult> DeleteIamUserAsync(
        HttpContext context,
        string userName,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        await iamStore.DeleteUserAsync(userName, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "iam.user.delete", userName, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> CreateIamUserAccessKeyAsync(
        HttpContext context,
        string userName,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var request = await IamEndpointRouteBuilderExtensions.ReadOptionalJsonAsync(
            context,
            MeansJsonContext.Default.CreateUserAccessKeyRequest,
            cancellationToken);
        var created = await iamStore.CreateUserAccessKeyAsync(userName, request?.AccessKey, request?.PolicyJson, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "iam.access-key.create", created.AccessKey, "success", $"User={userName}", cancellationToken);
        return Results.Created($"/api/console/access-keys/{created.AccessKey}", created);
    }

    private static async Task<IResult> ListIamRolesAsync(string? tenantId, IIamStore iamStore, CancellationToken cancellationToken)
    {
        return Results.Ok(await iamStore.ListRolesAsync(tenantId, cancellationToken));
    }

    private static async Task<IResult> CreateIamRoleAsync(
        HttpContext context,
        CreateIamRoleRequest request,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var created = await iamStore.CreateRoleAsync(
            request.RoleName,
            request.EffectiveAssumeRolePolicyJson,
            request.TenantId,
            request.EffectiveAttachedPolicies,
            request.InlinePolicyJson,
            request.MaxSessionDurationSeconds ?? 3600,
            cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "iam.role.create", created.RoleName, "success", created.TenantId, cancellationToken);
        return Results.Created($"/api/console/iam/roles/{created.RoleName}", created);
    }

    private static async Task<IResult> GetIamRoleAsync(string roleName, IIamStore iamStore, CancellationToken cancellationToken)
    {
        var role = await iamStore.GetRoleAsync(roleName, cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.NoSuchEntity, $"IAM role '{roleName}' does not exist.", 404);
        return Results.Ok(role);
    }

    private static async Task<IResult> DeleteIamRoleAsync(
        HttpContext context,
        string roleName,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        await iamStore.DeleteRoleAsync(roleName, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "iam.role.delete", roleName, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> ListIamPoliciesAsync(string? tenantId, IIamStore iamStore, CancellationToken cancellationToken)
    {
        return Results.Ok(await iamStore.ListPoliciesAsync(tenantId, cancellationToken));
    }

    private static async Task<IResult> GetIamPolicyAsync(string policyName, IIamStore iamStore, CancellationToken cancellationToken)
    {
        var policy = await iamStore.GetIamPolicyAsync(policyName, cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.NoSuchEntity, $"IAM policy '{policyName}' does not exist.", 404);
        return Results.Ok(policy);
    }

    private static async Task<IResult> PutIamPolicyAsync(
        HttpContext context,
        string policyName,
        PutIamPolicyRequest request,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var saved = await iamStore.PutIamPolicyAsync(policyName, request.EffectivePolicyJson, request.TenantId, request.Description, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "iam.policy.put", saved.PolicyName, "success", saved.TenantId, cancellationToken);
        return Results.Ok(saved);
    }

    private static async Task<IResult> DeleteIamPolicyAsync(
        HttpContext context,
        string policyName,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        await iamStore.DeleteIamPolicyAsync(policyName, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "iam.policy.delete", policyName, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> ListIamTenantsAsync(IIamStore iamStore, CancellationToken cancellationToken)
    {
        return Results.Ok(await iamStore.ListTenantsAsync(cancellationToken));
    }

    private static async Task<IResult> CreateIamTenantAsync(
        HttpContext context,
        CreateIamTenantRequest request,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var created = await iamStore.CreateTenantAsync(request.TenantId, request.Name, request.Description, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "iam.tenant.create", created.TenantId, "success", created.Name, cancellationToken);
        return Results.Created($"/api/console/iam/tenants/{created.TenantId}", created);
    }

    private static async Task<IResult> DeleteIamTenantAsync(
        HttpContext context,
        string tenantId,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        await iamStore.DeleteTenantAsync(tenantId, cancellationToken);
        await AppendAuditAsync(consoleStore, Actor(context), "iam.tenant.delete", tenantId, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> VerifyAuditChainAsync(IConsoleStore consoleStore, CancellationToken cancellationToken)
    {
        return Results.Ok(await consoleStore.VerifyAuditChainAsync(cancellationToken));
    }

    private static void ValidateOptionalPolicyJson(string? policy)
    {
        if (string.IsNullOrWhiteSpace(policy))
        {
            return;
        }

        ValidateRequiredPolicyJson(policy);
    }

    private static void ValidateRequiredPolicyJson(string? policy)
    {
        if (string.IsNullOrWhiteSpace(policy))
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Policy is required.", 400);
        }

        try
        {
            using var _ = JsonDocument.Parse(policy);
        }
        catch (JsonException)
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Policy is not valid JSON.", 400);
        }
    }

    private static async Task<IResult> AuditAsync(int? limit, IConsoleStore consoleStore, CancellationToken cancellationToken)
    {
        return Results.Ok(await consoleStore.ListAuditAsync(limit ?? 100, cancellationToken));
    }

    private static async Task<IResult> SettingsAsync(
        SystemSettingsService settings,
        CancellationToken cancellationToken)
    {
        return Results.Ok(SystemSettingsResponse.From(await settings.GetAsync(cancellationToken)));
    }

    private static async Task<IResult> UpdateSettingsAsync(
        HttpContext context,
        UpdateSystemSettingsRequest request,
        SystemSettingsService settings,
        IConsoleStore consoleStore,
        CancellationToken cancellationToken)
    {
        var updated = await settings.SaveAsync(new SystemSettings(request.MaxUploadSizeBytes, request.PublicOrigin), cancellationToken);
        await AppendAuditAsync(
            consoleStore,
            Actor(context),
            "settings.update",
            "system",
            "success",
            $"Max upload size set to {updated.MaxUploadSizeBytes} bytes. Public origin: {updated.PublicOrigin ?? "(auto)"}.",
            cancellationToken);
        return Results.Ok(SystemSettingsResponse.From(updated));
    }

    private static PresignedTransferResponse CreatePresignedResponse(
        HttpContext context,
        string bucketName,
        string key,
        HttpMethod method,
        int? requestedExpiresSeconds,
        XlFsOptions storageOptions,
        SystemSettings settings,
        IReadOnlyDictionary<string, string>? query = null)
    {
        S3NameValidator.ValidateBucketName(bucketName);
        S3NameValidator.ValidateObjectKey(key);
        var expiresSeconds = Math.Clamp(requestedExpiresSeconds ?? 900, 60, 604800);
        var origin = settings.PublicOrigin ?? $"{context.Request.Scheme}://{context.Request.Host}";
        var builder = new UriBuilder($"{origin}/s3/{Uri.EscapeDataString(bucketName)}/{EscapeKey(key)}");
        if (query is not null && query.Count > 0)
        {
            builder.Query = string.Join("&", query.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
        }

        var signed = SigV4RequestSigner.Presign(
            builder.Uri,
            method,
            new SigV4SigningCredentials(storageOptions.DefaultAccessKey, storageOptions.DefaultSecretKey),
            TimeSpan.FromSeconds(expiresSeconds));
        var url = settings.PublicOrigin is null ? signed.PathAndQuery : signed.AbsoluteUri;
        return new PresignedTransferResponse(method.Method, url, expiresSeconds);
    }

    private static IResult TooManyAttempts(HttpContext context, TimeSpan retryAfter)
    {
        var seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
        context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        return Results.Json(
            new ConsoleApiError(
                MeansErrorCodes.SlowDown,
                $"Too many failed login attempts. Try again in {seconds} seconds.",
                StatusCodes.Status429TooManyRequests),
            MeansJsonContext.Default.ConsoleApiError,
            statusCode: StatusCodes.Status429TooManyRequests);
    }

    private static async Task ApplyFailedLoginDelayAsync(ConsoleOptions options, CancellationToken cancellationToken)
    {
        var delayMilliseconds = Math.Clamp(options.FailedAuthenticationDelayMilliseconds, 0, 5_000);
        if (delayMilliseconds > 0)
        {
            await Task.Delay(delayMilliseconds, cancellationToken);
        }
    }

    private static async Task AppendAuditAsync(
        IConsoleStore consoleStore,
        string actor,
        string action,
        string resource,
        string status,
        string? message,
        CancellationToken cancellationToken)
    {
        await consoleStore.AppendAuditAsync(
            new AuditEntry(0, DateTimeOffset.UtcNow, actor, action, resource, status, message),
            cancellationToken);
    }

    private static string Actor(HttpContext context)
    {
        return context.User.Identity?.Name ?? "anonymous";
    }

    private static string EscapeKey(string key)
    {
        return string.Join('/', key.Split('/').Select(Uri.EscapeDataString));
    }

    private static string ResolvePath(string path)
    {
        return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));
    }

    private static string ResolveMetadataPath(XlFsOptions storage)
    {
        var root = storage.Disks.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path)) ?? storage.ObjectsPath;
        return Path.Combine(ResolvePath(root), ".means.sys", "meta");
    }

    private static DateTimeOffset TruncateToHour(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
    }

    private static DashboardCapacityResponse GetCapacity(string objectsPath, long objectBytes)
    {
        try
        {
            var capacity = StoragePathCapacityReader.Read(objectsPath);
            var totalBytes = capacity.TotalBytes;
            var freeBytes = capacity.AvailableBytes;
            var usedBytes = Math.Max(0, totalBytes - freeBytes);
            return new DashboardCapacityResponse(
                totalBytes,
                usedBytes,
                freeBytes,
                objectBytes,
                totalBytes == 0 ? 0 : Math.Round(usedBytes * 100d / totalBytes, 2));
        }
        catch
        {
            return new DashboardCapacityResponse(
                TotalBytes: objectBytes,
                UsedBytes: objectBytes,
                FreeBytes: 0,
                ObjectBytes: objectBytes,
                UsedPercent: objectBytes > 0 ? 100 : 0);
        }
    }

    private static DateTimeOffset ClusterOfflineBefore(ClusterOptions options)
    {
        return DateTimeOffset.UtcNow.Subtract(TimeSpan.FromSeconds(Math.Max(5, options.OfflineAfterSeconds)));
    }

    private static IReadOnlyList<DashboardPoolResponse> BuildDashboardPools(
        ClusterTopology topology,
        DashboardCapacityResponse fallbackCapacity,
        long objectBytes,
        int fallbackDriveCount,
        int fallbackOnlineDrives)
    {
        if (topology.Pools.Count == 0)
        {
            return
            [
                new DashboardPoolResponse(
                    "Pool 1",
                    fallbackCapacity.TotalBytes,
                    fallbackCapacity.UsedBytes,
                    fallbackCapacity.FreeBytes,
                    fallbackCapacity.ObjectBytes,
                    fallbackDriveCount,
                    fallbackOnlineDrives,
                    fallbackDriveCount - fallbackOnlineDrives)
            ];
        }

        var disksByPool = topology.Nodes
            .SelectMany(node => node.Disks)
            .GroupBy(disk => disk.PoolId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var singlePoolObjectBytes = topology.Pools.Count == 1 ? objectBytes : 0;
        return topology.Pools.Select(pool =>
        {
            disksByPool.TryGetValue(pool.PoolId, out var disks);
            disks ??= [];
            var onlineDrives = disks.Count(disk => disk.Status == StorageDiskStatuses.Online);
            var totalBytes = Math.Max(0, pool.TotalBytes);
            var freeBytes = Math.Max(0, pool.AvailableBytes);
            return new DashboardPoolResponse(
                pool.Name,
                totalBytes,
                Math.Max(0, totalBytes - freeBytes),
                freeBytes,
                singlePoolObjectBytes,
                pool.DiskCount,
                onlineDrives,
                pool.DiskCount - onlineDrives);
        }).ToArray();
    }

    private static DashboardPathStatusResponse GetPathStatus(string name, string path, bool isFilePath)
    {
        try
        {
            var directory = isFilePath ? Path.GetDirectoryName(path) : path;
            var online = !string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory);
            return new DashboardPathStatusResponse(name, path, online);
        }
        catch
        {
            return new DashboardPathStatusResponse(name, path, Online: false);
        }
    }

    private static IReadOnlyList<DashboardHourlyMetricResponse> PadHourlyMetrics(
        DateTimeOffset startUtc,
        int hours,
        IReadOnlyList<ConsoleHourlyMetric> metrics)
    {
        var byHour = metrics.ToDictionary(metric => TruncateToHour(metric.HourUtc), metric => metric);
        List<DashboardHourlyMetricResponse> hourly = [with(capacity: hours)];
        for (var index = 0; index < hours; index++)
        {
            var hour = startUtc.AddHours(index);
            if (byHour.TryGetValue(hour, out var metric))
            {
                hourly.Add(new DashboardHourlyMetricResponse(
                    hour,
                    metric.RequestCount,
                    metric.ErrorCount,
                    metric.IngressBytes,
                    metric.EgressBytes,
                    metric.PutCount,
                    metric.GetCount,
                    metric.DeleteCount,
                    metric.HeadCount,
                    metric.ListCount));
                continue;
            }

            hourly.Add(new DashboardHourlyMetricResponse(hour, 0, 0, 0, 0, 0, 0, 0, 0, 0));
        }

        return hourly;
    }

    private static IReadOnlyList<DashboardRecentBucketResponse> BuildRecentBuckets(
        IReadOnlyList<ConsoleBucketActivity> activity,
        IReadOnlyList<BucketUsageInfo> buckets,
        IReadOnlyDictionary<string, BucketUsageInfo> usageByBucket)
    {
        if (activity.Count > 0)
        {
            return activity.Select(item =>
            {
                usageByBucket.TryGetValue(item.BucketName, out var usage);
                return new DashboardRecentBucketResponse(
                    item.BucketName,
                    item.RequestCount,
                    item.ErrorCount,
                    item.IngressBytes,
                    item.EgressBytes,
                    usage?.ObjectCount ?? 0,
                    usage?.TotalBytes ?? 0,
                    item.LastActivityAt);
            }).ToArray();
        }

        return buckets
            .OrderByDescending(bucket => bucket.TotalBytes)
            .ThenBy(bucket => bucket.BucketName, StringComparer.Ordinal)
            .Take(5)
            .Select(bucket => new DashboardRecentBucketResponse(
                bucket.BucketName,
                RequestCount: 0,
                ErrorCount: 0,
                IngressBytes: 0,
                EgressBytes: 0,
                bucket.ObjectCount,
                bucket.TotalBytes,
                LastActivityAt: null))
            .ToArray();
    }

    private static BucketSettings NormalizeBucketSettings(string bucketName, UpdateBucketSettingsRequest request)
    {
        return new BucketSettings(
            bucketName,
            NormalizeResponseHeaders(request.DefaultResponseHeaders),
            NormalizeMetadata(request.DefaultMetadata),
            DateTimeOffset.UtcNow);
    }

    private static IReadOnlyDictionary<string, string> NormalizeResponseHeaders(IReadOnlyDictionary<string, string>? headers)
    {
        SortedDictionary<string, string> normalized = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var item in headers ?? ReadOnlyDictionary<string, string>.Empty)
        {
            var name = CanonicalResponseHeaderName(item.Key);
            if (name is null)
            {
                throw new MeansException(MeansErrorCodes.InvalidArgument, $"Unsupported default response header '{item.Key}'.", 400);
            }

            var value = NormalizeHeaderValue(item.Value, name);
            if (value is not null)
            {
                normalized[name] = value;
            }
        }

        return normalized;
    }

    private static IReadOnlyDictionary<string, string> NormalizeMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        SortedDictionary<string, string> normalized = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var item in metadata ?? ReadOnlyDictionary<string, string>.Empty)
        {
            var name = item.Key.Trim();
            if (name.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase))
            {
                name = name["x-amz-meta-".Length..];
            }

            if (!IsSafeMetadataName(name))
            {
                throw new MeansException(MeansErrorCodes.InvalidArgument, $"Invalid metadata name '{item.Key}'.", 400);
            }

            var value = NormalizeHeaderValue(item.Value, "x-amz-meta-" + name);
            if (value is not null)
            {
                normalized[name.ToLowerInvariant()] = value;
            }
        }

        if (normalized.Count > 20)
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Bucket default metadata supports at most 20 entries.", 400);
        }

        return normalized;
    }

    private static string? CanonicalResponseHeaderName(string name)
    {
        return name.Trim().ToLowerInvariant() switch
        {
            "cache-control" => "Cache-Control",
            "content-disposition" => "Content-Disposition",
            "content-language" => "Content-Language",
            "expires" => "Expires",
            _ => null
        };
    }

    private static string? NormalizeHeaderValue(string value, string fieldName)
    {
        var normalized = value.Trim();
        if (normalized.Length == 0)
        {
            return null;
        }

        if (normalized.Length > 1024 || normalized.Any(character => character is '\r' or '\n'))
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, $"Invalid value for {fieldName}.", 400);
        }

        if (string.Equals(fieldName, "Expires", StringComparison.OrdinalIgnoreCase)
            && !DateTimeOffset.TryParse(normalized, out _))
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Expires must be a valid HTTP date.", 400);
        }

        return normalized;
    }

    private static bool IsSafeMetadataName(string value)
    {
        if (value.Length is < 1 or > 64)
        {
            return false;
        }

        return value.All(character =>
            character is >= 'a' and <= 'z'
            || character is >= 'A' and <= 'Z'
            || character is >= '0' and <= '9'
            || character is '-' or '_' or '.');
    }
}

public sealed record LoginRequest(string UserName, string Password);

public sealed record SessionResponse(bool Authenticated, string UserName, string Role = "Admin");

public sealed record OverviewResponse(
    long BucketCount,
    long ObjectCount,
    long TotalBytes,
    string MetadataPath,
    string ObjectsPath,
    string ServiceHost,
    string DomainSuffix,
    string AliasPrefix,
    string Version,
    IReadOnlyList<BucketUsageInfo> TopBuckets);

public sealed record DashboardStatsResponse(
    DashboardRangeResponse Range,
    DashboardCapacityResponse Capacity,
    DashboardSummaryResponse Summary,
    DashboardNodesResponse Nodes,
    IReadOnlyList<DashboardHourlyMetricResponse> Hourly,
    IReadOnlyList<DashboardRecentBucketResponse> RecentBuckets,
    IReadOnlyList<DashboardPoolResponse> Pools);

public sealed record BucketSummaryResponse(
    int Hours,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    BucketConsoleSummary Summary);

public sealed record DashboardRangeResponse(int Hours, DateTimeOffset StartUtc, DateTimeOffset EndUtc);

public sealed record DashboardCapacityResponse(
    long TotalBytes,
    long UsedBytes,
    long FreeBytes,
    long ObjectBytes,
    double UsedPercent);

public sealed record DashboardSummaryResponse(
    long BucketCount,
    long ObjectCount,
    long TotalBytes,
    long RequestCount,
    long ErrorCount,
    string Version);

public sealed record DashboardNodesResponse(
    int ServersOnline,
    int ServersOffline,
    int DrivesOnline,
    int DrivesOffline,
    string MetadataPath,
    string ObjectsPath,
    string ServiceHost,
    string DomainSuffix,
    string AliasPrefix,
    IReadOnlyList<DashboardPathStatusResponse> Paths);

public sealed record DashboardPathStatusResponse(string Name, string Path, bool Online);

public sealed record DashboardHourlyMetricResponse(
    DateTimeOffset HourUtc,
    long RequestCount,
    long ErrorCount,
    long IngressBytes,
    long EgressBytes,
    long PutCount,
    long GetCount,
    long DeleteCount,
    long HeadCount,
    long ListCount);

public sealed record DashboardRecentBucketResponse(
    string BucketName,
    long RequestCount,
    long ErrorCount,
    long IngressBytes,
    long EgressBytes,
    long ObjectCount,
    long TotalBytes,
    DateTimeOffset? LastActivityAt);

public sealed record DashboardPoolResponse(
    string Name,
    long TotalBytes,
    long UsedBytes,
    long FreeBytes,
    long ObjectBytes,
    int DriveCount,
    int OnlineDrives,
    int OfflineDrives);

public sealed record BackgroundTaskManagementResponse(
    IReadOnlyList<BackgroundTaskGroup> Groups,
    IReadOnlyList<BackgroundTaskSnapshot> Tasks,
    IReadOnlyList<BackgroundTaskRunRecord> History);

public sealed record CreateBucketRequest(string BucketName);

public sealed record UpdateBucketSettingsRequest(
    IReadOnlyDictionary<string, string>? DefaultResponseHeaders,
    IReadOnlyDictionary<string, string>? DefaultMetadata);

public sealed record BucketVersioningConsoleRequest(string Status);

public sealed record BucketEncryptionConsoleRequest(
    string SseAlgorithm,
    string? KmsMasterKeyId = null,
    bool BucketKeyEnabled = false);

public sealed record BucketEncryptionConsoleResponse(
    bool Enabled,
    string? SseAlgorithm,
    string? KmsMasterKeyId,
    bool BucketKeyEnabled);

public sealed record BucketLifecycleConsoleRequest(IReadOnlyList<LifecycleRuleConsoleRequest> Rules);

public sealed record LifecycleRuleConsoleRequest(
    string Id,
    string Status,
    string? Prefix,
    int? ExpirationDays,
    int? NoncurrentVersionExpirationDays,
    int? AbortIncompleteMultipartUploadDays);

public sealed record BucketReplicationConsoleRequest(
    string? Role,
    IReadOnlyList<BucketReplicationRuleConsoleRequest> Rules);

public sealed record BucketReplicationRuleConsoleRequest(
    string? Id,
    int? Priority,
    string? Status,
    string? Prefix,
    IReadOnlyDictionary<string, string>? Tags,
    string? DeleteMarkerReplicationStatus,
    ReplicationDestinationConsoleRequest? Destination);

public sealed record ReplicationDestinationConsoleRequest(
    string Bucket,
    string? StorageClass = null,
    string? Endpoint = null,
    string? Region = null,
    string? AccessKey = null,
    string? SecretKey = null);

public sealed record PolicyRequest(string Policy);

public sealed record PolicyResponse(string Policy);

public sealed record CopyObjectConsoleRequest(string SourceBucket, string SourceKey, string DestinationKey);

public sealed record BatchDeleteObjectsRequest(IReadOnlyList<BatchDeleteObjectItem> Objects);

public sealed record BatchDeleteObjectItem(string Key, string? VersionId = null);

public sealed record PresignRequest(string Key, int? ExpiresSeconds, string? VersionId = null);

public sealed record PresignedTransferResponse(string Method, string Url, int ExpiresSeconds);

public sealed record InitiateMultipartConsoleRequest(
    string Key,
    string? ContentType,
    IReadOnlyDictionary<string, string>? Metadata,
    string? CacheControl,
    string? ContentDisposition);

public sealed record MultipartUploadConsoleResponse(string BucketName, string Key, string UploadId);

public sealed record PresignMultipartPartRequest(string Key, string UploadId, int PartNumber, int? ExpiresSeconds);

public sealed record CompleteMultipartConsoleRequest(string Key, string UploadId, IReadOnlyList<CompletedMultipartPartConsoleRequest> Parts);

public sealed record CompletedMultipartPartConsoleRequest(int PartNumber, string ETag);

public sealed record AbortMultipartConsoleRequest(string Key, string UploadId);

public sealed record CreateAccessKeyRequest(string? AccessKey, string? Policy = null, string? TenantId = null, string? UserName = null);

public sealed record SetAccessKeyStatusRequest(bool Enabled);

public sealed record UpdateSystemSettingsRequest(long MaxUploadSizeBytes, string? PublicOrigin = null);

public sealed record SystemSettingsResponse(
    long MaxUploadSizeBytes,
    long MinimumMaxUploadSizeBytes,
    long MaximumMaxUploadSizeBytes,
    string? PublicOrigin)
{
    public static SystemSettingsResponse From(SystemSettings settings)
    {
        return new SystemSettingsResponse(
            settings.MaxUploadSizeBytes,
            SystemSettings.MinimumMaxUploadSizeBytes,
            SystemSettings.MaximumMaxUploadSizeBytes,
            settings.PublicOrigin);
    }
}

public sealed record SaveErasureCodingProfileRequest(
    int DataShards,
    int ParityShards,
    int CellSizeBytes,
    bool Enabled);

public sealed record BucketQuotaConsoleRequest(
    long? MaxBytes,
    long? MaxObjects,
    string? Mode = QuotaModes.Hard);

public sealed record BucketQuotaConsoleResponse(
    string BucketName,
    BucketQuota? Quota,
    QuotaUsage Usage);

public sealed record TenantQuotaConsoleRequest(
    long? MaxBytes,
    long? MaxObjects,
    string? Mode = QuotaModes.Hard);

public sealed record TenantQuotaConsoleResponse(
    string TenantId,
    TenantQuota? Quota,
    QuotaUsage Usage);
