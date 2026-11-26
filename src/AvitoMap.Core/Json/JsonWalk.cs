using System.Text.Json;

namespace AvitoMap.Core.Json;

/// <summary>
/// Безопасный спуск по JSON: отсутствующий ключ — это null, а не исключение.
/// Ответы Авито и нейросетей меняют форму без предупреждения, и разбор
/// должен переживать это, а не падать.
/// </summary>
public static class JsonWalk
{
    public static JsonElement? At(JsonElement node, params string[] path)
    {
        var current = node;
        foreach (var key in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(key, out var next))
                return null;
            current = next;
        }
        return current;
    }

    public static string? StringAt(JsonElement node, params string[] path) =>
        At(node, path) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;

    public static long? LongAt(JsonElement node, params string[] path) =>
        At(node, path) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var v) ? v : null;

    public static double? DoubleAt(JsonElement node, params string[] path) =>
        At(node, path) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : null;

    public static bool BoolAt(JsonElement node, params string[] path) =>
        At(node, path) is { ValueKind: JsonValueKind.True };

    public static IEnumerable<JsonElement> Array(JsonElement node, params string[] path) =>
        At(node, path) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];

    /// <summary>Все объекты дерева, сверху вниз — для поиска без жёсткого пути.</summary>
    public static IEnumerable<JsonElement> Objects(JsonElement node, int depth = 0)
    {
        if (depth > 12) yield break;
        if (node.ValueKind == JsonValueKind.Object)
        {
            yield return node;
            foreach (var property in node.EnumerateObject())
                foreach (var inner in Objects(property.Value, depth + 1))
                    yield return inner;
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
                foreach (var inner in Objects(item, depth + 1))
                    yield return inner;
        }
    }
}
