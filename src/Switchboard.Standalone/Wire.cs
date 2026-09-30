using System.Text.Json;

namespace Switchboard.Standalone;

public sealed class BridgeException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

internal static class Wire
{
    public static string RequiredString(JsonElement parent, string name, bool allowEmpty = false)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String ||
            (!allowEmpty && string.IsNullOrWhiteSpace(value.GetString())))
            throw new BridgeException("invalid_protocol", "Required string field is missing or invalid: " + name);
        return value.GetString()!;
    }
    public static void UniqueProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new BridgeException("invalid_protocol", "Duplicate JSON property");
                UniqueProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) UniqueProperties(item);
    }
    public static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);
}
