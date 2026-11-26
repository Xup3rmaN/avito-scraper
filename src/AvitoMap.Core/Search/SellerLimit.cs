using System.Text.RegularExpressions;
using AvitoMap.Core.Model;

namespace AvitoMap.Core.Search;

/// <summary>
/// Не больше N объявлений с одного продавца.
///
/// Магазины на Авито выставляют один товар десятками объявлений — это
/// разрешено и похоже на спам. Без лимита выдача «iphone 16 pro max» — это
/// в основном три магазина, и чтобы увидеть рынок, приходилось собирать
/// тысячу объявлений: потолок съедали копии. С лимитом первые страницы
/// выдачи дают картину рынка, а не ассортимент одного продавца.
///
/// Остаются первые N в порядке выдачи — то, что покупатель видит первым.
/// Остальные не выбрасываются, а отсеиваются с причиной: их видно по флажку
/// «показать отсеянные», и потолок «сколько искать» они не тратят.
/// </summary>
public sealed partial class SellerLimit(int max)
{
    private readonly Dictionary<string, HashSet<long>> _taken = new(StringComparer.Ordinal);

    public int Max { get; } = max;

    public bool Active => Max > 0;

    public string Reason => $"сверх {Max} объявлений продавца";

    /// <summary>
    /// Кто продавец.
    ///
    /// Компания — по названию, без хвоста после «|»: сеть выставляется с
    /// десятков профилей сразу. На живой выдаче «iphone 17 pro max» у
    /// «re:premium» было 53 профиля и 3714 объявлений, плюс филиалы вида
    /// «re:premium | Череповец», — лимит на профиль пропустил бы её 265 раз.
    ///
    /// Частник — по профилю: два разных «Александра» не один продавец. Без
    /// имени и ссылки сгруппировать не с кем — сам по себе, под лимит не
    /// попадает.
    /// </summary>
    ///
    /// Пометку «Компания» Авито показывает не у каждого объявления: у той же
    /// «re:premium» она стояла у одних и не стояла у других. Поэтому по
    /// названию группируется всякий продавец, чьё имя не похоже на личное, —
    /// а личное на Авито почти всегда одно слово: «Александр», «Покупатель».
    public static string? Key(Ad ad)
    {
        var name = ad.SellerName.Split('|')[0].Trim();
        if (name.Length > 0 && (ad.IsCompany || !Personal().IsMatch(name)))
            return "company:" + name.ToLowerInvariant();
        return ad.SellerLink.Length > 0 ? ad.SellerLink
            : ad.SellerName.Length > 0 ? "name:" + ad.SellerName.ToLowerInvariant()
            : null;
    }

    /// <summary>Учесть уже принятое объявление, не спрашивая.</summary>
    public void Seed(Ad ad)
    {
        if (Key(ad) is { } key) Taken(key).Add(ad.Id);
    }

    /// <summary>Пускать ли объявление. Однажды принятое пускается и дальше.</summary>
    public bool Admit(Ad ad)
    {
        if (!Active || Key(ad) is not { } key) return true;
        var taken = Taken(key);
        if (taken.Contains(ad.Id)) return true;
        if (taken.Count >= Max) return false;
        taken.Add(ad.Id);
        return true;
    }

    [GeneratedRegex("^[A-Za-zА-Яа-яЁё-]{1,15}$")]
    private static partial Regex Personal();

    private HashSet<long> Taken(string key)
    {
        if (!_taken.TryGetValue(key, out var set)) _taken[key] = set = [];
        return set;
    }
}
