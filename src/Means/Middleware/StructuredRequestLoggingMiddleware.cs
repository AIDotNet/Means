using System.Diagnostics;
using Means.Configuration;
using Means.Endpoints.S3;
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
        var loggingOptions = app.ApplicationServices.GetService<IOptions<LoggingOptions>>()?.Value ?? new LoggingOptions();
        if (!loggingOptions.LogRequests)
        {
            return app;
        }

        var logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategoryName);
        var addressing = app.ApplicationServices.GetService<IOptions<S3AddressingOptions>>()?.Value ?? new S3AddressingOptions();

        return app.Use(async (context, next) =>
        {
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
            var resolved = context.ResolveS3Request(addressing);
            var operation = resolved.Operation.ToLogOperationName(context.Request.Method);
            return new S3RequestLogContext(resolved.Address.BucketName, resolved.Address.ObjectKey, operation);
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
