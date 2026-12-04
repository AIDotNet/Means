using System.Text.Json;
using System.Xml.Linq;

namespace Means.Internal;

internal static class ClientExtensions
{
    extension(HttpResponseMessage response)
    {
        public string? this[string headerName]
        {
            get
            {
                if (response.Headers.TryGetValues(headerName, out var values))
                {
                    return values.FirstOrDefault();
                }

                return response.Content is not null && response.Content.Headers.TryGetValues(headerName, out values)
                    ? values.FirstOrDefault()
                    : null;
            }
        }
    }

    extension(XElement element)
    {
        public XElement? this[string localName] =>
            element.Elements().FirstOrDefault(child => string.Equals(child.Name.LocalName, localName, StringComparison.Ordinal));
    }

    extension(JsonElement element)
    {
        public JsonElement? this[string propertyName]
        {
            get
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                foreach (var property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                    {
                        return property.Value;
                    }
                }

                return null;
            }
        }
    }
}
