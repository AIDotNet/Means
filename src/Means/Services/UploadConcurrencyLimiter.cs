using System.Runtime.CompilerServices;
using Means.Configuration;
using Microsoft.Extensions.Options;

namespace Means.Services;

public readonly record struct UploadLeaseSaturated;

/// <summary>
/// Non-boxing C# 15 union representing the outcome of acquiring an upload concurrency slot.
/// </summary>
[Union]
public readonly struct UploadLeaseAcquisition : IUnion
{
    private readonly UploadConcurrencyLease? _lease;

    public UploadLeaseAcquisition(UploadConcurrencyLease lease)
    {
        _lease = lease ?? throw new ArgumentNullException(nameof(lease));
    }

    public UploadLeaseAcquisition(UploadLeaseSaturated value)
    {
        _ = value;
        _lease = null;
    }

    public object? Value => _lease is not null ? _lease : new UploadLeaseSaturated();

    public bool HasValue => true;

    public bool TryGetValue(out UploadConcurrencyLease value)
    {
        value = _lease!;
        return _lease is not null;
    }

    public bool TryGetValue(out UploadLeaseSaturated value)
    {
        value = default;
        return _lease is null;
    }
}

public sealed class UploadConcurrencyLimiter
{
    private readonly SemaphoreSlim _semaphore;

    public UploadConcurrencyLimiter(IOptions<RequestLimitsOptions> options)
    {
        MaxConcurrentUploads = Math.Clamp(options.Value.MaxConcurrentUploadRequests, 1, 100000);
        _semaphore = new SemaphoreSlim(MaxConcurrentUploads, MaxConcurrentUploads);
    }

    public int MaxConcurrentUploads { get; }

    public int InFlightUploads => MaxConcurrentUploads - _semaphore.CurrentCount;

    public ValueTask<UploadLeaseAcquisition> AcquireAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _semaphore.Wait(0)
            ? ValueTask.FromResult<UploadLeaseAcquisition>(new UploadConcurrencyLease(_semaphore))
            : ValueTask.FromResult<UploadLeaseAcquisition>(new UploadLeaseSaturated());
    }
}

public sealed class UploadConcurrencyLease : IDisposable, IAsyncDisposable
{
    private readonly SemaphoreSlim _semaphore;
    private int _disposed;

    internal UploadConcurrencyLease(SemaphoreSlim semaphore)
    {
        _semaphore = semaphore;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _semaphore.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
