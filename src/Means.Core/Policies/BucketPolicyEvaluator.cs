using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Means.Core;

/// <summary>
/// Evaluates AWS-style policy documents for bucket policies, access-key policies,
/// IAM user/role policies, STS trust policies, and Condition blocks.
/// </summary>
public sealed class BucketPolicyEvaluator
{
    public PolicyDecision Evaluate(string? policyJson, string action, string bucketName, string? key, string? principal)
    {
        return Evaluate(policyJson, action, bucketName, key, principal, PolicyPrincipalMode.Bucket, context: null);
    }

    public PolicyDecision Evaluate(
        string? policyJson,
        string action,
        string? bucketName,
        string? key,
        string? principal,
        PolicyEvaluationContext? context)
    {
        return Evaluate(policyJson, action, bucketName, key, principal, PolicyPrincipalMode.Bucket, context);
    }

    public PolicyDecision Evaluate(
        string? policyJson,
        string action,
        string? bucketName,
        string? key,
        string? principal,
        PolicyPrincipalMode principalMode)
    {
        return Evaluate(policyJson, action, bucketName, key, principal, principalMode, context: null);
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
                return EvaluateStatement(statements, action, bucketName, key, principal, principalMode, context);
            }

            var decision = PolicyDecision.Neutral;
            if (statements.ValueKind != JsonValueKind.Array)
            {
                return decision;
            }

            foreach (var statement in statements.EnumerateArray())
            {
                var statementDecision = EvaluateStatement(statement, action, bucketName, key, principal, principalMode, context);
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
                return EvaluateStatementForArn(statements, action, resourceArn, principal, principalMode, context);
            }

            var decision = PolicyDecision.Neutral;
            if (statements.ValueKind != JsonValueKind.Array)
            {
                return decision;
            }

            foreach (var statement in statements.EnumerateArray())
            {
                var statementDecision = EvaluateStatementForArn(statement, action, resourceArn, principal, principalMode, context);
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
        string? bucketName,
        string? key,
        string? principal,
        PolicyPrincipalMode principalMode,
        PolicyEvaluationContext? context)
    {
        if (!MatchesEffect(statement, out var effect)
            || !MatchesAction(statement, action)
            || !MatchesPrincipal(statement, principal, principalMode, context)
            || !MatchesResource(statement, bucketName, key)
            || !MatchesCondition(statement, context))
        {
            return PolicyDecision.Neutral;
        }

        return effect.Equals("Deny", StringComparison.OrdinalIgnoreCase)
            ? PolicyDecision.Deny
            : PolicyDecision.Allow;
    }

    private static PolicyDecision EvaluateStatementForArn(
        JsonElement statement,
        string action,
        string? resourceArn,
        string? principal,
        PolicyPrincipalMode principalMode,
        PolicyEvaluationContext? context)
    {
        if (!MatchesEffect(statement, out var effect)
            || !MatchesAction(statement, action)
            || !MatchesPrincipal(statement, principal, principalMode, context)
            || !MatchesArnResource(statement, resourceArn)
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

    private static bool MatchesResource(JsonElement statement, string? bucketName, string? key)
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

        foreach (var keyProperty in keyMap.EnumerateObject())
        {
            var expectedValues = EnumerateConditionValues(keyProperty.Value).ToArray();
            if (expectedValues.Length == 0)
            {
                return false;
            }

            if (context is null || !context.TryGetValue(keyProperty.Name, out var actualValue))
            {
                if (ifExists)
                {
                    continue;
                }

                return false;
            }

            if (!EvaluateConditionValues(operatorName, actualValue, expectedValues))
            {
                return false;
            }
        }

        return true;
    }

    private static bool EvaluateConditionValues(string operatorName, string actualValue, string[] expectedValues)
    {
        if (IsNegatedOperator(operatorName))
        {
            // Negated operators require the actual value to satisfy the condition against ALL expected values.
            return expectedValues.All(expected => EvaluateSingleCondition(operatorName, actualValue, expected));
        }

        // Positive operators succeed when ANY expected value matches.
        return expectedValues.Any(expected => EvaluateSingleCondition(operatorName, actualValue, expected));
    }

    private static bool IsNegatedOperator(string operatorName)
    {
        return operatorName.Equals("StringNotEquals", StringComparison.OrdinalIgnoreCase)
            || operatorName.Equals("StringNotLike", StringComparison.OrdinalIgnoreCase)
            || operatorName.Equals("NotIpAddress", StringComparison.OrdinalIgnoreCase)
            || operatorName.Equals("NumericNotEquals", StringComparison.OrdinalIgnoreCase);
    }

    private static bool EvaluateSingleCondition(string operatorName, string actual, string expected)
    {
        switch (operatorName.ToLowerInvariant())
        {
            case "stringequals":
                return string.Equals(actual, expected, StringComparison.Ordinal);

            case "stringnotequals":
                return !string.Equals(actual, expected, StringComparison.Ordinal);

            case "stringequalsignorecase":
                return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

            case "stringlike":
                return WildcardMatches(expected, actual, ignoreCase: false, supportQuestionMark: true);

            case "stringnotlike":
                return !WildcardMatches(expected, actual, ignoreCase: false, supportQuestionMark: true);

            case "ipaddress":
                return MatchesIpAddress(actual, expected);

            case "notipaddress":
                return TryParseNormalizedIp(actual, out _) && !MatchesIpAddress(actual, expected);

            case "bool":
                return bool.TryParse(actual, out var actualBool)
                    && bool.TryParse(expected, out var expectedBool)
                    && actualBool == expectedBool;

            case "numericequals":
                return TryParseDecimal(actual, out var numEqA)
                    && TryParseDecimal(expected, out var numEqE)
                    && numEqA == numEqE;

            case "numericnotequals":
                return TryParseDecimal(actual, out var numNeA)
                    && TryParseDecimal(expected, out var numNeE)
                    && numNeA != numNeE;

            case "numericlessthan":
                return TryParseDecimal(actual, out var numLtA)
                    && TryParseDecimal(expected, out var numLtE)
                    && numLtA < numLtE;

            case "numericlessthanequals":
                return TryParseDecimal(actual, out var numLteA)
                    && TryParseDecimal(expected, out var numLteE)
                    && numLteA <= numLteE;

            case "numericgreaterthan":
                return TryParseDecimal(actual, out var numGtA)
                    && TryParseDecimal(expected, out var numGtE)
                    && numGtA > numGtE;

            case "numericgreaterthanequals":
                return TryParseDecimal(actual, out var numGteA)
                    && TryParseDecimal(expected, out var numGteE)
                    && numGteA >= numGteE;

            case "dateequals":
                return TryParseDate(actual, out var dateEqA)
                    && TryParseDate(expected, out var dateEqE)
                    && dateEqA == dateEqE;

            case "datelessthan":
                return TryParseDate(actual, out var dateLtA)
                    && TryParseDate(expected, out var dateLtE)
                    && dateLtA < dateLtE;

            case "datelessthanequals":
                return TryParseDate(actual, out var dateLteA)
                    && TryParseDate(expected, out var dateLteE)
                    && dateLteA <= dateLteE;

            case "dategreaterthan":
                return TryParseDate(actual, out var dateGtA)
                    && TryParseDate(expected, out var dateGtE)
                    && dateGtA > dateGtE;

            case "dategreaterthanequals":
                return TryParseDate(actual, out var dateGteA)
                    && TryParseDate(expected, out var dateGteE)
                    && dateGteA >= dateGteE;

            case "arnequals":
                return MatchesArn(actual, expected, wildcard: false);

            case "arnlike":
                return MatchesArn(actual, expected, wildcard: true);

            default:
                // Fail closed on unknown operators.
                return false;
        }
    }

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
}
