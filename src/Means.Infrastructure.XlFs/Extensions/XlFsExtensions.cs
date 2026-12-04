using System.Text.Json;

namespace Means.Infrastructure.XlFs;

/// <summary>
/// C# 15 extension indexers for XlFs disk lookups and legacy JSON record parsing.
/// </summary>
internal static class XlFsExtensions
{
    extension(IReadOnlyList<XlDisk> disks)
    {
        public XlDisk? this[string diskId]
        {
            get
            {
                foreach (var disk in disks)
                {
                    if (string.Equals(disk.DiskId, diskId, StringComparison.Ordinal))
                    {
                        return disk;
                    }
                }

                return null;
            }
        }
    }

    extension(JsonElement element)
    {
        public JsonElement? this[ReadOnlySpan<string> names]
        {
            get
            {
                foreach (var name in names)
                {
                    if (element.TryGetProperty(name, out var value)
                        && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    {
                        return value;
                    }
                }

                return null;
            }
        }
    }
}
