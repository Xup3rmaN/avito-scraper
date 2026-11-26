using System.Globalization;
using System.Text.Json;

namespace AvitoMap.Core.Model;

/// <summary>
/// Один отзыв о продавце. Имени автора нет намеренно: для того, чтобы понять,
/// что в нише покупают, оно не нужно, а хранить чужие имена незачем.
/// </summary>
/// <param name="Deal">«Сделка состоялась» — отзыв по настоящей покупке, а не по переписке.</param>
/// <param name="Item">Что купили — название объявления, по которому прошла сделка.</param>
public sealed record SellerReview(long Date, int? Score, string Role, bool Deal, string Item, string Text);

/// <summary>
/// Профиль продавца со страницы Авито: рейтинг, сколько объявлений активно и
/// сколько закрыто, и последние отзывы.
///
/// Отзыв на Авито оставляют только после сделки, поэтому отзывы — почти прямой
/// счётчик продаж: по ним видно, что в нише покупают и как часто.
/// </summary>
public sealed record SellerProfile(
    double? Rating,
    int? ReviewCount,
    int? Active,
    int? Completed,
    string Since,
    long FetchedAt,
    IReadOnlyList<SellerReview> Reviews)
{
    private static readonly string[] Months =
        ["января", "февраля", "марта", "апреля", "мая", "июня", "июля", "августа", "сентября", "октября", "ноября", "декабря"];

    /// <summary>
    /// «вчера», «сегодня», «19 октября», «5 октября 2025» → миллисекунды полудня
    /// того дня по местному времени. Без года — этот год, а если так выходит
    /// будущее, то прошлый: в октябре «5 декабря» — это прошлый декабрь.
    /// </summary>
    public static long? ParseDate(string text, long nowMs)
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(nowMs).ToLocalTime();
        var t = text.Trim().ToLowerInvariant();
        DateTimeOffset Noon(DateTime d) => new(d.Date.AddHours(12), now.Offset);

        if (t.StartsWith("сегодня", StringComparison.Ordinal)) return Noon(now.Date).ToUnixTimeMilliseconds();
        if (t.StartsWith("вчера", StringComparison.Ordinal)) return Noon(now.Date.AddDays(-1)).ToUnixTimeMilliseconds();

        var parts = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !int.TryParse(parts[0], out var day)) return null;
        var month = Array.IndexOf(Months, parts[1]) + 1;
        if (month == 0) return null;

        var year = parts.Length > 2 && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var y) ? y : now.Year;
        if (day < 1 || day > DateTime.DaysInMonth(year, month)) return null;
        var date = new DateTime(year, month, day);
        if (parts.Length <= 2 && date > now.Date) date = date.AddYears(-1);
        return Noon(date).ToUnixTimeMilliseconds();
    }

    /// <summary>
    /// Что вернул скрипт страницы профиля (см. окно программы). Null — не та
    /// страница; Blocked — проверка «вы не робот».
    /// </summary>
    public static (SellerProfile? Profile, bool Blocked) FromPage(string? scriptResult, long nowMs)
    {
        if (string.IsNullOrWhiteSpace(scriptResult)) return (null, false);
        try
        {
            var json = scriptResult;
            using (var outer = JsonDocument.Parse(json))
                if (outer.RootElement.ValueKind == JsonValueKind.String) json = outer.RootElement.GetString() ?? "";

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            if (root.TryGetProperty("blocked", out var b) && b.ValueKind == JsonValueKind.True) return (null, true);

            var reviews = new List<SellerReview>();
            if (root.TryGetProperty("reviews", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in list.EnumerateArray())
                {
                    // «6 октября · Покупатель»
                    var subtitle = S(r, "subtitle").Split('·', StringSplitOptions.TrimEntries);
                    if (ParseDate(subtitle[0], nowMs) is not { } date) continue;
                    var stage = S(r, "stage");
                    var item = S(r, "item");
                    if (item.Length == 0 && stage.Contains('·')) item = stage[(stage.IndexOf('·') + 1)..].Trim();
                    reviews.Add(new SellerReview(date,
                        int.TryParse(S(r, "score"), out var score) ? score : null,
                        subtitle.Length > 1 ? subtitle[1] : "",
                        stage.Contains("Сделка состоялась", StringComparison.OrdinalIgnoreCase),
                        item, S(r, "text").Trim()));
                }
            }

            var rating = double.TryParse(S(root, "rating").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var rt) ? rt : (double?)null;
            var count = AdDetail.Count(S(root, "summary"));
            if (rating is null && count is null && reviews.Count == 0) return (null, false);
            return (new SellerProfile(rating, count, AdDetail.Count(S(root, "active")), AdDetail.Count(S(root, "completed")),
                S(root, "since").Trim(), nowMs, reviews), false);
        }
        catch (JsonException)
        {
            return (null, false);
        }
    }
}
