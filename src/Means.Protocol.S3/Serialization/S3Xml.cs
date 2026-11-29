using System.Globalization;
using System.Text;
using Means.Core;

namespace Means.Protocol.S3;

/// <summary>
/// Minimal XML serializer for the S3-compatible data plane.
/// Kept hand-written so Native AOT does not need to carry LINQ-to-XML.
/// </summary>
public static class S3Xml
{
    private const string S3Namespace = "http://s3.amazonaws.com/doc/2006-03-01/";

    public static string ListBuckets(IReadOnlyList<BucketInfo> buckets)
    {
        var xml = BeginS3("ListAllMyBucketsResult");
        Open(xml, "Buckets");
        foreach (var bucket in buckets)
        {
            Open(xml, "Bucket");
            Element(xml, "Name", bucket.Name);
            Element(xml, "CreationDate", FormatDate(bucket.CreatedAt));
            Close(xml, "Bucket");
        }

        Close(xml, "Buckets");
        Close(xml, "ListAllMyBucketsResult");
        return xml.ToString();
    }

    public static string ListObjectsV2(
        ListObjectsResult result,
        string? continuationToken = null,
        string? startAfter = null,
        string? encodingType = null)
    {
        var encode = KeyEncoder(encodingType);
        var xml = BeginS3("ListBucketResult");
        Element(xml, "Name", result.BucketName);
        Element(xml, "Prefix", encode(result.Prefix));
        Element(xml, "KeyCount", result.KeyCount);
        Element(xml, "MaxKeys", result.MaxKeys);
        Element(xml, "Delimiter", encode(result.Delimiter));
        Element(xml, "IsTruncated", result.IsTruncated);
        if (!string.IsNullOrEmpty(continuationToken))
        {
            Element(xml, "ContinuationToken", continuationToken);
        }

        if (result.NextContinuationToken is not null)
        {
            Element(xml, "NextContinuationToken", result.NextContinuationToken);
        }

        if (!string.IsNullOrEmpty(startAfter))
        {
            Element(xml, "StartAfter", encode(startAfter));
        }

        AppendEncodingType(xml, encodingType);
        AppendContents(xml, result.Objects, encode);
        AppendCommonPrefixes(xml, result.CommonPrefixes, encode);
        Close(xml, "ListBucketResult");
        return xml.ToString();
    }

    /// <summary>
    /// Renders the original (v1) ListObjects response. Clients such as s3fs and older SDKs issue
    /// <c>GET /{bucket}</c> without <c>list-type=2</c> and paginate with <c>marker</c>/<c>NextMarker</c>.
    /// </summary>
    public static string ListObjects(ListObjectsResult result, string? marker, string? encodingType = null)
    {
        var encode = KeyEncoder(encodingType);
        var xml = BeginS3("ListBucketResult");
        Element(xml, "Name", result.BucketName);
        Element(xml, "Prefix", encode(result.Prefix));
        Element(xml, "Marker", encode(marker));
        if (result.IsTruncated && result.NextMarker is not null)
        {
            Element(xml, "NextMarker", encode(result.NextMarker));
        }

        Element(xml, "MaxKeys", result.MaxKeys);
        Element(xml, "Delimiter", encode(result.Delimiter));
        Element(xml, "IsTruncated", result.IsTruncated);
        AppendEncodingType(xml, encodingType);
        AppendContents(xml, result.Objects, encode);
        AppendCommonPrefixes(xml, result.CommonPrefixes, encode);
        Close(xml, "ListBucketResult");
        return xml.ToString();
    }

    public static string BucketLocation(string region)
    {
        var xml = BeginS3("LocationConstraint");
        // AWS reports us-east-1 as an empty constraint; clients treat both forms as us-east-1.
        AppendEscaped(xml, string.Equals(region, "us-east-1", StringComparison.Ordinal) ? "" : region);
        Close(xml, "LocationConstraint");
        return xml.ToString();
    }

    public static string AccessControlPolicy(S3AccessControlPolicy acl)
    {
        var xml = BeginS3("AccessControlPolicy");
        Open(xml, "Owner");
        Element(xml, "ID", acl.OwnerId);
        Element(xml, "DisplayName", acl.OwnerDisplayName);
        Close(xml, "Owner");
        Open(xml, "AccessControlList");
        AppendGrant(xml, "FULL_CONTROL", grant =>
        {
            Element(grant, "ID", acl.OwnerId);
            Element(grant, "DisplayName", acl.OwnerDisplayName);
        }, "CanonicalUser");
        if (acl.PublicRead)
        {
            AppendGrant(xml, "READ", grant =>
                Element(grant, "URI", "http://acs.amazonaws.com/groups/global/AllUsers"), "Group");
        }

        Close(xml, "AccessControlList");
        Close(xml, "AccessControlPolicy");
        return xml.ToString();
    }

    public static string DeleteResult(BatchDeleteResult result, bool quiet)
    {
        var xml = BeginS3("DeleteResult");
        if (!quiet)
        {
            foreach (var deleted in result.Deleted)
            {
                Open(xml, "Deleted");
                Element(xml, "Key", deleted.Key);
                if (!string.IsNullOrEmpty(deleted.VersionId))
                {
                    Element(xml, deleted.DeleteMarker ? "DeleteMarkerVersionId" : "VersionId", deleted.VersionId);
                }

                if (deleted.DeleteMarker)
                {
                    Element(xml, "DeleteMarker", true);
                }

                Close(xml, "Deleted");
            }
        }

        foreach (var error in result.Errors)
        {
            Open(xml, "Error");
            Element(xml, "Key", error.Key);
            if (!string.IsNullOrEmpty(error.VersionId))
            {
                Element(xml, "VersionId", error.VersionId);
            }

            Element(xml, "Code", error.Code);
            Element(xml, "Message", error.Message);
            Close(xml, "Error");
        }

        Close(xml, "DeleteResult");
        return xml.ToString();
    }

    public static string CopyObjectResult(ObjectInfo info)
    {
        var xml = BeginS3("CopyObjectResult");
        Element(xml, "LastModified", FormatDate(info.LastModified));
        Element(xml, "ETag", QuoteEtag(info.ETag));
        Close(xml, "CopyObjectResult");
        return xml.ToString();
    }

    public static string CopyPartResult(MultipartPartInfo part)
    {
        var xml = BeginS3("CopyPartResult");
        Element(xml, "LastModified", FormatDate(part.LastModified));
        Element(xml, "ETag", QuoteEtag(part.ETag));
        Close(xml, "CopyPartResult");
        return xml.ToString();
    }

    public static string BucketVersioning(BucketVersioningInfo info)
    {
        var xml = BeginS3("VersioningConfiguration");
        if (!string.Equals(info.Status, BucketVersioningStatuses.Off, StringComparison.Ordinal))
        {
            Element(xml, "Status", info.Status);
        }

        Close(xml, "VersioningConfiguration");
        return xml.ToString();
    }

    public static string ObjectLockConfiguration(ObjectLockConfiguration configuration)
    {
        var xml = BeginS3("ObjectLockConfiguration");
        Element(xml, "ObjectLockEnabled", configuration.ObjectLockEnabled);
        if (configuration.DefaultRetention is ObjectLockDefaultRetention defaultRetention)
        {
            Open(xml, "Rule");
            Open(xml, "DefaultRetention");
            Element(xml, "Mode", defaultRetention.Mode);
            if (defaultRetention.Days is int days)
            {
                Element(xml, "Days", days);
            }
            else if (defaultRetention.Years is int years)
            {
                Element(xml, "Years", years);
            }

            Close(xml, "DefaultRetention");
            Close(xml, "Rule");
        }

        Close(xml, "ObjectLockConfiguration");
        return xml.ToString();
    }

    public static string ObjectRetention(ObjectRetention retention)
    {
        var xml = BeginS3("Retention");
        Element(xml, "Mode", retention.Mode);
        Element(xml, "RetainUntilDate", FormatDate(retention.RetainUntilDate));
        Close(xml, "Retention");
        return xml.ToString();
    }

    public static string ObjectLegalHold(ObjectLegalHold legalHold)
    {
        var xml = BeginS3("LegalHold");
        Element(xml, "Status", legalHold.Status);
        Close(xml, "LegalHold");
        return xml.ToString();
    }

    public static ObjectLockConfiguration ParseObjectLockConfiguration(string xml)
    {
        var root = ReadRootContent(xml, "ObjectLockConfiguration", "Malformed ObjectLockConfiguration XML.");
        var enabled = FirstElementValue(root, "ObjectLockEnabled");
        if (!string.Equals(enabled, ObjectLockEnabledValues.Enabled, StringComparison.Ordinal))
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "ObjectLockEnabled must be 'Enabled'.", 400);
        }

        var ruleContent = FirstElementContent(root, "Rule");
        if (ruleContent is null)
        {
            return new ObjectLockConfiguration(ObjectLockEnabledValues.Enabled);
        }

        var defaultRetentionContent = FirstElementContent(ruleContent, "DefaultRetention");
        if (defaultRetentionContent is null)
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "ObjectLockConfiguration Rule requires DefaultRetention.", 400);
        }

        var mode = NormalizeRetentionMode(FirstElementValue(defaultRetentionContent, "Mode"));
        var daysText = FirstElementValue(defaultRetentionContent, "Days");
        var yearsText = FirstElementValue(defaultRetentionContent, "Years");
        if (!string.IsNullOrWhiteSpace(daysText) && !string.IsNullOrWhiteSpace(yearsText))
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "DefaultRetention cannot specify both Days and Years.", 400);
        }

        if (string.IsNullOrWhiteSpace(daysText) && string.IsNullOrWhiteSpace(yearsText))
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "DefaultRetention must specify Days or Years.", 400);
        }

        int? days = null;
        int? years = null;
        if (!string.IsNullOrWhiteSpace(daysText))
        {
            if (!int.TryParse(daysText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedDays) || parsedDays <= 0)
            {
                throw new MeansException(MeansErrorCodes.InvalidRetentionPeriod, "DefaultRetention Days must be a positive integer.", 400);
            }

            days = parsedDays;
        }
        else
        {
            if (!int.TryParse(yearsText!.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedYears) || parsedYears <= 0)
            {
                throw new MeansException(MeansErrorCodes.InvalidRetentionPeriod, "DefaultRetention Years must be a positive integer.", 400);
            }

            years = parsedYears;
        }

        return new ObjectLockConfiguration(
            ObjectLockEnabledValues.Enabled,
            new ObjectLockDefaultRetention(mode, days, years));
    }

    public static ObjectRetention ParseObjectRetention(string xml)
    {
        var root = ReadRootContent(xml, "Retention", "Malformed Retention XML.");
        var mode = NormalizeRetentionMode(FirstElementValue(root, "Mode"));
        var retainUntilText = FirstElementValue(root, "RetainUntilDate");
        if (string.IsNullOrWhiteSpace(retainUntilText)
            || !DateTimeOffset.TryParse(
                retainUntilText.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var retainUntilDate))
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "Retention requires a valid ISO-8601 RetainUntilDate.", 400);
        }

        return new ObjectRetention(mode, retainUntilDate.ToUniversalTime());
    }

    public static ObjectLegalHold ParseObjectLegalHold(string xml)
    {
        var root = ReadRootContent(xml, "LegalHold", "Malformed LegalHold XML.");
        var status = FirstElementValue(root, "Status")?.Trim();
        if (string.Equals(status, ObjectLegalHoldStatuses.On, StringComparison.Ordinal))
        {
            return new ObjectLegalHold(ObjectLegalHoldStatuses.On);
        }

        if (string.Equals(status, ObjectLegalHoldStatuses.Off, StringComparison.Ordinal))
        {
            return new ObjectLegalHold(ObjectLegalHoldStatuses.Off);
        }

        throw new MeansException(MeansErrorCodes.MalformedXML, "LegalHold Status must be 'ON' or 'OFF'.", 400);
    }

    public static string ObjectTagging(ObjectTagSet tagSet)
    {
        var xml = BeginS3("Tagging");
        Open(xml, "TagSet");
        foreach (var tag in tagSet.Tags)
        {
            Open(xml, "Tag");
            Element(xml, "Key", tag.Key);
            Element(xml, "Value", tag.Value);
            Close(xml, "Tag");
        }

        Close(xml, "TagSet");
        Close(xml, "Tagging");
        return xml.ToString();
    }

    public static string BucketLifecycle(BucketLifecycleConfiguration configuration)
    {
        var xml = BeginS3("LifecycleConfiguration");
        foreach (var rule in configuration.Rules)
        {
            Open(xml, "Rule");
            Element(xml, "ID", rule.Id);
            Element(xml, "Status", rule.Status);
            Open(xml, "Filter");
            Element(xml, "Prefix", rule.Prefix);
            Close(xml, "Filter");
            if (rule.ExpirationDays is int expirationDays)
            {
                Open(xml, "Expiration");
                Element(xml, "Days", expirationDays);
                Close(xml, "Expiration");
            }

            if (rule.NoncurrentVersionExpirationDays is int noncurrentDays)
            {
                Open(xml, "NoncurrentVersionExpiration");
                Element(xml, "NoncurrentDays", noncurrentDays);
                Close(xml, "NoncurrentVersionExpiration");
            }

            if (rule.AbortIncompleteMultipartUploadDays is int abortDays)
            {
                Open(xml, "AbortIncompleteMultipartUpload");
                Element(xml, "DaysAfterInitiation", abortDays);
                Close(xml, "AbortIncompleteMultipartUpload");
            }

            Close(xml, "Rule");
        }

        Close(xml, "LifecycleConfiguration");
        return xml.ToString();
    }

    public static string BucketEncryption(BucketEncryptionConfiguration configuration)
    {
        var xml = BeginS3("ServerSideEncryptionConfiguration");
        Open(xml, "Rule");
        Open(xml, "ApplyServerSideEncryptionByDefault");
        Element(xml, "SSEAlgorithm", configuration.SseAlgorithm);
        if (!string.IsNullOrWhiteSpace(configuration.KmsMasterKeyId))
        {
            Element(xml, "KMSMasterKeyID", configuration.KmsMasterKeyId);
        }

        Close(xml, "ApplyServerSideEncryptionByDefault");
        Element(xml, "BucketKeyEnabled", configuration.BucketKeyEnabled);
        Close(xml, "Rule");
        Close(xml, "ServerSideEncryptionConfiguration");
        return xml.ToString();
    }

    public static BucketEncryptionConfiguration ParseBucketEncryption(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "Malformed ServerSideEncryptionConfiguration XML.", 400);
        }

        if (!TryReadNextElement(xml, 0, out var rootName, out var rootContent, out _)
            || !string.Equals(rootName, "ServerSideEncryptionConfiguration", StringComparison.Ordinal))
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "Malformed ServerSideEncryptionConfiguration XML.", 400);
        }

        var rule = FindFirstElementContent(rootContent, "Rule");
        if (rule is null)
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "ServerSideEncryptionConfiguration requires a Rule element.", 400);
        }

        var applyDefault = FindFirstElementContent(rule, "ApplyServerSideEncryptionByDefault");
        if (applyDefault is null)
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "Rule requires an ApplyServerSideEncryptionByDefault element.", 400);
        }

        var rawAlgorithm = FindFirstElementValue(applyDefault, "SSEAlgorithm")?.Trim();
        if (string.IsNullOrWhiteSpace(rawAlgorithm))
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "ApplyServerSideEncryptionByDefault requires an SSEAlgorithm element.", 400);
        }

        var algorithm = ServerSideEncryptionAlgorithms.Normalize(rawAlgorithm);
        var kmsMasterKeyId = FindFirstElementValue(applyDefault, "KMSMasterKeyID")?.Trim();
        if (string.IsNullOrWhiteSpace(kmsMasterKeyId))
        {
            kmsMasterKeyId = null;
        }

        ServerSideEncryptionAlgorithms.Validate(algorithm, kmsMasterKeyId);

        var bucketKeyEnabled = false;
        var rawBucketKeyEnabled = FindFirstElementValue(rule, "BucketKeyEnabled")?.Trim();
        if (!string.IsNullOrWhiteSpace(rawBucketKeyEnabled))
        {
            if (!bool.TryParse(rawBucketKeyEnabled, out bucketKeyEnabled))
            {
                throw new MeansException(MeansErrorCodes.MalformedXML, "BucketKeyEnabled must be 'true' or 'false'.", 400);
            }
        }

        return new BucketEncryptionConfiguration(algorithm, kmsMasterKeyId, bucketKeyEnabled);
    }

    public static string InitiateMultipartUploadResult(MultipartUploadInfo upload)
    {
        var xml = BeginS3("InitiateMultipartUploadResult");
        Element(xml, "Bucket", upload.BucketName);
        Element(xml, "Key", upload.Key);
        Element(xml, "UploadId", upload.UploadId);
        Close(xml, "InitiateMultipartUploadResult");
        return xml.ToString();
    }

    public static string CompleteMultipartUploadResult(ObjectInfo info)
    {
        var xml = BeginS3("CompleteMultipartUploadResult");
        Element(xml, "Location", "/" + info.BucketName + "/" + info.Key);
        Element(xml, "Bucket", info.BucketName);
        Element(xml, "Key", info.Key);
        Element(xml, "ETag", QuoteEtag(info.ETag));
        Close(xml, "CompleteMultipartUploadResult");
        return xml.ToString();
    }

    public static string ListParts(ListPartsResult result)
    {
        var xml = BeginS3("ListPartsResult");
        Element(xml, "Bucket", result.BucketName);
        Element(xml, "Key", result.Key);
        Element(xml, "UploadId", result.UploadId);
        Element(xml, "StorageClass", NormalizeStorageClass(result.StorageClass));
        Element(xml, "PartNumberMarker", result.PartNumberMarker);
        Element(xml, "NextPartNumberMarker", result.NextPartNumberMarker);
        Element(xml, "MaxParts", result.MaxParts);
        Element(xml, "IsTruncated", result.IsTruncated);
        foreach (var part in result.Parts)
        {
            Open(xml, "Part");
            Element(xml, "PartNumber", part.PartNumber);
            Element(xml, "LastModified", FormatDate(part.LastModified));
            Element(xml, "ETag", QuoteEtag(part.ETag));
            Element(xml, "Size", part.Size);
            Close(xml, "Part");
        }

        Close(xml, "ListPartsResult");
        return xml.ToString();
    }

    public static string ListMultipartUploads(ListMultipartUploadsResult result)
    {
        var xml = BeginS3("ListMultipartUploadsResult");
        Element(xml, "Bucket", result.BucketName);
        Element(xml, "KeyMarker", result.KeyMarker);
        Element(xml, "UploadIdMarker", result.UploadIdMarker);
        if (result.NextKeyMarker is not null)
        {
            Element(xml, "NextKeyMarker", result.NextKeyMarker);
        }

        if (result.NextUploadIdMarker is not null)
        {
            Element(xml, "NextUploadIdMarker", result.NextUploadIdMarker);
        }

        Element(xml, "Prefix", result.Prefix);
        Element(xml, "Delimiter", result.Delimiter);
        Element(xml, "MaxUploads", result.MaxUploads);
        Element(xml, "IsTruncated", result.IsTruncated);
        foreach (var upload in result.Uploads)
        {
            Open(xml, "Upload");
            Element(xml, "Key", upload.Key);
            Element(xml, "UploadId", upload.UploadId);
            Element(xml, "StorageClass", NormalizeStorageClass(upload.StorageClass));
            Element(xml, "Initiated", FormatDate(upload.InitiatedAt));
            Close(xml, "Upload");
        }

        AppendCommonPrefixes(xml, result.CommonPrefixes);
        Close(xml, "ListMultipartUploadsResult");
        return xml.ToString();
    }

    public static string ListObjectVersions(ListObjectVersionsResult result)
    {
        var xml = BeginS3("ListVersionsResult");
        Element(xml, "Name", result.BucketName);
        Element(xml, "Prefix", result.Prefix);
        Element(xml, "KeyMarker", result.KeyMarker);
        Element(xml, "VersionIdMarker", result.VersionIdMarker);
        if (result.NextKeyMarker is not null)
        {
            Element(xml, "NextKeyMarker", result.NextKeyMarker);
        }

        if (result.NextVersionIdMarker is not null)
        {
            Element(xml, "NextVersionIdMarker", result.NextVersionIdMarker);
        }

        Element(xml, "MaxKeys", result.MaxKeys);
        Element(xml, "Delimiter", result.Delimiter);
        Element(xml, "IsTruncated", result.IsTruncated);
        foreach (var version in result.Versions)
        {
            if (version.IsDeleteMarker)
            {
                Open(xml, "DeleteMarker");
                Element(xml, "Key", version.Key);
                Element(xml, "VersionId", version.VersionId);
                Element(xml, "IsLatest", version.IsLatest);
                Element(xml, "LastModified", FormatDate(version.LastModified));
                Close(xml, "DeleteMarker");
                continue;
            }

            Open(xml, "Version");
            Element(xml, "Key", version.Key);
            Element(xml, "VersionId", version.VersionId);
            Element(xml, "IsLatest", version.IsLatest);
            Element(xml, "LastModified", FormatDate(version.LastModified));
            Element(xml, "ETag", QuoteEtag(version.ETag));
            Element(xml, "Size", version.Size);
            Element(xml, "StorageClass", NormalizeStorageClass(version.StorageClass));
            Close(xml, "Version");
        }

        AppendCommonPrefixes(xml, result.CommonPrefixes);
        Close(xml, "ListVersionsResult");
        return xml.ToString();
    }

    public static string Error(string code, string message, string? resource, string requestId)
    {
        var xml = new StringBuilder(256);
        Open(xml, "Error");
        Element(xml, "Code", code);
        Element(xml, "Message", message);
        if (resource is not null)
        {
            Element(xml, "Resource", resource);
        }

        Element(xml, "RequestId", requestId);
        Close(xml, "Error");
        return xml.ToString();
    }

    public static string QuoteEtag(string etag)
    {
        return etag.StartsWith('"') ? etag : $"\"{etag}\"";
    }

    private static StringBuilder BeginS3(string root)
    {
        var xml = new StringBuilder(512);
        xml.Append('<').Append(root).Append(" xmlns=\"").Append(S3Namespace).Append("\">");
        return xml;
    }

    private static void AppendCommonPrefixes(
        StringBuilder xml,
        IReadOnlyList<string> prefixes,
        Func<string?, string?>? encode = null)
    {
        foreach (var prefix in prefixes)
        {
            Open(xml, "CommonPrefixes");
            Element(xml, "Prefix", encode is null ? prefix : encode(prefix));
            Close(xml, "CommonPrefixes");
        }
    }

    private static void AppendContents(
        StringBuilder xml,
        IReadOnlyList<ListedObject> objects,
        Func<string?, string?> encode)
    {
        foreach (var item in objects)
        {
            Open(xml, "Contents");
            Element(xml, "Key", encode(item.Key));
            Element(xml, "LastModified", FormatDate(item.LastModified));
            Element(xml, "ETag", QuoteEtag(item.ETag));
            Element(xml, "Size", item.Size);
            Element(xml, "StorageClass", NormalizeStorageClass(item.StorageClass));
            Close(xml, "Contents");
        }
    }

    private static void AppendEncodingType(StringBuilder xml, string? encodingType)
    {
        if (!string.IsNullOrEmpty(encodingType))
        {
            Element(xml, "EncodingType", encodingType);
        }
    }

    private static void AppendGrant(StringBuilder xml, string permission, Action<StringBuilder> grantee, string granteeType)
    {
        Open(xml, "Grant");
        xml.Append("<Grantee xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xsi:type=\"")
            .Append(granteeType)
            .Append("\">");
        grantee(xml);
        Close(xml, "Grantee");
        Element(xml, "Permission", permission);
        Close(xml, "Grant");
    }

    /// <summary>
    /// Returns the value transform required by <c>encoding-type</c>. URL encoding lets clients read
    /// keys that contain characters XML cannot carry verbatim, such as control bytes.
    /// </summary>
    private static Func<string?, string?> KeyEncoder(string? encodingType)
    {
        if (!string.Equals(encodingType, "url", StringComparison.OrdinalIgnoreCase))
        {
            return static value => value;
        }

        return static value => string.IsNullOrEmpty(value) ? value : Uri.EscapeDataString(value);
    }

    private static void Open(StringBuilder xml, string name)
    {
        xml.Append('<').Append(name).Append('>');
    }

    private static void Close(StringBuilder xml, string name)
    {
        xml.Append("</").Append(name).Append('>');
    }

    private static void Element(StringBuilder xml, string name, string? value)
    {
        Open(xml, name);
        AppendEscaped(xml, value ?? string.Empty);
        Close(xml, name);
    }

    private static void Element(StringBuilder xml, string name, int value)
    {
        Element(xml, name, value.ToString(CultureInfo.InvariantCulture));
    }

    private static void Element(StringBuilder xml, string name, long value)
    {
        Element(xml, name, value.ToString(CultureInfo.InvariantCulture));
    }

    private static void Element(StringBuilder xml, string name, bool value)
    {
        Element(xml, name, value ? "true" : "false");
    }

    private static void AppendEscaped(StringBuilder xml, string value)
    {
        foreach (var character in value)
        {
            switch (character)
            {
                case '&':
                    xml.Append("&amp;");
                    break;
                case '<':
                    xml.Append("&lt;");
                    break;
                case '>':
                    xml.Append("&gt;");
                    break;
                default:
                    xml.Append(character);
                    break;
            }
        }
    }

    private static string FormatDate(DateTimeOffset value)
    {
        return value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }

    private static string NormalizeStorageClass(string? storageClass)
    {
        return string.IsNullOrWhiteSpace(storageClass) ? StorageClasses.Standard : storageClass;
    }

    private static string NormalizeRetentionMode(string? mode)
    {
        var trimmed = mode?.Trim();
        if (string.Equals(trimmed, ObjectLockModes.Governance, StringComparison.Ordinal))
        {
            return ObjectLockModes.Governance;
        }

        if (string.Equals(trimmed, ObjectLockModes.Compliance, StringComparison.Ordinal))
        {
            return ObjectLockModes.Compliance;
        }

        throw new MeansException(MeansErrorCodes.MalformedXML, "Retention Mode must be 'GOVERNANCE' or 'COMPLIANCE'.", 400);
    }

    private static string ReadRootContent(string xml, string rootName, string message)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, message, 400);
        }

        return TryReadNextElement(xml, 0, out var localName, out var content, out _)
            && string.Equals(localName, rootName, StringComparison.Ordinal)
            ? content
            : throw new MeansException(MeansErrorCodes.MalformedXML, message, 400);
    }

    private static string? FirstElementContent(string xml, string localName)
    {
        return Elements(xml, localName).FirstOrDefault();
    }

    private static string? FirstElementValue(string? xml, string localName)
    {
        if (string.IsNullOrEmpty(xml))
        {
            return null;
        }

        var content = Elements(xml, localName).FirstOrDefault();
        return content is null ? null : DecodeXml(content);
    }

    private static IEnumerable<string> Elements(string xml, string localName)
    {
        var position = 0;
        while (TryReadNextElement(xml, position, out var name, out var content, out var next))
        {
            if (string.Equals(name, localName, StringComparison.Ordinal))
            {
                yield return content;
            }

            foreach (var child in Elements(content, localName))
            {
                yield return child;
            }

            position = next;
        }
    }

    private static string? FindFirstElementContent(string xml, string localName)
    {
        return Elements(xml, localName).FirstOrDefault();
    }

    private static string? FindFirstElementValue(string xml, string localName)
    {
        var content = FindFirstElementContent(xml, localName);
        return content is null ? null : DecodeXml(content);
    }

    private static bool TryReadNextElement(
        string xml,
        int start,
        out string localName,
        out string content,
        out int next)
    {
        localName = "";
        content = "";
        next = start;
        var position = start;
        while (position < xml.Length)
        {
            var openStart = xml.IndexOf('<', position);
            if (openStart < 0 || openStart + 1 >= xml.Length)
            {
                return false;
            }

            var marker = xml[openStart + 1];
            if (marker == '/')
            {
                position = openStart + 2;
                continue;
            }

            if (marker == '?')
            {
                position = SkipUntil(xml, openStart + 2, "?>");
                continue;
            }

            if (marker == '!')
            {
                position = xml.AsSpan(openStart).StartsWith("<!--", StringComparison.Ordinal)
                    ? SkipUntil(xml, openStart + 4, "-->")
                    : SkipUntil(xml, openStart + 2, ">");
                continue;
            }

            var nameStart = openStart + 1;
            var nameEnd = nameStart;
            while (nameEnd < xml.Length && !char.IsWhiteSpace(xml[nameEnd]) && xml[nameEnd] != '/' && xml[nameEnd] != '>')
            {
                nameEnd++;
            }

            if (nameEnd == nameStart)
            {
                return false;
            }

            localName = LocalName(xml[nameStart..nameEnd]);
            var openEnd = xml.IndexOf('>', nameEnd);
            if (openEnd < 0)
            {
                return false;
            }

            if (IsSelfClosing(xml, openEnd))
            {
                next = openEnd + 1;
                return true;
            }

            var closeStart = FindCloseTag(xml, localName, openEnd + 1);
            if (closeStart < 0)
            {
                return false;
            }

            var closeEnd = xml.IndexOf('>', closeStart);
            if (closeEnd < 0)
            {
                return false;
            }

            content = xml[(openEnd + 1)..closeStart];
            next = closeEnd + 1;
            return true;
        }

        return false;
    }

    private static int FindCloseTag(string xml, string localName, int start)
    {
        var position = start;
        while (position < xml.Length)
        {
            var closeStart = xml.IndexOf("</", position, StringComparison.Ordinal);
            if (closeStart < 0)
            {
                return -1;
            }

            var nameStart = closeStart + 2;
            var nameEnd = nameStart;
            while (nameEnd < xml.Length && !char.IsWhiteSpace(xml[nameEnd]) && xml[nameEnd] != '>')
            {
                nameEnd++;
            }

            if (string.Equals(LocalName(xml[nameStart..nameEnd]), localName, StringComparison.Ordinal))
            {
                return closeStart;
            }

            position = nameEnd;
        }

        return -1;
    }

    private static int SkipUntil(string xml, int start, string marker)
    {
        var end = xml.IndexOf(marker, start, StringComparison.Ordinal);
        return end < 0 ? xml.Length : end + marker.Length;
    }

    private static bool IsSelfClosing(string xml, int openEnd)
    {
        var index = openEnd - 1;
        while (index >= 0 && char.IsWhiteSpace(xml[index]))
        {
            index--;
        }

        return index >= 0 && xml[index] == '/';
    }

    private static string LocalName(string name)
    {
        var separator = name.IndexOf(':', StringComparison.Ordinal);
        return separator < 0 ? name : name[(separator + 1)..];
    }

    private static string DecodeXml(string value)
    {
        return value
            .Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&quot;", "\"", StringComparison.Ordinal)
            .Replace("&apos;", "'", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal);
    }
}
