using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Means.Core;

namespace Means.Protocol.S3;

public readonly record struct XmlElementMatched(string LocalName, string Content, int NextPosition);

public readonly record struct XmlEndOfDocument;

/// <summary>
/// Non-boxing C# 15 union representing the result of scanning the next XML element from a payload.
/// </summary>
[Union]
public readonly struct XmlElementReadResult : IUnion
{
    private readonly byte _tag;
    private readonly string? _localName;
    private readonly string? _content;
    private readonly int _nextPosition;

    public XmlElementReadResult(XmlElementMatched value)
    {
        _tag = 1;
        _localName = value.LocalName;
        _content = value.Content;
        _nextPosition = value.NextPosition;
    }

    public XmlElementReadResult(XmlEndOfDocument value)
    {
        _ = value;
        _tag = 2;
        _localName = null;
        _content = null;
        _nextPosition = 0;
    }

    public object? Value => _tag switch
    {
        1 => new XmlElementMatched(_localName!, _content!, _nextPosition),
        2 => new XmlEndOfDocument(),
        _ => null
    };

    public bool HasValue => _tag != 0;

    public bool TryGetValue(out XmlElementMatched value)
    {
        value = _tag == 1 ? new XmlElementMatched(_localName!, _content!, _nextPosition) : default;
        return _tag == 1;
    }

    public bool TryGetValue(out XmlEndOfDocument value)
    {
        value = default;
        return _tag == 2;
    }
}

/// <summary>
/// Minimal XML serializer for the S3-compatible data plane.
/// Kept hand-written so Native AOT does not need to carry LINQ-to-XML.
/// </summary>
public static class S3Xml
{
    private const string S3Namespace = "http://s3.amazonaws.com/doc/2006-03-01/";
    private static readonly SearchValues<char> XmlEscapeChars = SearchValues.Create("&<>");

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
        var estimatedCapacity = 384 + result.Objects.Count * 224 + result.CommonPrefixes.Count * 64;
        var xml = BeginS3("ListBucketResult", estimatedCapacity);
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
        var estimatedCapacity = 384 + result.Objects.Count * 224 + result.CommonPrefixes.Count * 64;
        var xml = BeginS3("ListBucketResult", estimatedCapacity);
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

        var rule = FirstElementContent(rootContent, "Rule");
        if (rule is null)
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "ServerSideEncryptionConfiguration requires a Rule element.", 400);
        }

        var applyDefault = FirstElementContent(rule, "ApplyServerSideEncryptionByDefault");
        if (applyDefault is null)
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "Rule requires an ApplyServerSideEncryptionByDefault element.", 400);
        }

        var rawAlgorithm = FirstElementValue(applyDefault, "SSEAlgorithm")?.Trim();
        if (string.IsNullOrWhiteSpace(rawAlgorithm))
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "ApplyServerSideEncryptionByDefault requires an SSEAlgorithm element.", 400);
        }

        var kmsMasterKeyId = FirstElementValue(applyDefault, "KMSMasterKeyID")?.Trim();
        if (string.IsNullOrWhiteSpace(kmsMasterKeyId))
        {
            kmsMasterKeyId = null;
        }

        var spec = IServerSideEncryptionProvider.ParseSpec(rawAlgorithm, kmsMasterKeyId);

        var bucketKeyEnabled = false;
        var rawBucketKeyEnabled = FirstElementValue(rule, "BucketKeyEnabled")?.Trim();
        if (!string.IsNullOrWhiteSpace(rawBucketKeyEnabled))
        {
            if (!bool.TryParse(rawBucketKeyEnabled, out bucketKeyEnabled))
            {
                throw new MeansException(MeansErrorCodes.MalformedXML, "BucketKeyEnabled must be 'true' or 'false'.", 400);
            }
        }

        return new BucketEncryptionConfiguration(spec.Algorithm, spec.KmsKeyId, bucketKeyEnabled);
    }

    public static string BucketReplication(BucketReplicationConfiguration configuration)
    {
        var xml = BeginS3("ReplicationConfiguration");
        if (!string.IsNullOrWhiteSpace(configuration.Role))
        {
            Element(xml, "Role", configuration.Role);
        }

        foreach (var rule in configuration.Rules)
        {
            Open(xml, "Rule");
            Element(xml, "ID", rule.Id);
            Element(xml, "Priority", rule.Priority);
            Element(xml, "Status", rule.Status);

            Open(xml, "Filter");
            var hasPrefix = !string.IsNullOrEmpty(rule.Prefix);
            var tagCount = rule.Tags?.Count ?? 0;
            if (tagCount == 0)
            {
                Element(xml, "Prefix", rule.Prefix);
            }
            else if (tagCount == 1 && !hasPrefix)
            {
                var tag = rule.Tags!.First();
                Open(xml, "Tag");
                Element(xml, "Key", tag.Key);
                Element(xml, "Value", tag.Value);
                Close(xml, "Tag");
            }
            else
            {
                Open(xml, "And");
                if (hasPrefix)
                {
                    Element(xml, "Prefix", rule.Prefix);
                }

                foreach (var tag in rule.Tags!)
                {
                    Open(xml, "Tag");
                    Element(xml, "Key", tag.Key);
                    Element(xml, "Value", tag.Value);
                    Close(xml, "Tag");
                }

                Close(xml, "And");
            }

            Close(xml, "Filter");

            Open(xml, "DeleteMarkerReplication");
            Element(
                xml,
                "Status",
                string.IsNullOrWhiteSpace(rule.DeleteMarkerReplicationStatus)
                    ? ReplicationRuleStatuses.Disabled
                    : rule.DeleteMarkerReplicationStatus);
            Close(xml, "DeleteMarkerReplication");

            Open(xml, "Destination");
            Element(xml, "Bucket", rule.Destination.Bucket);
            if (!string.IsNullOrWhiteSpace(rule.Destination.StorageClass))
            {
                Element(xml, "StorageClass", rule.Destination.StorageClass);
            }

            if (!string.IsNullOrWhiteSpace(rule.Destination.Endpoint))
            {
                Element(xml, "Endpoint", rule.Destination.Endpoint);
            }

            if (!string.IsNullOrWhiteSpace(rule.Destination.Region))
            {
                Element(xml, "Region", rule.Destination.Region);
            }

            if (!string.IsNullOrWhiteSpace(rule.Destination.AccessKey))
            {
                Element(xml, "AccessKey", rule.Destination.AccessKey);
            }

            if (!string.IsNullOrWhiteSpace(rule.Destination.SecretKey))
            {
                Element(xml, "SecretKey", rule.Destination.SecretKey);
            }

            Close(xml, "Destination");
            Close(xml, "Rule");
        }

        Close(xml, "ReplicationConfiguration");
        return xml.ToString();
    }

    public static BucketReplicationConfiguration ParseBucketReplication(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)
            || !TryReadNextElement(xml, 0, out var rootName, out var rootContent, out _)
            || !string.Equals(rootName, "ReplicationConfiguration", StringComparison.Ordinal))
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "Malformed ReplicationConfiguration XML.", 400);
        }

        var role = string.Empty;
        var rules = new List<BucketReplicationRule>();
        foreach (var (name, content) in ChildElements(rootContent))
        {
            if (string.Equals(name, "Role", StringComparison.Ordinal))
            {
                role = DecodeXml(content).Trim();
            }
            else if (string.Equals(name, "Rule", StringComparison.Ordinal))
            {
                rules.Add(ParseReplicationRule(content));
            }
        }

        if (rules.Count == 0)
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "ReplicationConfiguration requires at least one Rule.", 400);
        }

        return new BucketReplicationConfiguration(role, rules);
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

    private static StringBuilder BeginS3(string root, int capacity = 512)
    {
        var xml = new StringBuilder(capacity);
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
        Span<char> dateBuffer = stackalloc char[32];
        foreach (var item in objects)
        {
            xml.Append("<Contents><Key>");
            AppendEscaped(xml, encode(item.Key) ?? string.Empty);
            xml.Append("</Key><LastModified>");
            if (item.LastModified.UtcDateTime.TryFormat(dateBuffer, out var dateLen, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture))
            {
                xml.Append(dateBuffer[..dateLen]);
            }
            else
            {
                xml.Append(FormatDate(item.LastModified));
            }

            xml.Append("</LastModified><ETag>");
            if (item.ETag.StartsWith('"'))
            {
                AppendEscaped(xml, item.ETag);
            }
            else
            {
                xml.Append('"');
                AppendEscaped(xml, item.ETag);
                xml.Append('"');
            }

            xml.Append("</ETag><Size>");
            AppendInt64(xml, item.Size);
            xml.Append("</Size><StorageClass>");
            AppendEscaped(xml, NormalizeStorageClass(item.StorageClass));
            xml.Append("</StorageClass></Contents>");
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
        Open(xml, name);
        Span<char> buf = stackalloc char[16];
        if (value.TryFormat(buf, out var written, provider: CultureInfo.InvariantCulture))
        {
            xml.Append(buf[..written]);
        }
        else
        {
            xml.Append(value.ToString(CultureInfo.InvariantCulture));
        }

        Close(xml, name);
    }

    private static void Element(StringBuilder xml, string name, long value)
    {
        Open(xml, name);
        AppendInt64(xml, value);
        Close(xml, name);
    }

    private static void AppendInt64(StringBuilder xml, long value)
    {
        Span<char> buf = stackalloc char[24];
        if (value.TryFormat(buf, out var written, provider: CultureInfo.InvariantCulture))
        {
            xml.Append(buf[..written]);
        }
        else
        {
            xml.Append(value.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void Element(StringBuilder xml, string name, bool value)
    {
        Open(xml, name);
        xml.Append(value ? "true" : "false");
        Close(xml, name);
    }

    private static void AppendEscaped(StringBuilder xml, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        var span = value.AsSpan();
        var nextSpecial = span.IndexOfAny(XmlEscapeChars);
        if (nextSpecial < 0)
        {
            xml.Append(value);
            return;
        }

        var start = 0;
        while (nextSpecial >= 0)
        {
            var specialIndex = start + nextSpecial;
            if (nextSpecial > 0)
            {
                xml.Append(span.Slice(start, nextSpecial));
            }

            xml.Append(span[specialIndex] switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                _ => string.Empty
            });

            start = specialIndex + 1;
            if (start >= span.Length)
            {
                return;
            }

            nextSpecial = span[start..].IndexOfAny(XmlEscapeChars);
        }

        if (start < span.Length)
        {
            xml.Append(span[start..]);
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

    public static string? FirstElementContent(string xml, string localName)
    {
        return Elements(xml, localName).FirstOrDefault();
    }

    public static string? FirstElementValue(string? xml, string localName)
    {
        if (string.IsNullOrEmpty(xml))
        {
            return null;
        }

        var content = Elements(xml, localName).FirstOrDefault();
        return content is null ? null : DecodeXml(content);
    }

    public static IEnumerable<string> Elements(string xml, string localName)
    {
        var position = 0;
        while (ReadNextElement(xml, position) is XmlElementMatched matched)
        {
            if (string.Equals(matched.LocalName, localName, StringComparison.Ordinal))
            {
                yield return matched.Content;
            }

            foreach (var child in Elements(matched.Content, localName))
            {
                yield return child;
            }

            position = matched.NextPosition;
        }
    }

    private static BucketReplicationRule ParseReplicationRule(string ruleXml)
    {
        string? id = null;
        var priority = 1;
        string? status = null;
        string? v1Prefix = null;
        string? filterPrefix = null;
        var hasFilter = false;
        Dictionary<string, string>? tags = null;
        var deleteMarkerStatus = ReplicationRuleStatuses.Disabled;
        ReplicationDestination? destination = null;

        foreach (var (name, content) in ChildElements(ruleXml))
        {
            if (string.Equals(name, "ID", StringComparison.Ordinal))
            {
                id = DecodeXml(content).Trim();
            }
            else if (string.Equals(name, "Priority", StringComparison.Ordinal))
            {
                var rawPriority = DecodeXml(content).Trim();
                if (!int.TryParse(rawPriority, NumberStyles.None, CultureInfo.InvariantCulture, out priority))
                {
                    throw new MeansException(MeansErrorCodes.MalformedXML, "Replication rule Priority must be a non-negative integer.", 400);
                }
            }
            else if (string.Equals(name, "Status", StringComparison.Ordinal))
            {
                status = DecodeXml(content).Trim();
            }
            else if (string.Equals(name, "Prefix", StringComparison.Ordinal))
            {
                v1Prefix = DecodeXml(content);
            }
            else if (string.Equals(name, "Filter", StringComparison.Ordinal))
            {
                hasFilter = true;
                ParseReplicationFilter(content, ref filterPrefix, ref tags);
            }
            else if (string.Equals(name, "DeleteMarkerReplication", StringComparison.Ordinal))
            {
                foreach (var (dmName, dmContent) in ChildElements(content))
                {
                    if (string.Equals(dmName, "Status", StringComparison.Ordinal))
                    {
                        deleteMarkerStatus = DecodeXml(dmContent).Trim();
                    }
                }
            }
            else if (string.Equals(name, "Destination", StringComparison.Ordinal))
            {
                destination = ParseReplicationDestination(content);
            }
        }

        if (string.IsNullOrWhiteSpace(status))
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "Replication rule requires a Status.", 400);
        }

        if (destination is null)
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "Replication rule requires a Destination.", 400);
        }

        return new BucketReplicationRule(
            string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id,
            priority,
            status,
            hasFilter ? (filterPrefix ?? string.Empty) : (v1Prefix ?? string.Empty),
            tags,
            deleteMarkerStatus,
            destination);
    }

    private static void ParseReplicationFilter(
        string filterXml,
        ref string? prefix,
        ref Dictionary<string, string>? tags)
    {
        foreach (var (name, content) in ChildElements(filterXml))
        {
            if (string.Equals(name, "Prefix", StringComparison.Ordinal))
            {
                prefix = DecodeXml(content);
            }
            else if (string.Equals(name, "Tag", StringComparison.Ordinal))
            {
                AddReplicationTag(content, ref tags);
            }
            else if (string.Equals(name, "And", StringComparison.Ordinal))
            {
                foreach (var (andName, andContent) in ChildElements(content))
                {
                    if (string.Equals(andName, "Prefix", StringComparison.Ordinal))
                    {
                        prefix = DecodeXml(andContent);
                    }
                    else if (string.Equals(andName, "Tag", StringComparison.Ordinal))
                    {
                        AddReplicationTag(andContent, ref tags);
                    }
                }
            }
        }
    }

    private static void AddReplicationTag(string tagXml, ref Dictionary<string, string>? tags)
    {
        string? key = null;
        var value = string.Empty;
        foreach (var (name, content) in ChildElements(tagXml))
        {
            if (string.Equals(name, "Key", StringComparison.Ordinal))
            {
                key = DecodeXml(content);
            }
            else if (string.Equals(name, "Value", StringComparison.Ordinal))
            {
                value = DecodeXml(content);
            }
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new MeansException(MeansErrorCodes.InvalidTag, "Replication filter tag requires a Key.", 400);
        }

        tags ??= [with(StringComparer.Ordinal)];
        tags[key] = value;
    }

    private static ReplicationDestination ParseReplicationDestination(string destXml)
    {
        string? bucket = null;
        string? storageClass = null;
        string? endpoint = null;
        string? region = null;
        string? accessKey = null;
        string? secretKey = null;

        foreach (var (name, content) in ChildElements(destXml))
        {
            var value = DecodeXml(content).Trim();
            if (string.Equals(name, "Bucket", StringComparison.Ordinal))
            {
                bucket = value;
            }
            else if (string.Equals(name, "StorageClass", StringComparison.Ordinal))
            {
                storageClass = string.IsNullOrEmpty(value) ? null : value;
            }
            else if (string.Equals(name, "Endpoint", StringComparison.Ordinal))
            {
                endpoint = string.IsNullOrEmpty(value) ? null : value;
            }
            else if (string.Equals(name, "Region", StringComparison.Ordinal))
            {
                region = string.IsNullOrEmpty(value) ? null : value;
            }
            else if (string.Equals(name, "AccessKey", StringComparison.Ordinal))
            {
                accessKey = string.IsNullOrEmpty(value) ? null : value;
            }
            else if (string.Equals(name, "SecretKey", StringComparison.Ordinal))
            {
                secretKey = string.IsNullOrEmpty(value) ? null : value;
            }
        }

        if (string.IsNullOrWhiteSpace(bucket))
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "Replication Destination requires a Bucket.", 400);
        }

        return new ReplicationDestination(bucket, storageClass, endpoint, region, accessKey, secretKey);
    }

    private static IEnumerable<(string Name, string Content)> ChildElements(string xml)
    {
        var position = 0;
        while (ReadNextElement(xml, position) is XmlElementMatched matched)
        {
            yield return (matched.LocalName, matched.Content);
            position = matched.NextPosition;
        }
    }

    public static XmlElementReadResult ReadNextElement(string xml, int start)
    {
        return TryReadNextElement(xml, start, out var localName, out var content, out var next)
            ? new XmlElementMatched(localName, content, next)
            : new XmlEndOfDocument();
    }

    private static bool TryReadNextElement(
        string xml,
        int start,
        out string localName,
        out string content,
        out int next)
    {
        localName = string.Empty;
        content = string.Empty;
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
        var depth = 1;
        while (position < xml.Length)
        {
            var lt = xml.IndexOf('<', position);
            if (lt < 0 || lt + 1 >= xml.Length)
            {
                return -1;
            }

            var marker = xml[lt + 1];
            if (marker == '?')
            {
                position = SkipUntil(xml, lt + 2, "?>");
                continue;
            }

            if (marker == '!')
            {
                position = xml.AsSpan(lt).StartsWith("<!--", StringComparison.Ordinal)
                    ? SkipUntil(xml, lt + 4, "-->")
                    : SkipUntil(xml, lt + 2, ">");
                continue;
            }

            var isClose = marker == '/';
            var nameStart = isClose ? lt + 2 : lt + 1;
            var nameEnd = nameStart;
            while (nameEnd < xml.Length && !char.IsWhiteSpace(xml[nameEnd]) && xml[nameEnd] != '/' && xml[nameEnd] != '>')
            {
                nameEnd++;
            }

            var gt = xml.IndexOf('>', nameEnd);
            if (gt < 0)
            {
                return -1;
            }

            var tagName = LocalName(xml[nameStart..nameEnd]);
            if (string.Equals(tagName, localName, StringComparison.Ordinal))
            {
                if (isClose)
                {
                    depth--;
                    if (depth == 0)
                    {
                        return lt;
                    }
                }
                else if (!IsSelfClosing(xml, gt))
                {
                    depth++;
                }
            }

            position = gt + 1;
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

    public static string DecodeXml(string value)
    {
        return value
            .Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&quot;", "\"", StringComparison.Ordinal)
            .Replace("&apos;", "'", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal);
    }
}
