using System.Net;
using Means.Internal;

namespace Means;

/// <summary>
/// Common HTTP metadata returned by Means API response models.
/// </summary>
public interface IMeansResponse
{
    /// <summary>
    /// HTTP status code returned by the Means endpoint.
    /// </summary>
    HttpStatusCode StatusCode { get; }

    /// <summary>
    /// Request identifier returned by the Means endpoint, when available.
    /// </summary>
    string? RequestId { get; }

    /// <summary>
    /// HTTP response header carrying the S3/Means request identifier.
    /// </summary>
    public static string RequestIdHeaderName => "x-amz-request-id";

    internal static T PopulateHttpMetadata<T>(T responseModel, HttpResponseMessage response)
        where T : IMeansResponseMetadata
    {
        responseModel.StatusCode = response.StatusCode;
        responseModel.RequestId ??= response[RequestIdHeaderName];
        return responseModel;
    }
}

internal interface IMeansResponseMetadata : IMeansResponse
{
    new HttpStatusCode StatusCode { get; set; }

    new string? RequestId { get; set; }
}
