using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AvitoMap.Core.Model;

/// <summary>
/// То, что есть только на странице объявления: полное описание, просмотры,
/// дата и характеристики. Выдача отдаёт описание обрезанным до ~250 знаков и
/// просмотров не отдаёт вовсе.
///
/// Страницу открывает встроенный браузер, а не запрос из кода: на страницах
/// объявлений защита Авито строже, чем на выдаче, и запрос из кода получает
/// 439 там, где настоящий движок Edge проходит.
/// </summary>
public sealed partial record AdDetail(
    string Description,
    int? Views,
    int? ViewsToday,
    string Date,
    string Params,
    long FetchedAt,
    bool Closed = false)
{
    public string ToJson() => JsonSerializer.Serialize(this);

    public static AdDetail? FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<AdDetail>(json); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Просмотров в день за жизнь объявления — мерка спроса, как просмотры в
    /// день у роликов в NicheMap. Возраст — от оценки даты создания, а не от
    /// поднятия: поднятое объявление копило просмотры с самого начала.
    /// </summary>
    public double? ViewsPerDay(long createdMs, long nowMs) =>
        Views is { } v ? v / Math.Max(1, (nowMs - createdMs) / 86_400_000.0) : null;

    [GeneratedRegex(@"\d[\d\s ]*")]
    private static partial Regex Number();

    /// <summary>«1 234 просмотра» → 1234; «(+12 сегодня)» → 12.</summary>
    public static int? Count(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = Number().Match(text);
        if (!m.Success) return null;
        var digits = new string(m.Value.Where(char.IsDigit).ToArray());
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    /// <summary>
    /// Что вернул скрипт страницы. Движок отдаёт результат скрипта
    /// JSON-строкой, а иногда — строкой, внутри которой JSON: разворачиваем оба
    /// случая. Null — страница не та (проверка, ошибка, удалённое объявление).
    /// </summary>
    public static (AdDetail? Detail, bool Blocked) FromPage(string? scriptResult, long nowMs)
    {
        if (string.IsNullOrWhiteSpace(scriptResult)) return (null, false);
        var json = scriptResult;
        try
        {
            using var outer = JsonDocument.Parse(json);
            if (outer.RootElement.ValueKind == JsonValueKind.String) json = outer.RootElement.GetString() ?? "";
        }
        catch (JsonException)
        {
            return (null, false);
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string S(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            if (root.TryGetProperty("blocked", out var blocked) && blocked.ValueKind == JsonValueKind.True) return (null, true);

            // «Объявление снято с публикации» — его продали или сняли. Это не
            // пустая страница, а ответ: предложение ушло с рынка.
            if (root.TryGetProperty("closed", out var closed) && closed.ValueKind == JsonValueKind.True)
                return (new AdDetail("", null, null, "", "", nowMs, Closed: true), false);

            var description = S("description").Trim();
            var views = Count(S("views"));
            if (description.Length == 0 && views is null) return (null, false);
            return (new AdDetail(description, views, Count(S("today")), S("date").Trim(' ', '·', ' '), S("params").Trim(), nowMs), false);
        }
        catch (JsonException)
        {
            return (null, false);
        }
    }
}
