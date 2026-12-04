using System.Globalization;
using System.Xml.Linq;

namespace Means.Internal;

internal static class S3XmlParser
{
    internal static IReadOnlyList<BucketSummary> ParseBuckets(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return [];
        }

        var document = XDocument.Parse(xml);
        return document.Descendants()
            .Where(element => element.Name.LocalName == "Bucket")
            .Select(bucket => new BucketSummary(
                bucket["Name"]?.Value ?? "",
                ParseDate(bucket["CreationDate"]?.Value)))
            .Where(bucket => bucket.Name.Length > 0)
            .ToArray();
    }

    internal static ListObjectsResult ParseObjects(string xml)
    {
        var document = XDocument.Parse(xml);
        var root = document.Root ?? throw new InvalidOperationException("ListObjects response did not contain a root element.");

        var result = new ListObjectsResult
        {
            BucketName = root["Name"]?.Value ?? "",
            Prefix = EmptyToNull(root["Prefix"]?.Value),
            Delimiter = EmptyToNull(root["Delimiter"]?.Value),
            KeyCount = ParseInt(root["KeyCount"]?.Value) ?? 0,
            MaxKeys = ParseInt(root["MaxKeys"]?.Value),
            IsTruncated = string.Equals(root["IsTruncated"]?.Value, "true", StringComparison.OrdinalIgnoreCase),
            NextContinuationToken = EmptyToNull(root["NextContinuationToken"]?.Value)
        };

        foreach (var element in root.Elements().Where(element => element.Name.LocalName == "Contents"))
        {
            result.Objects.Add(new ObjectSummary
            {
                Key = element["Key"]?.Value ?? "",
                ETag = NormalizeETag(element["ETag"]?.Value),
                Size = ParseLong(element["Size"]?.Value) ?? 0,
                LastModified = ParseDate(element["LastModified"]?.Value),
                StorageClass = EmptyToNull(element["StorageClass"]?.Value),
                ContentType = EmptyToNull(element["ContentType"]?.Value)
            });
        }

        foreach (var element in root.Elements().Where(element => element.Name.LocalName == "CommonPrefixes"))
        {
            var prefix = element["Prefix"]?.Value;
            if (!string.IsNullOrEmpty(prefix))
            {
                result.CommonPrefixes.Add(prefix);
            }
        }

        return result;
    }

    internal static BucketVersioningResult ParseBucketVersioning(string xml, string bucketName)
    {
        var document = XDocument.Parse(xml);
        var root = document.Root ?? throw new InvalidOperationException("Versioning response did not contain a root element.");
        return new BucketVersioningResult
        {
            BucketName = bucketName,
            Status = EmptyToNull(root["Status"]?.Value) ?? "Off"
        };
    }

    internal static ListObjectVersionsResult ParseObjectVersions(string xml, string fallbackBucket)
    {
        var document = XDocument.Parse(xml);
        var root = document.Root ?? throw new InvalidOperationException("ListObjectVersions response did not contain a root element.");
        var result = new ListObjectVersionsResult
        {
            BucketName = root["Name"]?.Value ?? fallbackBucket,
            Prefix = EmptyToNull(root["Prefix"]?.Value),
            Delimiter = EmptyToNull(root["Delimiter"]?.Value),
            IsTruncated = string.Equals(root["IsTruncated"]?.Value, "true", StringComparison.OrdinalIgnoreCase),
            NextKeyMarker = EmptyToNull(root["NextKeyMarker"]?.Value),
            NextVersionIdMarker = EmptyToNull(root["NextVersionIdMarker"]?.Value)
        };

        foreach (var element in root.Elements().Where(element => element.Name.LocalName is "Version" or "DeleteMarker"))
        {
            result.Versions.Add(new ObjectVersionSummary
            {
                Key = element["Key"]?.Value ?? "",
                VersionId = element["VersionId"]?.Value ?? "",
                IsLatest = string.Equals(element["IsLatest"]?.Value, "true", StringComparison.OrdinalIgnoreCase),
                IsDeleteMarker = element.Name.LocalName == "DeleteMarker",
                ETag = NormalizeETag(element["ETag"]?.Value),
                Size = ParseLong(element["Size"]?.Value) ?? 0,
                LastModified = ParseDate(element["LastModified"]?.Value)
            });
        }

        foreach (var element in root.Elements().Where(element => element.Name.LocalName == "CommonPrefixes"))
        {
            var prefix = element["Prefix"]?.Value;
            if (!string.IsNullOrEmpty(prefix))
            {
                result.CommonPrefixes.Add(prefix);
            }
        }

        return result;
    }

    internal static BucketLifecycleConfiguration ParseBucketLifecycle(string xml)
    {
        var document = XDocument.Parse(xml);
        var root = document.Root ?? throw new InvalidOperationException("Lifecycle response did not contain a root element.");
        var configuration = new BucketLifecycleConfiguration();
        foreach (var element in root.Elements().Where(element => element.Name.LocalName == "Rule"))
        {
            configuration.Rules.Add(new LifecycleRule
            {
                Id = element["ID"]?.Value ?? "",
                Status = element["Status"]?.Value ?? "Disabled",
                Prefix = element["Prefix"]?.Value
                    ?? element["Filter"]?["Prefix"]?.Value
                    ?? "",
                ExpirationDays = ParseInt(element["Expiration"]?["Days"]?.Value),
                NoncurrentVersionExpirationDays = ParseInt(element["NoncurrentVersionExpiration"]?["NoncurrentDays"]?.Value),
                AbortIncompleteMultipartUploadDays = ParseInt(element["AbortIncompleteMultipartUpload"]?["DaysAfterInitiation"]?.Value)
            });
        }

        return configuration;
    }

    internal static Dictionary<string, string> ParseObjectTagging(string xml)
    {
        var document = XDocument.Parse(xml);
        var root = document.Root ?? throw new InvalidOperationException("Tagging response did not contain a root element.");
        Dictionary<string, string> tags = [with(StringComparer.Ordinal)];
        foreach (var element in root.Descendants().Where(element => element.Name.LocalName == "Tag"))
        {
            var key = element["Key"]?.Value;
            if (!string.IsNullOrEmpty(key))
            {
                tags[key] = element["Value"]?.Value ?? "";
            }
        }

        return tags;
    }

    internal static CopyObjectResult ParseCopyObject(string xml)
    {
        var document = XDocument.Parse(xml);
        var root = document.Root ?? throw new InvalidOperationException("CopyObject response did not contain a root element.");

        return new CopyObjectResult
        {
            ETag = NormalizeETag(root["ETag"]?.Value),
            LastModified = ParseDate(root["LastModified"]?.Value)
        };
    }

    internal static CopyPartResult ParseCopyPart(string xml)
    {
        var document = XDocument.Parse(xml);
        var root = document.Root ?? throw new InvalidOperationException("CopyPart response did not contain a root element.");

        return new CopyPartResult
        {
            ETag = NormalizeETag(root["ETag"]?.Value),
            LastModified = ParseDate(root["LastModified"]?.Value)
        };
    }

    internal static MultipartUploadResult ParseInitiateMultipartUpload(string xml)
    {
        var document = XDocument.Parse(xml);
        var root = document.Root ?? throw new InvalidOperationException("InitiateMultipartUpload response did not contain a root element.");

        return new MultipartUploadResult
        {
            BucketName = root["Bucket"]?.Value ?? "",
            Key = root["Key"]?.Value ?? "",
            UploadId = root["UploadId"]?.Value ?? ""
        };
    }

    internal static CompleteMultipartUploadResult ParseCompleteMultipartUpload(string xml)
    {
        var document = XDocument.Parse(xml);
        var root = document.Root ?? throw new InvalidOperationException("CompleteMultipartUpload response did not contain a root element.");

        return new CompleteMultipartUploadResult
        {
            BucketName = root["Bucket"]?.Value ?? "",
            Key = root["Key"]?.Value ?? "",
            Location = EmptyToNull(root["Location"]?.Value),
            ETag = NormalizeETag(root["ETag"]?.Value)
        };
    }

    internal static ListPartsResult ParseParts(string xml)
    {
        var document = XDocument.Parse(xml);
        var root = document.Root ?? throw new InvalidOperationException("ListParts response did not contain a root element.");
        var result = new ListPartsResult
        {
            BucketName = root["Bucket"]?.Value ?? "",
            Key = root["Key"]?.Value ?? "",
            UploadId = root["UploadId"]?.Value ?? "",
            Initiated = ParseDate(root["Initiated"]?.Value),
            PartNumberMarker = ParseInt(root["PartNumberMarker"]?.Value) ?? 0,
            NextPartNumberMarker = ParseInt(root["NextPartNumberMarker"]?.Value) ?? 0,
            MaxParts = ParseInt(root["MaxParts"]?.Value) ?? 0,
            IsTruncated = string.Equals(root["IsTruncated"]?.Value, "true", StringComparison.OrdinalIgnoreCase)
        };

        foreach (var element in root.Elements().Where(element => element.Name.LocalName == "Part"))
        {
            result.Parts.Add(new MultipartPartSummary
            {
                PartNumber = ParseInt(element["PartNumber"]?.Value) ?? 0,
                ETag = NormalizeETag(element["ETag"]?.Value),
                Size = ParseLong(element["Size"]?.Value) ?? 0,
                LastModified = ParseDate(element["LastModified"]?.Value)
            });
        }

        return result;
    }

    internal static ListMultipartUploadsResult ParseMultipartUploads(string xml)
    {
        var document = XDocument.Parse(xml);
        var root = document.Root ?? throw new InvalidOperationException("ListMultipartUploads response did not contain a root element.");
        var result = new ListMultipartUploadsResult
        {
            BucketName = root["Bucket"]?.Value ?? "",
            Prefix = EmptyToNull(root["Prefix"]?.Value),
            Delimiter = EmptyToNull(root["Delimiter"]?.Value),
            KeyMarker = EmptyToNull(root["KeyMarker"]?.Value),
            UploadIdMarker = EmptyToNull(root["UploadIdMarker"]?.Value),
            MaxUploads = ParseInt(root["MaxUploads"]?.Value) ?? 0,
            IsTruncated = string.Equals(root["IsTruncated"]?.Value, "true", StringComparison.OrdinalIgnoreCase),
            NextKeyMarker = EmptyToNull(root["NextKeyMarker"]?.Value),
            NextUploadIdMarker = EmptyToNull(root["NextUploadIdMarker"]?.Value)
        };

        foreach (var element in root.Elements().Where(element => element.Name.LocalName == "Upload"))
        {
            result.Uploads.Add(new MultipartUploadSummary
            {
                Key = element["Key"]?.Value ?? "",
                UploadId = element["UploadId"]?.Value ?? "",
                Initiated = ParseDate(element["Initiated"]?.Value)
            });
        }

        foreach (var element in root.Elements().Where(element => element.Name.LocalName == "CommonPrefixes"))
        {
            var prefix = element["Prefix"]?.Value;
            if (!string.IsNullOrEmpty(prefix))
            {
                result.CommonPrefixes.Add(prefix);
            }
        }

        return result;
    }

    internal static ObjectLockConfiguration ParseObjectLockConfiguration(string xml)
    {
        var document = XDocument.Parse(xml);
        var root = document.Root ?? throw new InvalidOperationException("ObjectLockConfiguration response did not contain a root element.");
        var configuration = new ObjectLockConfiguration
        {
            ObjectLockEnabled = EmptyToNull(root["ObjectLockEnabled"]?.Value) ?? "Enabled"
        };

        var retentionElement = root["Rule"]?["DefaultRetention"];
        if (retentionElement is not null)
        {
            configuration.Rule = new ObjectLockRule
            {
                DefaultRetention = new ObjectLockDefaultRetention
                {
                    Mode = EmptyToNull(retentionElement["Mode"]?.Value) ?? "GOVERNANCE",
                    Days = ParseInt(retentionElement["Days"]?.Value),
                    Years = ParseInt(retentionElement["Years"]?.Value)
                }
            };
        }

        return configuration;
    }

    internal static ObjectRetentionResult ParseObjectRetention(string xml, string bucketName, string key, string? versionId)
    {
        var document = XDocument.Parse(xml);
        var root = document.Root ?? throw new InvalidOperationException("Retention response did not contain a root element.");
        return new ObjectRetentionResult
        {
            BucketName = bucketName,
            Key = key,
            VersionId = versionId,
            Mode = EmptyToNull(root["Mode"]?.Value),
            RetainUntilDate = ParseDate(root["RetainUntilDate"]?.Value)
        };
    }

    internal static ObjectLegalHoldResult ParseObjectLegalHold(string xml, string bucketName, string key, string? versionId)
    {
        var document = XDocument.Parse(xml);
        var root = document.Root ?? throw new InvalidOperationException("LegalHold response did not contain a root element.");
        return new ObjectLegalHoldResult
        {
            BucketName = bucketName,
            Key = key,
            VersionId = versionId,
            Status = EmptyToNull(root["Status"]?.Value) ?? "OFF"
        };
    }

    internal static AssumeRoleResult ParseAssumeRole(string xml)
    {
        var document = XDocument.Parse(xml);
        var root = document.Root ?? throw new InvalidOperationException("AssumeRole response did not contain a root element.");
        var resultElement = root["AssumeRoleResult"] ?? root;
        var credentialsElement = resultElement["Credentials"];
        var userElement = resultElement["AssumedRoleUser"];
        var metadataElement = root["ResponseMetadata"];

        return new AssumeRoleResult
        {
            Credentials = ParseStsCredentials(credentialsElement),
            AssumedRoleUser = new AssumedRoleUser
            {
                AssumedRoleId = userElement?["AssumedRoleId"]?.Value ?? "",
                Arn = userElement?["Arn"]?.Value ?? ""
            },
            RequestId = EmptyToNull(metadataElement?["RequestId"]?.Value)
        };
    }

    internal static GetSessionTokenResult ParseGetSessionToken(string xml)
    {
        var document = XDocument.Parse(xml);
        var root = document.Root ?? throw new InvalidOperationException("GetSessionToken response did not contain a root element.");
        var resultElement = root["GetSessionTokenResult"] ?? root;
        var credentialsElement = resultElement["Credentials"];
        var metadataElement = root["ResponseMetadata"];

        return new GetSessionTokenResult
        {
            Credentials = ParseStsCredentials(credentialsElement),
            RequestId = EmptyToNull(metadataElement?["RequestId"]?.Value)
        };
    }

    private static StsCredentials ParseStsCredentials(XElement? element)
    {
        if (element is null)
        {
            return new StsCredentials();
        }

        return new StsCredentials
        {
            AccessKeyId = element["AccessKeyId"]?.Value ?? "",
            SecretAccessKey = element["SecretAccessKey"]?.Value ?? "",
            SessionToken = element["SessionToken"]?.Value ?? "",
            Expiration = ParseDate(element["Expiration"]?.Value)
        };
    }

    internal static string? NormalizeETag(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"'
            ? value.Substring(1, value.Length - 2)
            : value;
    }

    internal static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string? EmptyToNull(string? value)
    {
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static int? ParseInt(string? value)
    {
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
            ? result
            : null;
    }

    private static long? ParseLong(string? value)
    {
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
            ? result
            : null;
    }
}
