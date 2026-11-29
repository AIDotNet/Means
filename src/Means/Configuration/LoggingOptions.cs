namespace Means.Configuration;

public sealed class LoggingOptions
{
    public const string TextFormat = "Text";
    public const string JsonFormat = "Json";

    public string Format { get; set; } = TextFormat;

    public bool IncludeScopes { get; set; } = true;

    public bool LogRequests { get; set; } = true;

    public bool UseUtcTimestamp { get; set; } = true;

    public bool IsJsonFormat => string.Equals(Format?.Trim(), JsonFormat, StringComparison.OrdinalIgnoreCase);
}
