using AvitoMap.Core.Model;
using AvitoMap.Core.Storage;

namespace AvitoMap.Core.Analysis;

/// <summary>Объявление со всем, что карте о нём известно сверх самой выдачи.</summary>
public sealed record MapRow(
    Ad Ad,
    long CreatedBy,
    long CreatedEst,
    int Bumps,
    long FirstSeen,
    string? Rejected,
    IReadOnlyList<(long At, long? Price)> Prices)
{
    /// <summary>Подробности со страницы объявления, если их уже уточняли.</summary>
    public AdDetail? Detail { get; init; }

    /// <summary>Описание: полное со страницы, если есть, иначе обрезанное из выдачи.</summary>
    public string Description => Detail is { Description.Length: > 0 } d ? d.Description : Ad.Description;

    public long Id => Ad.Id;

    public long? Price => Ad.Price;

    /// <summary>Время поднятия дальше даты создания — объявление только выглядит свежим.</summary>
    public bool Bumped => Ad.SortTs - CreatedBy > AvitoStore.BumpSlackMs;

    /// <summary>Есть ли настоящая оценка, или только граница «не позже».</summary>
    public bool HasEstimate => CreatedEst < CreatedBy;

    public long? MaxPrice => Prices.Select(p => p.Price).Append(Price).Max();

    /// <summary>На сколько процентов подешевело от самой высокой виденной цены.</summary>
    public double DropPercent =>
        MaxPrice is { } max && Price is { } now && max > now ? (1 - (double)now / max) * 100 : 0;

    public double AgeDays(long nowMs, bool byCreation) =>
        Math.Max(1.0 / 1440, (nowMs - (byCreation ? Math.Min(CreatedEst, Ad.SortTs) : Ad.SortTs)) / 86_400_000.0);
}

public static class Stat
{
    public static double? Median(IEnumerable<double> values) => Quantile(values, 0.5);

    public static double? Median(IEnumerable<double?> values) => Quantile(values.OfType<double>(), 0.5);

    public static double? Quantile(IEnumerable<double> values, double q)
    {
        var sorted = values.OrderBy(v => v).ToList();
        if (sorted.Count == 0) return null;
        var i = (sorted.Count - 1) * q;
        var lo = (int)Math.Floor(i);
        var hi = (int)Math.Ceiling(i);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (i - lo);
    }
}
