namespace AvitoMap.Core.Model;

/// <summary>Объявление в том виде, в каком оно живёт во всём проекте.</summary>
/// <param name="SortTs">
/// Время, по которому Авито сортирует «сначала новые», мс. Это не дата
/// создания: платное поднятие и автоподнятие магазинов двигают его вперёд.
/// Настоящая дата создания оценивается отдельно — см. <c>CreationDates</c>.
/// </param>
public sealed record Ad(
    long Id,
    string Title,
    string Url,
    long? Price,
    long SortTs,
    string Category = "",
    string Location = "",
    string Metro = "",
    string SellerName = "",
    string SellerLink = "",
    double? SellerRating = null,
    int? SellerReviews = null,
    bool IsCompany = false,
    string Condition = "",
    bool Promoted = false,
    bool Delivery = false,
    bool Reserved = false,
    string Description = "",
    IReadOnlyList<string>? Badges = null,
    IReadOnlyList<string>? Images = null)
{
    public IReadOnlyList<string> BadgeList => Badges ?? [];

    public IReadOnlyList<string> ImageList => Images ?? [];

    public string Image => ImageList.Count > 0 ? ImageList[0] : "";
}
