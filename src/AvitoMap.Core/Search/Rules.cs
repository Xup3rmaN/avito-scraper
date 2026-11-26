using System.Text.RegularExpressions;
using AvitoMap.Core.Model;

namespace AvitoMap.Core.Search;

/// <summary>
/// Отсев объявлений по правилам поиска.
///
/// Отсеянное не выбрасывается: оно хранится и рисуется на карте бледным, если
/// попросить. Правило, которое прячет половину выдачи, должно быть видно, а не
/// действовать молча.
/// </summary>
public static partial class Rules
{
    [GeneratedRegex("[a-zа-я0-9]+")]
    private static partial Regex Word();

    public static string Normalise(string text) => text.ToLowerInvariant().Replace('ё', 'е');

    public static List<string> Words(string text) =>
        Word().Matches(Normalise(text)).Select(m => m.Value).ToList();

    /// <summary>
    /// Слово или фраза из правила встречается в тексте.
    ///
    /// Совпадение по началу слова: «айфон» находит «айфона», а «13» не находит
    /// «130» — числа сравниваются целиком. Фраза ищется подряд.
    /// </summary>
    public static bool Has(IReadOnlyList<string> words, string term)
    {
        var parts = Words(term);
        if (parts.Count == 0) return true;

        for (var i = 0; i + parts.Count <= words.Count; i++)
        {
            var all = true;
            for (var j = 0; j < parts.Count && all; j++)
            {
                var part = parts[j];
                all = part.All(char.IsDigit) ? words[i + j] == part : words[i + j].StartsWith(part, StringComparison.Ordinal);
            }
            if (all) return true;
        }
        return false;
    }

    /// <summary>Почему объявление не подходит, или null, если подходит.</summary>
    public static string? RejectReason(SearchSpec spec, Ad ad, long nowMs)
    {
        if (spec.MinPrice is { } min && (ad.Price is null || ad.Price < min)) return "цена ниже минимума";
        if (spec.MaxPrice is { } max && ad.Price is { } price && price > max) return "цена выше максимума";

        var title = Words(ad.Title);
        foreach (var term in spec.Include)
            if (!Has(title, term)) return $"в заголовке нет «{term}»";
        foreach (var term in spec.Exclude)
            if (Has(title, term)) return $"в заголовке «{term}»";

        if (spec.ExcludeDescription.Count > 0)
        {
            var full = title.Concat(Words(ad.Description)).ToList();
            foreach (var term in spec.ExcludeDescription)
                if (Has(full, term)) return $"в описании «{term}»";
        }

        var seller = Normalise(ad.SellerName);
        var link = ad.SellerLink.ToLowerInvariant();
        foreach (var banned in spec.SellerBlacklist)
        {
            var b = Normalise(banned);
            if (b.Length > 0 && (b == seller || link.Contains(b, StringComparison.Ordinal))) return "продавец в чёрном списке";
        }

        if (spec.PrivateOnly && ad.IsCompany) return "компания";
        if (spec.SkipPromoted && ad.Promoted) return "продвинуто";
        if (spec.SkipReserved && ad.Reserved) return "зарезервировано";

        var ageHours = (nowMs - ad.SortTs) / 3_600_000.0;
        if (spec.OldestHours is { } oldest && ageHours > oldest) return "старше периода";
        if (spec.PeriodToHours is { } newest && ageHours < newest) return "новее периода";
        return null;
    }
}
