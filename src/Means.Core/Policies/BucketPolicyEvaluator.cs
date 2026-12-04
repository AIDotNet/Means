using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Means.Core;

/// <summary>
/// S3 bucket or object resource target for policy evaluation.
/// </summary>
public readonly record struct S3BucketObjectTarget(string? BucketName, string? Key);

/// <summary>
/// Explicit ARN resource target for IAM/STS trust and management actions.
/// </summary>
public readonly record struct ExplicitArnTarget(string? ResourceArn);

/// <summary>
/// C# 15 union unifying S3 bucket/object targets and explicit ARN targets in a single policy pipeline.
/// </summary>
public union PolicyResourceTarget(S3BucketObjectTarget, ExplicitArnTarget);

/// <summary>
/// Evaluates AWS-style policy documents for bucket policies, access-key policies,
/// IAM user/role policies, STS trust policies, and Condition blocks.
/// </summary>
public sealed class BucketPolicyEvaluator
{
    public PolicyDecision Evaluate(string? policyJson, string action, string bucketName, string? key, string? principal)
    {
        return Evaluate(policyJson, action, new S3BucketObjectTarget(bucketName, key), principal, PolicyPrincipalMode.Bucket, context: null);
    }

    public PolicyDecision Evaluate(
        string? policyJson,
        string action,
        string? bucketName,
        string? key,
        string? principal,
        PolicyEvaluationContext? context)
    {
        return Evaluate(policyJson, action, new S3BucketObjectTarget(bucketName, key), principal, PolicyPrincipalMode.Bucket, context);
    }

    public PolicyDecision Evaluate(
        string? policyJson,
        string action,
        string? bucketName,
        string? key,
        string? principal,
        PolicyPrincipalMode principalMode)
    {
        return Evaluate(policyJson, action, new S3BucketObjectTarget(bucketName, key), principal, principalMode, context: null);
    }

    public PolicyDecision Evaluate(
        string? policyJson,
        string action,
        string? bucketName,
        string? key,
        string? principal,
        PolicyPrincipalMode principalMode,
        PolicyEvaluationContext? context)
    {
        return Evaluate(policyJson, action, new S3BucketObjectTarget(bucketName, key), principal, principalMode, context);
    }

    /// <summary>
    /// Evaluates a policy against an explicit resource ARN (used for IAM/STS trust and management actions).
    /// </summary>
    public PolicyDecision EvaluateResourceArn(
        string? policyJson,
        string action,
        string? resourceArn,
        string? principal,
        PolicyPrincipalMode principalMode,
        PolicyEvaluationContext? context = null)
    {
        return Evaluate(policyJson, action, new ExplicitArnTarget(resourceArn), principal, principalMode, context);
    }

    public PolicyDecision Evaluate(
        string? policyJson,
        string action,
        PolicyResourceTarget target,
        string? principal,
        PolicyPrincipalMode principalMode,
        PolicyEvaluationContext? context = null)
    {
        if (string.IsNullOrWhiteSpace(policyJson))
        {
            return PolicyDecision.Neutral;
        }

        try
        {
            using var document = JsonDocument.Parse(policyJson);
            if (!document.RootElement.TryGetProperty("Statement", out var statements))
            {
                return PolicyDecision.Neutral;
            }

            if (statements.ValueKind == JsonValueKind.Object)
            {
                return EvaluateStatement(statements, action, target, principal, principalMode, context);
            }

            var decision = PolicyDecision.Neutral;
            if (statements.ValueKind != JsonValueKind.Array)
            {
                return decision;
            }

            foreach (var statement in statements.EnumerateArray())
            {
                var statementDecision = EvaluateStatement(statement, action, target, principal, principalMode, context);
                if (statementDecision == PolicyDecision.Deny)
                {
                    return PolicyDecision.Deny;
                }

                if (statementDecision == PolicyDecision.Allow)
                {
                    decision = PolicyDecision.Allow;
                }
            }

            return decision;
        }
        catch (JsonException)
        {
            return PolicyDecision.Deny;
        }
    }

    private static PolicyDecision EvaluateStatement(
        JsonElement statement,
        string action,
        PolicyResourceTarget target,
        string? principal,
        PolicyPrincipalMode principalMode,
        PolicyEvaluationContext? context)
    {
        if (!MatchesEffect(statement, out var effect)
            || !MatchesAction(statement, action)
            || !MatchesPrincipal(statement, principal, principalMode, context)
            || !MatchesResource(statement, target)
            || !MatchesCondition(statement, context))
        {
            return PolicyDecision.Neutral;
        }

        return effect.Equals("Deny", StringComparison.OrdinalIgnoreCase)
            ? PolicyDecision.Deny
            : PolicyDecision.Allow;
    }

    private static bool MatchesEffect(JsonElement statement, out string effect)
    {
        effect = "";
        if (!statement.TryGetProperty("Effect", out var effectElement) || effectElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        effect = effectElement.GetString() ?? "";
        return effect.Equals("Allow", StringComparison.OrdinalIgnoreCase)
            || effect.Equals("Deny", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesAction(JsonElement statement, string action)
    {
        return statement.TryGetProperty("Action", out var actions)
            && EnumerateStrings(actions).Any(pattern => WildcardMatches(pattern, action, ignoreCase: true));
    }

    private static bool MatchesPrincipal(
        JsonElement statement,
        string? principal,
        PolicyPrincipalMode principalMode,
        PolicyEvaluationContext? context)
    {
        if (!statement.TryGetProperty("Principal", out var principalElement))
        {
            return principalMode == PolicyPrincipalMode.AccessKey;
        }

        if (principalElement.ValueKind == JsonValueKind.String)
        {
            var value = principalElement.GetString();
            return PrincipalValueMatches(value, principal, context);
        }

        if (principalElement.ValueKind == JsonValueKind.Object && principalElement.TryGetProperty("AWS", out var aws))
        {
            return EnumerateStrings(aws).Any(value => PrincipalValueMatches(value, principal, context));
        }

        return false;
    }

    private static bool PrincipalValueMatches(string? pattern, string? principal, PolicyEvaluationContext? context)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return false;
        }

        if (pattern == "*")
        {
            return true;
        }

        if (!string.IsNullOrEmpty(principal) && string.Equals(pattern, principal, StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(context?.PrincipalArn)
            && string.Equals(pattern, context.PrincipalArn, StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(context?.UserName)
            && string.Equals(pattern, context.UserName, StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private static bool MatchesResource(JsonElement statement, PolicyResourceTarget target) => target switch
    {
        S3BucketObjectTarget s3 => MatchesS3Resource(statement, s3.BucketName, s3.Key),
        ExplicitArnTarget arn => MatchesArnResource(statement, arn.ResourceArn),
        null => false
    };

    private static bool MatchesS3Resource(JsonElement statement, string? bucketName, string? key)
    {
        if (!statement.TryGetProperty("Resource", out var resources))
        {
            return false;
        }

        string[] candidates;
        if (string.IsNullOrEmpty(bucketName))
        {
            // Service-level actions such as s3:ListAllMyBuckets.
            candidates = ["arn:aws:s3:::*", "*"];
        }
        else if (key is null)
        {
            candidates = [$"arn:aws:s3:::{bucketName}", bucketName];
        }
        else
        {
            candidates = [$"arn:aws:s3:::{bucketName}/{key}", $"{bucketName}/{key}"];
        }

        return EnumerateStrings(resources).Any(resource =>
            candidates.Any(candidate => WildcardMatches(resource, candidate, ignoreCase: false)));
    }

    private static bool MatchesArnResource(JsonElement statement, string? resourceArn)
    {
        if (!statement.TryGetProperty("Resource", out var resources))
        {
            // STS AssumeRole trust policies do not require a Resource field.
            return true;
        }

        var candidate = string.IsNullOrWhiteSpace(resourceArn) ? "*" : resourceArn;
        return EnumerateStrings(resources).Any(resource => WildcardMatches(resource, candidate, ignoreCase: false));
    }

    private static bool MatchesCondition(JsonElement statement, PolicyEvaluationContext? context)
    {
        if (!statement.TryGetProperty("Condition", out var conditionElement))
        {
            return true;
        }

        if (conditionElement.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var operatorProperty in conditionElement.EnumerateObject())
        {
            if (operatorProperty.Value.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!EvaluateConditionOperatorBlock(operatorProperty.Name, operatorProperty.Value, context))
            {
                return false;
            }
        }

        return true;
    }

    private static bool EvaluateConditionOperatorBlock(
        string rawOperatorName,
        JsonElement keyMap,
        PolicyEvaluationContext? context)
    {
        var operatorName = rawOperatorName;
        if (operatorName.StartsWith("ForAnyValue:", StringComparison.OrdinalIgnoreCase))
        {
            operatorName = operatorName["ForAnyValue:".Length..];
        }
        else if (operatorName.StartsWith("ForAllValues:", StringComparison.OrdinalIgnoreCase))
        {
            operatorName = operatorName["ForAllValues:".Length..];
        }

        var ifExists = false;
        if (operatorName.EndsWith("IfExists", StringComparison.OrdinalIgnoreCase) && operatorName.Length > "IfExists".Length)
        {
            ifExists = true;
            operatorName = operatorName[..^"IfExists".Length];
        }

        var conditionOperator = ParseConditionOperator(operatorName);

        foreach (var keyProperty in keyMap.EnumerateObject())
        {
            var expectedValues = EnumerateConditionValues(keyProperty.Value).ToArray();
            if (expectedValues.Length == 0)
            {
                return false;
            }

            if (context?[keyProperty.Name] is not { } actualValue)
            {
                if (ifExists)
                {
                    continue;
                }

                return false;
            }

            if (conditionOperator is null || !EvaluateConditionValues(conditionOperator, actualValue, expectedValues))
            {
                return false;
            }
        }

        return true;
    }

    private static ConditionOperator? ParseConditionOperator(string operatorName) => operatorName.ToLowerInvariant() switch
    {
        "stringequals" => new StringConditionOperator(Wildcard: false, IgnoreCase: false, IsNegated: false),
        "stringnotequals" => new StringConditionOperator(Wildcard: false, IgnoreCase: false, IsNegated: true),
        "stringequalsignorecase" => new StringConditionOperator(Wildcard: false, IgnoreCase: true, IsNegated: false),
        "stringlike" => new StringConditionOperator(Wildcard: true, IgnoreCase: false, IsNegated: false),
        "stringnotlike" => new StringConditionOperator(Wildcard: true, IgnoreCase: false, IsNegated: true),
        "ipaddress" => new IpConditionOperator(IsNegated: false),
        "notipaddress" => new IpConditionOperator(IsNegated: true),
        "bool" => new BoolConditionOperator(),
        "numericequals" => new NumericConditionOperator(ComparisonKind.Equal, IsNegated: false),
        "numericnotequals" => new NumericConditionOperator(ComparisonKind.NotEqual, IsNegated: true),
        "numericlessthan" => new NumericConditionOperator(ComparisonKind.LessThan, IsNegated: false),
        "numericlessthanequals" => new NumericConditionOperator(ComparisonKind.LessThanOrEqual, IsNegated: false),
        "numericgreaterthan" => new NumericConditionOperator(ComparisonKind.GreaterThan, IsNegated: false),
        "numericgreaterthanequals" => new NumericConditionOperator(ComparisonKind.GreaterThanOrEqual, IsNegated: false),
        "dateequals" => new DateConditionOperator(ComparisonKind.Equal),
        "datelessthan" => new DateConditionOperator(ComparisonKind.LessThan),
        "datelessthanequals" => new DateConditionOperator(ComparisonKind.LessThanOrEqual),
        "dategreaterthan" => new DateConditionOperator(ComparisonKind.GreaterThan),
        "dategreaterthanequals" => new DateConditionOperator(ComparisonKind.GreaterThanOrEqual),
        "arnequals" => new ArnConditionOperator(Wildcard: false),
        "arnlike" => new ArnConditionOperator(Wildcard: true),
        _ => null
    };

    private static bool EvaluateConditionValues(ConditionOperator conditionOperator, string actualValue, string[] expectedValues)
    {
        if (conditionOperator.IsNegated)
        {
            // Negated operators require the actual value to satisfy the condition against ALL expected values.
            return expectedValues.All(expected => EvaluateSingleCondition(conditionOperator, actualValue, expected));
        }

        // Positive operators succeed when ANY expected value matches.
        return expectedValues.Any(expected => EvaluateSingleCondition(conditionOperator, actualValue, expected));
    }

    private static bool EvaluateSingleCondition(ConditionOperator conditionOperator, string actual, string expected) => conditionOperator switch
    {
        StringConditionOperator op => EvaluateStringCondition(op, actual, expected),
        IpConditionOperator op => op.IsNegated
            ? TryParseNormalizedIp(actual, out _) && !MatchesIpAddress(actual, expected)
            : MatchesIpAddress(actual, expected),
        BoolConditionOperator => bool.TryParse(actual, out var actualBool)
            && bool.TryParse(expected, out var expectedBool)
            && actualBool == expectedBool,
        NumericConditionOperator op => TryParseDecimal(actual, out var a)
            && TryParseDecimal(expected, out var e)
            && Compare(a.CompareTo(e), op.Kind),
        DateConditionOperator op => TryParseDate(actual, out var a)
            && TryParseDate(expected, out var e)
            && Compare(a.CompareTo(e), op.Kind),
        ArnConditionOperator op => MatchesArn(actual, expected, op.Wildcard)
    };

    private static bool EvaluateStringCondition(StringConditionOperator op, string actual, string expected)
    {
        var matched = op.Wildcard
            ? WildcardMatches(expected, actual, op.IgnoreCase, supportQuestionMark: true)
            : string.Equals(actual, expected, op.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        return op.IsNegated ? !matched : matched;
    }

    private static bool Compare(int cmp, ComparisonKind kind) => kind switch
    {
        ComparisonKind.Equal => cmp == 0,
        ComparisonKind.NotEqual => cmp != 0,
        ComparisonKind.LessThan => cmp < 0,
        ComparisonKind.LessThanOrEqual => cmp <= 0,
        ComparisonKind.GreaterThan => cmp > 0,
        ComparisonKind.GreaterThanOrEqual => cmp >= 0,
        _ => false
    };

    private static bool MatchesIpAddress(string actualIpText, string cidrOrIp)
    {
        if (!TryParseNormalizedIp(actualIpText, out var actualIp))
        {
            return false;
        }

        if (cidrOrIp.Contains('/', StringComparison.Ordinal))
        {
            if (!IPNetwork.TryParse(cidrOrIp, out var network))
            {
                return false;
            }

            if (network.BaseAddress.IsIPv4MappedToIPv6)
            {
                var mappedPrefix = Math.Clamp(network.PrefixLength - 96, 0, 32);
                network = new IPNetwork(network.BaseAddress.MapToIPv4(), mappedPrefix);
            }

            return network.BaseAddress.AddressFamily == actualIp.AddressFamily && network.Contains(actualIp);
        }

        return TryParseNormalizedIp(cidrOrIp, out var expectedIp) && actualIp.Equals(expectedIp);
    }

    private static bool TryParseNormalizedIp(string value, out IPAddress address)
    {
        if (!IPAddress.TryParse(value.Trim(), out var parsed))
        {
            address = IPAddress.None;
            return false;
        }

        address = parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed;
        return true;
    }

    private static bool TryParseDecimal(string value, out decimal result)
    {
        return decimal.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out result);
    }

    private static bool TryParseDate(string value, out DateTimeOffset result)
    {
        var trimmed = value.Trim();
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epochSeconds))
        {
            try
            {
                result = DateTimeOffset.FromUnixTimeSeconds(epochSeconds);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                result = default;
                return false;
            }
        }

        if (DateTimeOffset.TryParse(
            trimmed,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out result))
        {
            return true;
        }

        result = default;
        return false;
    }

    private static bool MatchesArn(string actual, string expected, bool wildcard)
    {
        var actualParts = actual.Split(':', 6);
        var expectedParts = expected.Split(':', 6);
        if (actualParts.Length != 6 || expectedParts.Length != 6)
        {
            return wildcard
                ? WildcardMatches(expected, actual, ignoreCase: false, supportQuestionMark: true)
                : string.Equals(actual, expected, StringComparison.Ordinal);
        }

        for (var index = 0; index < 6; index++)
        {
            var ignoreCase = index < 5;
            var matched = wildcard
                ? WildcardMatches(expectedParts[index], actualParts[index], ignoreCase, supportQuestionMark: true)
                : string.Equals(actualParts[index], expectedParts[index], ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            if (!matched)
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<string> EnumerateConditionValues(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var converted = ConvertScalarToString(item);
                if (converted is not null)
                {
                    yield return converted;
                }
            }

            yield break;
        }

        var scalar = ConvertScalarToString(element);
        if (scalar is not null)
        {
            yield return scalar;
        }
    }

    private static string? ConvertScalarToString(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => element.GetRawText(),
            _ => null
        };
    }

    private static IEnumerable<string> EnumerateStrings(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            var value = element.GetString();
            if (!string.IsNullOrEmpty(value))
            {
                yield return value;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var value = item.GetString();
                    if (!string.IsNullOrEmpty(value))
                    {
                        yield return value;
                    }
                }
            }
        }
    }

    private static bool WildcardMatches(
        string pattern,
        string value,
        bool ignoreCase = false,
        bool supportQuestionMark = false)
    {
        if (pattern == "*")
        {
            return true;
        }

        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!supportQuestionMark && !pattern.Contains('*', StringComparison.Ordinal))
        {
            return string.Equals(pattern, value, comparison);
        }

        var pIndex = 0;
        var vIndex = 0;
        var starIndex = -1;
        var matchIndex = 0;

        while (vIndex < value.Length)
        {
            if (pIndex < pattern.Length
                && ((supportQuestionMark && pattern[pIndex] == '?')
                    || CharEquals(pattern[pIndex], value[vIndex], ignoreCase)))
            {
                pIndex++;
                vIndex++;
            }
            else if (pIndex < pattern.Length && pattern[pIndex] == '*')
            {
                starIndex = pIndex;
                matchIndex = vIndex;
                pIndex++;
            }
            else if (starIndex != -1)
            {
                pIndex = starIndex + 1;
                matchIndex++;
                vIndex = matchIndex;
            }
            else
            {
                return false;
            }
        }

        while (pIndex < pattern.Length && pattern[pIndex] == '*')
        {
            pIndex++;
        }

        return pIndex == pattern.Length;
    }

    private static bool CharEquals(char a, char b, bool ignoreCase)
    {
        return ignoreCase
            ? char.ToUpperInvariant(a) == char.ToUpperInvariant(b)
            : a == b;
    }

    private enum ComparisonKind
    {
        Equal,
        NotEqual,
        LessThan,
        LessThanOrEqual,
        GreaterThan,
        GreaterThanOrEqual
    }

    private closed record class ConditionOperator(bool IsNegated);

    private sealed record StringConditionOperator(bool Wildcard, bool IgnoreCase, bool IsNegated)
        : ConditionOperator(IsNegated);

    private sealed record IpConditionOperator(bool IsNegated)
        : ConditionOperator(IsNegated);

    private sealed record BoolConditionOperator()
        : ConditionOperator(IsNegated: false);

    private sealed record NumericConditionOperator(ComparisonKind Kind, bool IsNegated)
        : ConditionOperator(IsNegated);

    private sealed record DateConditionOperator(ComparisonKind Kind)
        : ConditionOperator(IsNegated: false);

    private sealed record ArnConditionOperator(bool Wildcard)
        : ConditionOperator(IsNegated: false);
}
