using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AvitoMap.Core.Json;
using AvitoMap.Core.Model;

namespace AvitoMap.Core.Sources.Avito;

/// <param name="Redirect">
/// Поиск без категории Авито отвечает не HTTP-редиректом, а страницей, внутри
/// которой сказано «на самом деле ищи вот здесь». Без перехода выдача пуста.
/// </param>
public sealed record AvitoPage(
    IReadOnlyList<Ad> Ads,
    string? Redirect = null,
    long? Total = null,
    string? NextUrl = null)
{
    public static AvitoPage Empty { get; } = new([]);
}

/// <summary>
/// Разбор страницы выдачи.
///
/// Страница — React-приложение, и всё, что она показывает, приезжает внутри
/// неё одним JSON: <c>&lt;script type="mime/invalid" data-mfe-state="true"&gt;</c>.
/// Каталог ищется рекурсивным спуском, а не по жёсткому пути
/// <c>loaderData.data.catalog.items</c>: структура меняется несколько раз в
/// год, а словарь с ключом <c>catalog</c> и списком <c>items</c> переживает
/// эти перестройки. Старый формат <c>window.__initialData__</c> — запасной.
/// </summary>
public static partial class AvitoParser
{
    public const string Base = "https://www.avito.ru";

    [GeneratedRegex("<script[^>]*data-mfe-state[^>]*>(.*?)</script>", RegexOptions.Singleline)]
    private static partial Regex MfeState();

    [GeneratedRegex("window\\.__initialData__\\s*=\\s*\"(.*?)\"\\s*;?\\s*</script>", RegexOptions.Singleline)]
    private static partial Regex InitialData();

    [GeneratedRegex("\\D")]
    private static partial Regex NotDigit();

    public static AvitoPage Parse(string html)
    {
        using var document = LoadState(html);
        if (document is null) return AvitoPage.Empty;
        var root = document.RootElement;

        var data = JsonWalk.At(root, "loaderData", "data") ?? root;
        if (JsonWalk.BoolAt(data, "redirected") && JsonWalk.StringAt(data, "url") is { } url)
            return AvitoPage.Empty with { Redirect = Absolute(url) };

        foreach (var node in JsonWalk.Objects(root))
        {
            if (JsonWalk.At(node, "catalog", "items") is not { ValueKind: JsonValueKind.Array } items) continue;

            var ads = items.EnumerateArray().Select(ParseItem).OfType<Ad>().ToList();
            var next = JsonWalk.StringAt(node, "catalog", "pager", "next");
            return new AvitoPage(
                ads,
                Total: JsonWalk.LongAt(node, "count") ?? JsonWalk.LongAt(node, "totalCount"),
                NextUrl: next is null ? null : Absolute(next));
        }

        return AvitoPage.Empty;
    }

    /// <summary>Страница-заглушка файрвола вместо выдачи.</summary>
    public static bool LooksBlocked(string html)
    {
        var head = html.Length > 30000 ? html[..30000] : html;
        return (head.Contains("firewall", StringComparison.Ordinal) && !html.Contains("data-mfe-state", StringComparison.Ordinal))
               || head.Contains("Доступ ограничен", StringComparison.Ordinal);
    }

    private static JsonDocument? LoadState(string html)
    {
        if (MfeState().Match(html) is { Success: true } m)
        {
            try { return JsonDocument.Parse(WebUtility.HtmlDecode(m.Groups[1].Value)); }
            catch (JsonException) { }
        }
        if (InitialData().Match(html) is { Success: true } old)
        {
            try { return JsonDocument.Parse(Uri.UnescapeDataString(old.Groups[1].Value)); }
            catch (JsonException) { }
        }
        return null;
    }

    public static string Absolute(string path) =>
        path.StartsWith("http", StringComparison.Ordinal) ? path : Base + (path.StartsWith('/') ? path : "/" + path);

    /// <summary>Компоненты карточки (<c>iva</c>) по имени: seller-info, badgebar, geo…</summary>
    private static Dictionary<string, JsonElement> Steps(JsonElement raw)
    {
        var found = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (JsonWalk.At(raw, "iva") is not { ValueKind: JsonValueKind.Object } iva) return found;

        foreach (var group in iva.EnumerateObject())
        {
            if (group.Value.ValueKind != JsonValueKind.Array) continue;
            foreach (var step in group.Value.EnumerateArray())
            {
                var name = JsonWalk.StringAt(step, "componentData", "component");
                if (name is not null && !found.ContainsKey(name) && JsonWalk.At(step, "payload") is { } payload)
                    found[name] = payload;
            }
        }
        return found;
    }

    private static IEnumerable<string> Badges(Dictionary<string, JsonElement> steps, string name) =>
        steps.TryGetValue(name, out var payload)
            ? JsonWalk.Array(payload, "badges").Select(b => JsonWalk.StringAt(b, "title")).OfType<string>()
            : [];

    public static Ad? ParseItem(JsonElement raw)
    {
        if ((JsonWalk.StringAt(raw, "type") ?? "item") != "item") return null;
        if (JsonWalk.LongAt(raw, "id") is not { } id || JsonWalk.LongAt(raw, "sortTimeStamp") is not { } ts) return null;

        var steps = Steps(raw);
        var seller = steps.GetValueOrDefault("seller-info");
        var hasSeller = seller.ValueKind == JsonValueKind.Object;
        var rating = hasSeller && JsonWalk.At(seller, "rating") is { ValueKind: JsonValueKind.Object } r
            ? r
            : JsonWalk.At(raw, "rating") ?? default;

        var geo = steps.TryGetValue("geo", out var g) && JsonWalk.At(g, "geoForItems") is { ValueKind: JsonValueKind.Object } gi
            ? gi
            : JsonWalk.At(raw, "geo") ?? default;
        var metro = "";
        if (geo.ValueKind == JsonValueKind.Object && JsonWalk.Array(geo, "geoReferences").FirstOrDefault() is { ValueKind: JsonValueKind.Object } reference)
            metro = ((JsonWalk.StringAt(reference, "content") ?? "") + (JsonWalk.StringAt(reference, "after") ?? "")).Trim();

        var images = new List<string>();
        foreach (var image in JsonWalk.Array(raw, "images"))
        {
            var best = JsonWalk.StringAt(image, "636x636") ?? JsonWalk.StringAt(image, "472x472")
                       ?? (image.ValueKind == JsonValueKind.Object
                           ? image.EnumerateObject().Select(p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null).FirstOrDefault(s => s is not null)
                           : null);
            if (best is not null) images.Add(best);
        }

        var profileLink = hasSeller ? JsonWalk.StringAt(seller, "profile", "link") : null;
        var priceValue = JsonWalk.DoubleAt(raw, "priceDetailed", "value");

        return new Ad(
            Id: id,
            Title: JsonWalk.StringAt(raw, "title") ?? "",
            Url: Absolute((JsonWalk.StringAt(raw, "urlPath") ?? "").Split('?')[0]),
            Price: priceValue is { } p ? (long)p : null,
            SortTs: ts,
            Category: JsonWalk.StringAt(raw, "category", "name") ?? "",
            Location: JsonWalk.StringAt(raw, "location", "name") ?? JsonWalk.StringAt(raw, "addressDetailed", "locationName") ?? "",
            Metro: metro,
            SellerName: hasSeller ? JsonWalk.StringAt(seller, "profile", "title") ?? "" : "",
            SellerLink: profileLink is null ? "" : Absolute(profileLink.Split('?')[0]),
            SellerRating: rating.ValueKind == JsonValueKind.Object ? JsonWalk.DoubleAt(rating, "score") : null,
            SellerReviews: rating.ValueKind == JsonValueKind.Object ? Count(JsonWalk.StringAt(rating, "summary")) : null,
            IsCompany: steps.TryGetValue("text", out var line) && JsonWalk.StringAt(line, "value") == "Компания",
            Condition: steps.TryGetValue("auto-params", out var cond) ? JsonWalk.StringAt(cond, "text") ?? "" : "",
            Promoted: steps.TryGetValue("vas", out var vas) && JsonWalk.Array(vas, "vas").Any(),
            Delivery: steps.ContainsKey("delivery") || JsonWalk.BoolAt(raw, "contacts", "delivery"),
            Reserved: JsonWalk.BoolAt(raw, "isReserved"),
            Description: steps.TryGetValue("description", out var d) ? JsonWalk.StringAt(d, "description") ?? "" : "",
            Badges: [.. Badges(steps, "badgebar"), .. Badges(steps, "seller-badgebar")],
            Images: images);
    }

    /// <summary>«2 517 отзывов» → 2517.</summary>
    internal static int? Count(string? summary)
    {
        if (string.IsNullOrEmpty(summary)) return null;
        var head = summary.Split("отз")[0];
        var digits = NotDigit().Replace(head, "");
        return int.TryParse(digits, out var n) ? n : null;
    }
}
