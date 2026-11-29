using System.Diagnostics;
using Means.Configuration;
using Means.Protocol.S3;
using Means.Security;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

namespace Means.Middleware;

public static partial class StructuredRequestLoggingMiddleware
{
    private const string LoggerCategoryName = "Means.Http.Requests";

    public static WebApplicationBuilder ConfigureMeansStructuredLogging(this WebApplicationBuilder builder)
    {
        builder.Logging.ConfigureMeansConsoleLogging(builder.Configuration);
        return builder;
    }

    public static ILoggingBuilder ConfigureMeansConsoleLogging(this ILoggingBuilder logging, IConfiguration configuration)
    {
        logging.Services.Configure<LoggingOptions>(configuration.GetSection("Means:Logging"));

        // Register both console formatters and resolve the active formatter lazily from IConfiguration
        // so late configuration overrides (such as environment variables or WebApplicationFactory) are honored.
        logging.AddSimpleConsole();
        logging.AddJsonConsole();

        logging.Services.AddOptions<ConsoleLoggerOptions>()
            .Configure<IServiceProvider>((options, services) =>
            {
                var current = ReadLoggingOptions(services.GetService<IConfiguration>() ?? configuration);
                options.FormatterName = current.IsJsonFormat
                    ? ConsoleFormatterNames.Json
                    : ConsoleFormatterNames.Simple;
            });

        logging.Services.AddOptions<JsonConsoleFormatterOptions>()
            .Configure<IServiceProvider>((options, services) =>
            {
                var current = ReadLoggingOptions(services.GetService<IConfiguration>() ?? configuration);
                options.IncludeScopes = current.IncludeScopes;
                options.UseUtcTimestamp = current.UseUtcTimestamp;
                options.TimestampFormat = "O";
            });

        logging.Services.AddOptions<SimpleConsoleFormatterOptions>()
            .Configure<IServiceProvider>((options, services) =>
            {
                var current = ReadLoggingOptions(services.GetService<IConfiguration>() ?? configuration);
                options.IncludeScopes = current.IncludeScopes;
                options.UseUtcTimestamp = current.UseUtcTimestamp;
                options.SingleLine = true;
                options.TimestampFormat = "O";
            });

        return logging;
    }

    public static IApplicationBuilder UseMeansStructuredRequestLogging(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            var loggingOptions = context.RequestServices.GetService<IOptions<LoggingOptions>>()?.Value ?? new LoggingOptions();
            if (!loggingOptions.LogRequests)
            {
                await next();
                return;
            }

            var loggerFactory = context.RequestServices.GetRequiredService<ILoggerFactory>();
            var logger = loggerFactory.CreateLogger(LoggerCategoryName);
            var addressing = context.RequestServices.GetService<IOptions<S3AddressingOptions>>()?.Value ?? new S3AddressingOptions();

            var method = context.Request.Method;
            var path = context.Request.Path.HasValue ? context.Request.Path.Value! : "/";
            var clientIp = ClientIpResolver.Resolve(context);
            var traceId = ResolveTraceId(context);
            var initialRequestId = ResolveRequestId(context);
            var s3 = ResolveS3Context(context, addressing);

            IDisposable? scope = null;
            if (loggingOptions.IncludeScopes)
            {
                KeyValuePair<string, object?>[] scopeState =
                [
                    new("RequestId", initialRequestId),
                    new("TraceId", traceId),
                    new("Method", method),
                    new("Path", path),
                    new("ClientIp", clientIp),
                    new("S3Bucket", s3.Bucket),
                    new("S3Key", s3.Key),
                    new("S3Operation", s3.Operation)
                ];
                scope = logger.BeginScope(scopeState);
            }

            var startTimestamp = Stopwatch.GetTimestamp();
            try
            {
                await next();

                var elapsedMs = Math.Round(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, 3);
                var statusCode = context.Response.StatusCode;
                var requestId = ResolveRequestId(context);
                var level = statusCode >= StatusCodes.Status500InternalServerError
                    ? LogLevel.Error
                    : statusCode >= StatusCodes.Status400BadRequest
                        ? LogLevel.Warning
                        : LogLevel.Information;

                LogRequestCompleted(
                    logger,
                    level,
                    method,
                    path,
                    statusCode,
                    elapsedMs,
                    requestId,
                    traceId,
                    clientIp,
                    s3.Operation,
                    s3.Bucket,
                    s3.Key);
            }
            catch (Exception ex)
            {
                var elapsedMs = Math.Round(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, 3);
                var requestId = ResolveRequestId(context);
                var statusCode = context.Response.HasStarted
                    ? context.Response.StatusCode
                    : StatusCodes.Status500InternalServerError;

                LogRequestFailed(
                    logger,
                    ex,
                    method,
                    path,
                    elapsedMs,
                    requestId,
                    traceId,
                    clientIp,
                    statusCode,
                    s3.Operation,
                    s3.Bucket,
                    s3.Key);
                throw;
            }
            finally
            {
                scope?.Dispose();
            }
        });
    }

    private static LoggingOptions ReadLoggingOptions(IConfiguration configuration)
    {
        return configuration.GetSection("Means:Logging").Get<LoggingOptions>() ?? new LoggingOptions();
    }

    private static string ResolveTraceId(HttpContext context)
    {
        var activity = Activity.Current;
        if (activity is not null && activity.TraceId != default)
        {
            return activity.TraceId.ToString();
        }

        return string.IsNullOrWhiteSpace(context.TraceIdentifier) ? "-" : context.TraceIdentifier;
    }

    private static string ResolveRequestId(HttpContext context)
    {
        if (context.Response.Headers.TryGetValue("x-amz-request-id", out var amzRequestId))
        {
            var value = amzRequestId.ToString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        if (context.Request.Headers.TryGetValue("X-Request-ID", out var incomingRequestId))
        {
            var value = incomingRequestId.ToString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return string.IsNullOrWhiteSpace(context.TraceIdentifier) ? "-" : context.TraceIdentifier;
    }

    internal static S3RequestLogContext ResolveS3Context(HttpContext context, S3AddressingOptions addressing)
    {
        if (!IsS3Request(context, addressing))
        {
            return default;
        }

        try
        {
            var address = S3AddressResolver.Resolve(context.Request, addressing);
            var operation = ResolveS3Operation(context, address);
            return new S3RequestLogContext(address.BucketName, address.ObjectKey, operation);
        }
        catch (UriFormatException)
        {
            return new S3RequestLogContext(null, null, "InvalidS3Request");
        }
    }

    private static bool IsS3Request(HttpContext context, S3AddressingOptions addressing)
    {
        var path = context.Request.Path;
        if (path.StartsWithSegments("/api/console")
            || path.StartsWithSegments("/api/internal")
            || path.StartsWithSegments("/metrics"))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(addressing.AliasPrefix)
            && path.StartsWithSegments(addressing.AliasPrefix))
        {
            return true;
        }

        var host = context.Request.Host.Host;
        return string.Equals(host, addressing.ServiceHost, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(addressing.DomainSuffix)
                && host.EndsWith("." + addressing.DomainSuffix, StringComparison.OrdinalIgnoreCase));
    }

    private static string ResolveS3Operation(HttpContext context, S3Address address)
    {
        var method = context.Request.Method;
        var query = context.Request.Query;

        if (address.BucketName is null)
        {
            return HttpMethods.IsGet(method) ? "ListBuckets" : "S3Service" + method;
        }

        if (HttpMethods.IsOptions(method))
        {
            return "CorsPreflight";
        }

        if (address.ObjectKey is null)
        {
            if (query.ContainsKey("policy"))
            {
                return method switch
                {
                    "GET" => "GetBucketPolicy",
                    "PUT" => "PutBucketPolicy",
                    "DELETE" => "DeleteBucketPolicy",
                    _ => "BucketPolicy" + method
                };
            }

            if (query.ContainsKey("versioning"))
            {
                return HttpMethods.IsPut(method) ? "PutBucketVersioning" : "GetBucketVersioning";
            }

            if (query.ContainsKey("encryption"))
            {
                return method switch
                {
                    "GET" => "GetBucketEncryption",
                    "PUT" => "PutBucketEncryption",
                    "DELETE" => "DeleteBucketEncryption",
                    _ => "BucketEncryption" + method
                };
            }

            if (query.ContainsKey("replication"))
            {
                return method switch
                {
                    "GET" => "GetBucketReplication",
                    "PUT" => "PutBucketReplication",
                    "DELETE" => "DeleteBucketReplication",
                    _ => "BucketReplication" + method
                };
            }

            if (query.ContainsKey("object-lock"))
            {
                return HttpMethods.IsPut(method) ? "PutObjectLockConfiguration" : "GetObjectLockConfiguration";
            }

            if (query.ContainsKey("lifecycle"))
            {
                return method switch
                {
                    "GET" => "GetBucketLifecycle",
                    "PUT" => "PutBucketLifecycle",
                    "DELETE" => "DeleteBucketLifecycle",
                    _ => "BucketLifecycle" + method
                };
            }

            if (query.ContainsKey("cors"))
            {
                return method switch
                {
                    "GET" => "GetBucketCors",
                    "PUT" => "PutBucketCors",
                    "DELETE" => "DeleteBucketCors",
                    _ => "BucketCors" + method
                };
            }

            if (query.ContainsKey("notification"))
            {
                return HttpMethods.IsPut(method) ? "PutBucketNotification" : "GetBucketNotification";
            }

            if (query.ContainsKey("location"))
            {
                return "GetBucketLocation";
            }

            if (query.ContainsKey("acl"))
            {
                return "GetBucketAcl";
            }

            if (query.ContainsKey("uploads"))
            {
                return "ListMultipartUploads";
            }

            if (query.ContainsKey("versions"))
            {
                return "ListObjectVersions";
            }

            if (query.ContainsKey("delete") && HttpMethods.IsPost(method))
            {
                return "DeleteObjects";
            }

            if (HttpMethods.IsHead(method))
            {
                return "HeadBucket";
            }

            if (HttpMethods.IsPut(method))
            {
                return "CreateBucket";
            }

            if (HttpMethods.IsDelete(method))
            {
                return "DeleteBucket";
            }

            if (HttpMethods.IsGet(method))
            {
                return string.Equals(query["list-type"].ToString(), "2", StringComparison.Ordinal)
                    ? "ListObjectsV2"
                    : "ListObjects";
            }

            return "S3Bucket" + method;
        }

        if (query.ContainsKey("tagging"))
        {
            return method switch
            {
                "GET" => "GetObjectTagging",
                "PUT" => "PutObjectTagging",
                "DELETE" => "DeleteObjectTagging",
                _ => "ObjectTagging" + method
            };
        }

        if (query.ContainsKey("retention"))
        {
            return HttpMethods.IsPut(method) ? "PutObjectRetention" : "GetObjectRetention";
        }

        if (query.ContainsKey("legal-hold"))
        {
            return HttpMethods.IsPut(method) ? "PutObjectLegalHold" : "GetObjectLegalHold";
        }

        if (query.ContainsKey("uploads") && HttpMethods.IsPost(method))
        {
            return "CreateMultipartUpload";
        }

        if (query.ContainsKey("uploadId"))
        {
            if (HttpMethods.IsPut(method) && query.ContainsKey("partNumber"))
            {
                return context.Request.Headers.ContainsKey("x-amz-copy-source")
                    ? "UploadPartCopy"
                    : "UploadPart";
            }

            if (HttpMethods.IsPost(method))
            {
                return "CompleteMultipartUpload";
            }

            if (HttpMethods.IsDelete(method))
            {
                return "AbortMultipartUpload";
            }

            if (HttpMethods.IsGet(method))
            {
                return "ListParts";
            }
        }

        if (HttpMethods.IsGet(method))
        {
            return "GetObject";
        }

        if (HttpMethods.IsHead(method))
        {
            return "HeadObject";
        }

        if (HttpMethods.IsPut(method))
        {
            return context.Request.Headers.ContainsKey("x-amz-copy-source")
                ? "CopyObject"
                : "PutObject";
        }

        if (HttpMethods.IsDelete(method))
        {
            return "DeleteObject";
        }

        return "S3Object" + method;
    }

    [LoggerMessage(
        EventId = 1001,
        Message = "HTTP {Method} {Path} responded {StatusCode} in {ElapsedMs:0.###} ms (RequestId={RequestId}, TraceId={TraceId}, ClientIp={ClientIp}, S3Operation={S3Operation}, S3Bucket={S3Bucket}, S3Key={S3Key})")]
    private static partial void LogRequestCompleted(
        ILogger logger,
        LogLevel level,
        string method,
        string path,
        int statusCode,
        double elapsedMs,
        string requestId,
        string traceId,
        string clientIp,
        string? s3Operation,
        string? s3Bucket,
        string? s3Key);

    [LoggerMessage(
        EventId = 1002,
        Level = LogLevel.Error,
        Message = "HTTP {Method} {Path} failed with unhandled exception after {ElapsedMs:0.###} ms (RequestId={RequestId}, TraceId={TraceId}, ClientIp={ClientIp}, StatusCode={StatusCode}, S3Operation={S3Operation}, S3Bucket={S3Bucket}, S3Key={S3Key})")]
    private static partial void LogRequestFailed(
        ILogger logger,
        Exception exception,
        string method,
        string path,
        double elapsedMs,
        string requestId,
        string traceId,
        string clientIp,
        int statusCode,
        string? s3Operation,
        string? s3Bucket,
        string? s3Key);

    internal readonly record struct S3RequestLogContext(string? Bucket, string? Key, string? Operation);
}
