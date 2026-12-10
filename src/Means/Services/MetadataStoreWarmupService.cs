using Means.Core;
using Means.Infrastructure.XlFs;

namespace Means.Services;

/// <summary>
/// Forces the local metadata store to initialize during host startup and attaches the
/// multi-pool control-plane coordinator before any requests or background workers execute.
/// </summary>
public sealed class MetadataStoreWarmupService : IHostedService
{
    private readonly XlFsStore _store;
    private readonly IClusterControlPlaneCoordinator _controlPlane;

    public MetadataStoreWarmupService(XlFsStore store, IClusterControlPlaneCoordinator controlPlane)
    {
        _store = store;
        _controlPlane = controlPlane;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _store.AttachClusterCoordinator(_controlPlane);
        return _store.InitializeAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
