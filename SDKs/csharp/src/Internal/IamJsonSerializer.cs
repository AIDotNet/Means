using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Means.Internal;

internal static class IamJsonSerializer
{
    internal static string SerializeCreateIamUser(CreateIamUserOptions options)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("userName", options.UserName);
            if (!string.IsNullOrWhiteSpace(options.TenantId))
            {
                writer.WriteString("tenantId", options.TenantId);
            }

            writer.WriteBoolean("enabled", options.Enabled);
            if (options.Policies is not null)
            {
                writer.WritePropertyName("policies");
                WriteStringArray(writer, options.Policies);
            }

            if (options.Groups is not null)
            {
                writer.WritePropertyName("groups");
                WriteStringArray(writer, options.Groups);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static string SerializeCreateIamRole(CreateIamRoleOptions options)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("roleName", options.RoleName);
            if (!string.IsNullOrWhiteSpace(options.TenantId))
            {
                writer.WriteString("tenantId", options.TenantId);
            }

            if (!string.IsNullOrWhiteSpace(options.AssumeRolePolicyDocument))
            {
                writer.WriteString("assumeRolePolicyDocument", options.AssumeRolePolicyDocument);
            }

            if (options.Policies is not null)
            {
                writer.WritePropertyName("policies");
                WriteStringArray(writer, options.Policies);
            }

            if (options.MaxSessionDurationSeconds is not null)
            {
                writer.WriteNumber("maxSessionDurationSeconds", options.MaxSessionDurationSeconds.Value);
            }

            if (!string.IsNullOrWhiteSpace(options.Description))
            {
                writer.WriteString("description", options.Description);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static string SerializePutIamPolicy(PutIamPolicyOptions options)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("policyName", options.PolicyName);
            writer.WriteString("document", options.Document);
            if (!string.IsNullOrWhiteSpace(options.Description))
            {
                writer.WriteString("description", options.Description);
            }

            if (!string.IsNullOrWhiteSpace(options.TenantId))
            {
                writer.WriteString("tenantId", options.TenantId);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static string SerializeRotateAccessKey(RotateAccessKeyOptions? options)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            if (options?.GracePeriodSeconds is not null)
            {
                writer.WriteNumber("gracePeriodSeconds", options.GracePeriodSeconds.Value);
            }

            if (options?.DeactivateOldKey is not null)
            {
                writer.WriteBoolean("deactivateOldKey", options.DeactivateOldKey.Value);
            }

            if (!string.IsNullOrWhiteSpace(options?.Description))
            {
                writer.WriteString("description", options.Description);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static List<IamUser> ParseIamUsers(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<IamUser>();
        }

        using var document = JsonDocument.Parse(json);
        var arrayElement = ExtractArray(document.RootElement, "users", "items");
        var result = new List<IamUser>();
        if (arrayElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arrayElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    result.Add(ReadIamUser(item));
                }
            }
        }

        return result;
    }

    internal static IamUser ParseIamUser(string json, string? fallbackUserName = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new IamUser { UserName = fallbackUserName ?? "" };
        }

        using var document = JsonDocument.Parse(json);
        var target = UnwrapObject(document.RootElement, "user");
        var user = ReadIamUser(target);
        if (string.IsNullOrEmpty(user.UserName) && !string.IsNullOrEmpty(fallbackUserName))
        {
            user.UserName = fallbackUserName;
        }

        return user;
    }

    internal static List<IamRole> ParseIamRoles(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<IamRole>();
        }

        using var document = JsonDocument.Parse(json);
        var arrayElement = ExtractArray(document.RootElement, "roles", "items");
        var result = new List<IamRole>();
        if (arrayElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arrayElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    result.Add(ReadIamRole(item));
                }
            }
        }

        return result;
    }

    internal static IamRole ParseIamRole(string json, string? fallbackRoleName = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new IamRole { RoleName = fallbackRoleName ?? "" };
        }

        using var document = JsonDocument.Parse(json);
        var target = UnwrapObject(document.RootElement, "role");
        var role = ReadIamRole(target);
        if (string.IsNullOrEmpty(role.RoleName) && !string.IsNullOrEmpty(fallbackRoleName))
        {
            role.RoleName = fallbackRoleName;
        }

        return role;
    }

    internal static List<IamPolicy> ParseIamPolicies(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<IamPolicy>();
        }

        using var document = JsonDocument.Parse(json);
        var arrayElement = ExtractArray(document.RootElement, "policies", "items");
        var result = new List<IamPolicy>();
        if (arrayElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arrayElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    result.Add(ReadIamPolicy(item));
                }
            }
        }

        return result;
    }

    internal static IamPolicy ParseIamPolicy(string json, string? fallbackPolicyName = null, string? fallbackDocument = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new IamPolicy
            {
                PolicyName = fallbackPolicyName ?? "",
                Document = fallbackDocument ?? ""
            };
        }

        using var document = JsonDocument.Parse(json);
        var target = UnwrapObject(document.RootElement, "policy");
        var policy = ReadIamPolicy(target);
        if (string.IsNullOrEmpty(policy.PolicyName) && !string.IsNullOrEmpty(fallbackPolicyName))
        {
            policy.PolicyName = fallbackPolicyName;
        }

        if (string.IsNullOrEmpty(policy.Document) && !string.IsNullOrEmpty(fallbackDocument))
        {
            policy.Document = fallbackDocument;
        }

        return policy;
    }

    internal static RotateAccessKeyResult ParseRotateAccessKey(string json, string previousAccessKey)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new RotateAccessKeyResult
            {
                PreviousAccessKey = previousAccessKey
            };
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var hasNewKey = TryGetPropertyIgnoreCase(root, "newKey", out var newKey) && newKey.ValueKind == JsonValueKind.Object;
        return new RotateAccessKeyResult
        {
            AccessKey = ReadString(root, "accessKey")
                ?? ReadString(root, "newAccessKey")
                ?? ReadString(root, "accessKeyId")
                ?? (hasNewKey ? ReadString(newKey, "accessKey") ?? ReadString(newKey, "accessKeyId") : null)
                ?? "",
            SecretKey = ReadString(root, "secretKey")
                ?? ReadString(root, "newSecretKey")
                ?? ReadString(root, "secretAccessKey")
                ?? (hasNewKey ? ReadString(newKey, "secretKey") ?? ReadString(newKey, "secretAccessKey") : null)
                ?? "",
            PreviousAccessKey = ReadString(root, "previousAccessKey")
                ?? ReadString(root, "oldAccessKey")
                ?? previousAccessKey,
            GracePeriodExpiresAt = ReadDate(root, "gracePeriodExpiresAt") ?? ReadDate(root, "oldKeyExpiresAt"),
            CreatedAt = ReadDate(root, "createdAt")
                ?? ReadDate(root, "rotatedAt")
                ?? (hasNewKey ? ReadDate(newKey, "createdAt") : null)
        };
    }

    private static IamUser ReadIamUser(JsonElement element)
    {
        return new IamUser
        {
            UserName = ReadString(element, "userName") ?? ReadString(element, "name") ?? "",
            TenantId = ReadString(element, "tenantId"),
            Arn = ReadString(element, "arn"),
            Enabled = ReadBool(element, "enabled") ?? true,
            Policies = ReadStringList(element, "policies") ?? ReadStringList(element, "attachedPolicies") ?? new List<string>(),
            Groups = ReadStringList(element, "groups") ?? new List<string>(),
            CreatedAt = ReadDate(element, "createdAt"),
            UpdatedAt = ReadDate(element, "updatedAt")
        };
    }

    private static IamRole ReadIamRole(JsonElement element)
    {
        return new IamRole
        {
            RoleName = ReadString(element, "roleName") ?? ReadString(element, "name") ?? "",
            TenantId = ReadString(element, "tenantId"),
            Arn = ReadString(element, "arn"),
            AssumeRolePolicyDocument = ReadStringOrRawJson(element, "assumeRolePolicyDocument")
                ?? ReadStringOrRawJson(element, "assumeRolePolicyJson")
                ?? ReadStringOrRawJson(element, "trustPolicyJson")
                ?? ReadStringOrRawJson(element, "trustPolicy"),
            Policies = ReadStringList(element, "policies") ?? ReadStringList(element, "attachedPolicies") ?? new List<string>(),
            MaxSessionDurationSeconds = ReadInt(element, "maxSessionDurationSeconds") ?? ReadInt(element, "maxSessionDuration"),
            Description = ReadString(element, "description"),
            CreatedAt = ReadDate(element, "createdAt"),
            UpdatedAt = ReadDate(element, "updatedAt")
        };
    }

    private static IamPolicy ReadIamPolicy(JsonElement element)
    {
        return new IamPolicy
        {
            PolicyName = ReadString(element, "policyName") ?? ReadString(element, "name") ?? "",
            TenantId = ReadString(element, "tenantId"),
            Arn = ReadString(element, "arn"),
            Document = ReadStringOrRawJson(element, "document")
                ?? ReadStringOrRawJson(element, "policyDocument")
                ?? ReadStringOrRawJson(element, "policyJson")
                ?? "",
            Description = ReadString(element, "description"),
            CreatedAt = ReadDate(element, "createdAt"),
            UpdatedAt = ReadDate(element, "updatedAt")
        };
    }

    private static void WriteStringArray(Utf8JsonWriter writer, IReadOnlyList<string> values)
    {
        writer.WriteStartArray();
        foreach (var value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }

    private static JsonElement ExtractArray(JsonElement root, string primaryProperty, string secondaryProperty)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            return root;
        }

        if (root.ValueKind == JsonValueKind.Object)
        {
            if (TryGetPropertyIgnoreCase(root, primaryProperty, out var primary) && primary.ValueKind == JsonValueKind.Array)
            {
                return primary;
            }

            if (TryGetPropertyIgnoreCase(root, secondaryProperty, out var secondary) && secondary.ValueKind == JsonValueKind.Array)
            {
                return secondary;
            }
        }

        return default;
    }

    private static JsonElement UnwrapObject(JsonElement root, string wrapperProperty)
    {
        if (root.ValueKind == JsonValueKind.Object
            && TryGetPropertyIgnoreCase(root, wrapperProperty, out var wrapped)
            && wrapped.ValueKind == JsonValueKind.Object)
        {
            return wrapped;
        }

        return root;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? ReadString(JsonElement element, string name)
    {
        return TryGetPropertyIgnoreCase(element, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string? ReadStringOrRawJson(JsonElement element, string name)
    {
        if (!TryGetPropertyIgnoreCase(element, name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        if (value.ValueKind == JsonValueKind.Object || value.ValueKind == JsonValueKind.Array)
        {
            return value.GetRawText();
        }

        return null;
    }

    private static bool? ReadBool(JsonElement element, string name)
    {
        if (!TryGetPropertyIgnoreCase(element, name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static int? ReadInt(JsonElement element, string name)
    {
        if (!TryGetPropertyIgnoreCase(element, name, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsed)
            ? parsed
            : null;
    }

    private static DateTimeOffset? ReadDate(JsonElement element, string name)
    {
        var raw = ReadString(element, name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static List<string>? ReadStringList(JsonElement element, string name)
    {
        if (!TryGetPropertyIgnoreCase(element, name, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var str = item.GetString();
                if (!string.IsNullOrEmpty(str))
                {
                    list.Add(str);
                }
            }
        }

        return list;
    }
}
