using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AvitoMap.Core.Model;

namespace AvitoMap.Core.Ai;

/// <summary>
/// Разбор отзывов покупателей нейросетью: за что хвалят, на что жалуются,
/// что берут.
///
/// Числа по отзывам программа считает сама — сколько, когда, какие оценки.
/// А прочесть сто отзывов и сказать «в половине хвалят быструю доставку, а
/// жалуются на царапины, которые не показали на фото» может только модель.
/// Это и есть ответ на вопрос, что в нише заходит, — словами покупателей.
/// </summary>
public static class ReviewBrief
{
    public const int MaxReviews = 150;

    public const string SystemPrompt =
        """
        Ты помогаешь человеку, который думает продавать на Авито в этой нише,
        понять покупателей. Отвечай по-русски.

        Тебе дали отзывы покупателей о продавцах ниши: дата, оценка, что
        купили, текст. Отзыв на Авито оставляют только после сделки, так что это
        голоса настоящих покупателей.

        Найди, что повторяется:
        - за что хвалят — что делает сделку удачной (скорость, честное описание,
          проверка при покупке, гарантия, упаковка, цена…);
        - на что жалуются — что портит сделку;
        - что именно берут — какие товары или услуги ниши встречаются чаще;
        - один-два совета тому, кто заходит продавать: что делать с первого
          объявления, чтобы получать хорошие отзывы.

        Правила:
        - Только то, что есть в отзывах. Не выдумывай и не обобщай с одного отзыва.
        - count — сколько отзывов говорят об этом, по твоему подсчёту.
        - quotes — одна-две короткие цитаты из отзывов дословно, до 120 знаков.
        - Если недовольных отзывов почти нет, так и скажи в summary, а не
          выдумывай жалобы.
        - Без markdown внутри полей.

        Один объект JSON и ничего кроме него:

        {
          "summary": "2–3 предложения: что покупатели здесь ценят и чего боятся",
          "praise": [{"point": "быстро и честно описано", "count": 12, "quotes": ["всё как в описании"]}],
          "complaints": [{"point": "скрытые дефекты", "count": 3, "quotes": ["царапины не показали"]}],
          "sells": ["iPhone 13 128 ГБ б/у", "..."],
          "advice": "что делать новичку, чтобы получать хорошие отзывы"
        }
        """;

    public static string Build(string market, IReadOnlyList<SellerReview> reviews, bool nicheOnly)
    {
        var text = new StringBuilder();
        text.AppendLine($"Ниша: «{market}»");
        text.AppendLine(nicheOnly
            ? $"Отзывов на товары этой ниши: {reviews.Count}."
            : $"Отзывов на товары именно этой ниши мало, поэтому здесь все отзывы продавцов ниши: {reviews.Count}.");
        text.AppendLine();
        text.AppendLine("дата | оценка | что купили | отзыв");
        foreach (var r in reviews.OrderByDescending(r => r.Date).Take(MaxReviews))
        {
            var date = DateTimeOffset.FromUnixTimeMilliseconds(r.Date).ToLocalTime().ToString("dd.MM.yyyy");
            var body = string.Join(' ', r.Text.Split((char[])['\n', '\r', '|'], StringSplitOptions.RemoveEmptyEntries));
            if (body.Length > 400) body = body[..400] + "…";
            text.AppendLine($"{date} | {r.Score?.ToString() ?? "—"}★ | {r.Item} | {body}");
        }
        return text.ToString();
    }
}

public sealed record ReviewPoint(string Point, int Count, IReadOnlyList<string> Quotes);

public sealed record ReviewFinding(
    string Summary,
    IReadOnlyList<ReviewPoint> Praise,
    IReadOnlyList<ReviewPoint> Complaints,
    IReadOnlyList<string> Sells,
    string Advice)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    public string ToJson() => JsonSerializer.Serialize(this);

    /// <summary>Ответ модели, во что бы он ни был завёрнут; null — не разобрался.</summary>
    public static ReviewFinding? Read(string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return null;
        var start = answer.IndexOf('{');
        var end = answer.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            var p = JsonSerializer.Deserialize<Payload>(answer[start..(end + 1)], Options);
            if (p is null) return null;
            static List<ReviewPoint> Points(List<PointPayload>? list) =>
                [.. (list ?? []).Where(x => !string.IsNullOrWhiteSpace(x.Point)).Select(x => new ReviewPoint(x.Point!, x.Count ?? 0, x.Quotes ?? []))];
            var found = new ReviewFinding(p.Summary ?? "", Points(p.Praise), Points(p.Complaints), p.Sells ?? [], p.Advice ?? "");
            return found.Summary.Length > 0 || found.Praise.Count > 0 || found.Complaints.Count > 0 ? found : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record Payload(string? Summary, List<PointPayload>? Praise, List<PointPayload>? Complaints, List<string>? Sells, string? Advice);

    private sealed record PointPayload(string? Point, int? Count, List<string>? Quotes);
}
