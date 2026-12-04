using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using Means.Internal;

namespace Means;

/// <summary>
/// S3-style XML error returned by Means.
/// </summary>
public sealed class MeansError : Exception
{
    public MeansError(
        string code,
        string message,
        HttpStatusCode statusCode,
        string? requestId = null,
        string? resource = null,
        string? hostId = null,
        string? responseBody = null)
        : base(message)
    {
        Code = code;
        StatusCode = statusCode;
        RequestId = requestId;
        Resource = resource;
        HostId = hostId;
        ResponseBody = responseBody;
    }

    public string Code { get; }

    public HttpStatusCode StatusCode { get; }

    public string? RequestId { get; }

    public string? Resource { get; }

    public string? HostId { get; }

    public string? ResponseBody { get; }

    public override string ToString()
    {
        return $"{Code}: {Message} (HTTP {(int)StatusCode})";
    }

    internal static async Task<MeansError> FromResponseAsync(HttpResponseMessage response)
    {
        var body = response.Content is null
            ? null
            : await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        var requestId = response[IMeansResponse.RequestIdHeaderName];
        var hostId = response["x-amz-id-2"];
        var code = response.StatusCode.ToString();
        var message = response.ReasonPhrase ?? $"HTTP {(int)response.StatusCode}";
        string? resource = null;

        if (!string.IsNullOrWhiteSpace(body))
        {
            var trimmed = body.TrimStart();
            if (trimmed.StartsWith("<", StringComparison.Ordinal))
            {
                try
                {
                    var document = XDocument.Parse(body);
                    var root = document.Root;
                    if (root is not null && string.Equals(root.Name.LocalName, "Error", StringComparison.OrdinalIgnoreCase))
                    {
                        code = root["Code"]?.Value ?? code;
                        message = root["Message"]?.Value ?? message;
                        requestId = root["RequestId"]?.Value ?? requestId;
                        hostId = root["HostId"]?.Value ?? hostId;
                        resource = root["Resource"]?.Value;
                    }
                    else if (root is not null && string.Equals(root.Name.LocalName, "ErrorResponse", StringComparison.OrdinalIgnoreCase))
                    {
                        var errorElement = root["Error"];
                        if (errorElement is not null)
                        {
                            code = errorElement["Code"]?.Value ?? code;
                            message = errorElement["Message"]?.Value ?? message;
                            resource = errorElement["Resource"]?.Value;
                        }

                        requestId = root["RequestId"]?.Value ?? requestId;
                    }
                }
                catch (Exception)
                {
                    message = body;
                }
            }
            else if (trimmed.StartsWith("{", StringComparison.Ordinal))
            {
                try
                {
                    using var json = JsonDocument.Parse(body);
                    var root = json.RootElement;
                    code = NonWhiteSpace(root["code"]) ?? NonWhiteSpace(root["error"]) ?? code;
                    message = NonWhiteSpace(root["message"]) ?? NonWhiteSpace(root["error"]) ?? message;
                    requestId = NonWhiteSpace(root["requestId"]) ?? requestId;
                    resource = NonWhiteSpace(root["resource"]);
                }
                catch (Exception)
                {
                    message = body;
                }
            }
            else
            {
                message = body;
            }
        }

        return new MeansError(code, message, response.StatusCode, requestId, resource, hostId, body);

        static string? NonWhiteSpace(JsonElement? element) =>
            element is { ValueKind: JsonValueKind.String } value
            && value.GetString() is { } text
            && !string.IsNullOrWhiteSpace(text)
                ? text
                : null;
    }
}
