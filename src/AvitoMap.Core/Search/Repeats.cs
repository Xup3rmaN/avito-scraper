using System.Text.RegularExpressions;
using AvitoMap.Core.Model;

namespace AvitoMap.Core.Search;

/// <summary>
/// Одно предложение продавца — одно объявление.
///
/// Продавец выставляет одну услугу или товар пачкой: в двадцати городах, с
/// одним заголовком и одной ценой, одной секундой. На карте это стопка точек
/// друг на друге, в медиане — двадцать голосов за одну цену, а в лимите на
/// продавца — все его пять мест. Повтор отсеивается до лимита, чтобы места
/// доставались разным предложениям, а не копиям.
///
/// Повтор — у того же продавца (<see cref="SellerLimit.Key"/>) и одно из двух:
/// <list type="bullet">
/// <item>тот же заголовок и та же цена — один товар в разных городах;</item>
/// <item>вышло или поднято в пределах десяти минут от принятого, с тем же
/// заголовком или той же ценой — пачка, выставленная разом.</item>
/// </list>
/// Остаётся первое в порядке выдачи. Частник без имени и ссылки ни с кем не
/// сравнивается: неизвестно, тот же ли это человек.
/// </summary>
public sealed partial class Repeats(bool active)
{
    public const string Reason = "повтор объявления продавца";
    private const long Window = 10 * 60_000;

    private readonly Dictionary<string, List<(string Title, long? Price, long Ts, long Id)>> _kept = new(StringComparer.Ordinal);

    public bool Active { get; } = active;

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex Separators();

    /// <summary>Заголовок без регистра, ё и знаков: «iPhone 13, 128 ГБ» и «iphone 13 128 гб» — одно.</summary>
    public static string Title(string title) =>
        Separators().Replace(Rules.Normalise(title), " ").Trim();

    /// <summary>Учесть уже принятое объявление, не спрашивая.</summary>
    public void Seed(Ad ad)
    {
        if (SellerLimit.Key(ad) is { } key) Kept(key).Add((Title(ad.Title), ad.Price, ad.SortTs, ad.Id));
    }

    /// <summary>Повтор ли это уже принятого. Принятое в первый раз запоминается.</summary>
    public bool IsRepeat(Ad ad)
    {
        if (!Active || SellerLimit.Key(ad) is not { } key) return false;
        var kept = Kept(key);
        var title = Title(ad.Title);
        foreach (var k in kept)
        {
            if (k.Id == ad.Id) return false;
            var sameTitle = k.Title == title;
            var samePrice = k.Price == ad.Price;
            var together = Math.Abs(k.Ts - ad.SortTs) <= Window;
            if ((sameTitle && samePrice) || (together && (sameTitle || samePrice))) return true;
        }
        kept.Add((title, ad.Price, ad.SortTs, ad.Id));
        return false;
    }

    private List<(string Title, long? Price, long Ts, long Id)> Kept(string key)
    {
        if (!_kept.TryGetValue(key, out var list)) _kept[key] = list = [];
        return list;
    }
}
