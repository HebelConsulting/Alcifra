using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// The wire shape of a notification's structured system-text arguments (#2472) inside an offline copy: a list of
/// <c>{ name, value }</c> pairs, the same shape the API resource and the offline responder send, so the one client
/// parser reads live and offline rows alike.
/// </summary>
internal static class SystemArgumentsWire
{
    public static IReadOnlyDictionary<string, string>? Read(JsonElement row)
    {
        if (!row.TryGetProperty("systemArguments", out var arguments) || arguments.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var argument in arguments.EnumerateArray())
        {
            if (argument.ValueKind == JsonValueKind.Object
                && argument.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                && argument.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String)
            {
                map[name.GetString()!] = value.GetString() ?? string.Empty;
            }
        }

        return map.Count > 0 ? map : null;
    }

    public static object? Wire(IReadOnlyDictionary<string, string>? arguments) =>
        arguments is { Count: > 0 }
            ? arguments.Select(pair => new { name = pair.Key, value = pair.Value }).ToArray()
            : null;
}
