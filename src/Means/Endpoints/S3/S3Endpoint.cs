using System.Globalization;
using System.Text.Json;
using Means.Core;
using Means.Endpoints.Sts;
using Means.Protocol.S3;
using Microsoft.Extensions.Options;

namespace Means.Endpoints.S3;

internal readonly record struct CorsRuleMatched(string AllowedHeaders, string ExposeHeaders, int? MaxAgeSeconds);
internal readonly record struct CorsRuleNotMatched;
internal union CorsMatchResult(CorsRuleMatched, CorsRuleNotMatched);

/// <summary>
/// Single ASP.NET Core entry point for the S3-compatible data plane.
/// Resolves each request into an <see cref="S3Operation"/> once and delegates execution
/// through exhaustive pattern matching.
/// </summary>
public static class S3Endpoint
{
    public static async Task HandleAsync(
        HttpContext context,
        IObjectStore store,
        IBucketEncryptionStore encryptionStore,
        IObjectLockStore objectLockStore,
        IQuotaStore quotaStore,
        IStorageClassPolicy storageClassPolicy,
        IReplicationStore replicationStore,
        IBucketPolicyRepository policies,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        IOptions<S3AddressingOptions> addressingOptions,
        CancellationToken cancellationToken)
    {
        var requestId = S3RequestIds.New();
        S3Address? address = null;
        var isListOperation = false;
        var handledError = false;
        S3ResponseWriter.StartTraceHeaders(context, requestId);

        var addressing = addressingOptions.Value;
        try
        {
            var resolved = context.ResolveS3Request(addressing);
            var resolvedAddress = resolved.Address;
            address = resolvedAddress;
            if (resolvedAddress is S3ServiceAddress
                && await StsEndpointRouteBuilderExtensions.TryHandleStsFromS3RootAsync(
                    context,
                    accessKeys,
                    iamStore,
                    consoleStore,
                    policyEvaluator,
                    verifier,
                    cancellationToken))
            {
                return;
            }

            var operation = resolved.Operation;
            isListOperation = operation.IsListOperation;
            var authorizer = new S3RequestAuthorizer(accessKeys, iamStore, store, policies, policyEvaluator, verifier);
            var region = string.IsNullOrWhiteSpace(addressing.Region) ? "us-east-1" : addressing.Region.Trim();

            await S3RequestRouter.DispatchAsync(
                context,
                operation,
                region,
                requestId,
                store,
                encryptionStore,
                iamStore,
                objectLockStore,
                quotaStore,
                storageClassPolicy,
                replicationStore,
                policies,
                consoleStore,
                authorizer,
                cancellationToken);
        }
        catch (MeansException ex)
        {
            handledError = true;
            await S3ResponseWriter.WriteErrorAsync(context, ex.StatusCode, ex.Code, ex.Message, requestId, ex.ResponseHeaders, cancellationToken);
        }
        catch (JsonException)
        {
            handledError = true;
            await S3ResponseWriter.WriteErrorAsync(context, StatusCodes.Status400BadRequest, MeansErrorCodes.InvalidArgument, "Invalid JSON document.", requestId, responseHeaders: null, cancellationToken);
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            handledError = true;
            await S3ResponseWriter.WriteErrorAsync(
                context,
                StatusCodes.Status413PayloadTooLarge,
                MeansErrorCodes.EntityTooLarge,
                "Request body exceeds the configured upload limit.",
                requestId,
                responseHeaders: null,
                cancellationToken);
        }
        catch
        {
            handledError = true;
            throw;
        }
        finally
        {
            await TryRecordMetricAsync(context, consoleStore, address, isListOperation, handledError);
        }
    }

    internal static async Task HandleCorsPreflightAsync(
        HttpContext context,
        IObjectStore store,
        string bucketName,
        CancellationToken cancellationToken)
    {
        var origin = context.Request.Headers.Origin.ToString();
        var requestedMethod = context.Request.Headers.AccessControlRequestMethod.ToString();
        if (string.IsNullOrWhiteSpace(origin) || string.IsNullOrWhiteSpace(requestedMethod))
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        var configuration = await store.GetBucketCorsAsync(bucketName, cancellationToken);
        if (configuration is null || MatchCorsRule(configuration.Xml, origin, requestedMethod) is not CorsRuleMatched matched)
        {
            throw new MeansException(MeansErrorCodes.AccessDenied, "CORS is not enabled for this origin or method.", 403);
        }

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.Headers.AccessControlAllowOrigin = origin;
        context.Response.Headers.AccessControlAllowMethods = requestedMethod;
        if (!string.IsNullOrWhiteSpace(matched.AllowedHeaders))
        {
            context.Response.Headers.AccessControlAllowHeaders = matched.AllowedHeaders;
        }

        if (!string.IsNullOrWhiteSpace(matched.ExposeHeaders))
        {
            context.Response.Headers.AccessControlExposeHeaders = matched.ExposeHeaders;
        }

        if (matched.MaxAgeSeconds is not null)
        {
            context.Response.Headers.AccessControlMaxAge = matched.MaxAgeSeconds.Value.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static CorsMatchResult MatchCorsRule(string xml, string origin, string method)
    {
        foreach (var rule in S3Xml.Elements(xml, "CORSRule"))
        {
            var origins = ElementValues(rule, "AllowedOrigin").ToArray();
            var methods = ElementValues(rule, "AllowedMethod").ToArray();
            if (!origins.Any(value => value == "*" || string.Equals(value, origin, StringComparison.OrdinalIgnoreCase))
                || !methods.Any(value => string.Equals(value, method, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var allowedHeaders = string.Join(", ", ElementValues(rule, "AllowedHeader"));
            var exposeHeaders = string.Join(", ", ElementValues(rule, "ExposeHeader"));
            int? maxAge = int.TryParse(ElementValues(rule, "MaxAgeSeconds").FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
            return new CorsRuleMatched(allowedHeaders, exposeHeaders, maxAge);
        }

        return new CorsRuleNotMatched();
    }

    private static IEnumerable<string> ElementValues(string xml, string localName)
    {
        foreach (var content in S3Xml.Elements(xml, localName))
        {
            yield return S3Xml.DecodeXml(content);
        }
    }

    private static async Task TryRecordMetricAsync(
        HttpContext context,
        IConsoleStore consoleStore,
        S3Address? address,
        bool isListOperation,
        bool handledError)
    {
        try
        {
            var ingressBytes = context[S3MetricKind.IngressBytes];
            if (ingressBytes == 0 && HttpMethods.IsPut(context.Request.Method))
            {
                ingressBytes = context.Request.ContentLength ?? 0;
            }

            await consoleStore.RecordRequestMetricAsync(
                new ConsoleRequestMetric(
                    DateTimeOffset.UtcNow,
                    address?.BucketName,
                    context.Request.Method,
                    isListOperation,
                    handledError || context.Response.StatusCode >= StatusCodes.Status400BadRequest,
                    ingressBytes,
                    context[S3MetricKind.EgressBytes]),
                CancellationToken.None);
        }
        catch
        {
            // Metrics must never change data-plane behavior.
        }
    }
}
