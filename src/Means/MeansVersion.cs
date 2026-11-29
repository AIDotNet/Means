using System.Reflection;

namespace Means;

internal static class MeansVersion
{
    public static string Current { get; } = Resolve(typeof(MeansVersion).Assembly);

    internal static string Resolve(Assembly assembly)
    {
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plusIndex = informational.IndexOf('+');
            return plusIndex >= 0 ? informational[..plusIndex] : informational;
        }

        return assembly.GetName().Version?.ToString() ?? "0.0.0000";
    }
}
