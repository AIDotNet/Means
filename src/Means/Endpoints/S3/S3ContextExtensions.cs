using Means.Protocol.S3;

namespace Means.Endpoints.S3;

internal enum S3MetricKind
{
    IngressBytes,
    EgressBytes
}

internal sealed record ResolvedS3Request(S3Address Address, S3Operation Operation);

/// <summary>
/// C# 15 extension indexers and helpers for per-request S3 state on <see cref="HttpContext"/>,
/// replacing raw string keys in <c>HttpContext.Items</c> and avoiding duplicate address/operation resolution.
/// </summary>
internal static class S3ContextExtensions
{
    private static readonly object IngressKey = new();
    private static readonly object EgressKey = new();
    private static readonly object ResolvedRequestKey = new();

    extension(HttpContext context)
    {
        public long this[S3MetricKind metric]
        {
            get
            {
                var key = metric switch
                {
                    S3MetricKind.IngressBytes => IngressKey,
                    S3MetricKind.EgressBytes => EgressKey,
                    _ => throw new ArgumentOutOfRangeException(nameof(metric))
                };

                return context.Items.TryGetValue(key, out var value) && value is long bytes ? bytes : 0;
            }
            set
            {
                var key = metric switch
                {
                    S3MetricKind.IngressBytes => IngressKey,
                    S3MetricKind.EgressBytes => EgressKey,
                    _ => throw new ArgumentOutOfRangeException(nameof(metric))
                };

                context.Items[key] = value;
            }
        }

        public ResolvedS3Request ResolveS3Request(S3AddressingOptions addressing)
        {
            if (context.Items.TryGetValue(ResolvedRequestKey, out var cached)
                && cached is ResolvedS3Request resolved)
            {
                return resolved;
            }

            var address = S3AddressResolver.Resolve(context.Request, addressing);
            var operation = S3OperationResolver.Resolve(context, address);
            var created = new ResolvedS3Request(address, operation);
            context.Items[ResolvedRequestKey] = created;
            return created;
        }
    }
}
