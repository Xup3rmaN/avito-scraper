using System.Text.Json;
using System.Text.Json.Serialization;

namespace AvitoMap.Core.Search;

/// <summary>
/// Что искать и по каким правилам.
///
/// Хранится JSON-ом в snake_case — той же формой, что у прежней версии на
/// Python, поэтому её база открывается без перевода.
/// </summary>
public sealed record SearchSpec
{
    public string Name { get; init; } = "";

    /// <summary>Ключевые слова — или готовая ссылка на выдачу со всеми фильтрами Авито.</summary>
    public string Query { get; init; } = "";

    public string Url { get; init; } = "";

    public string Region { get; init; } = "rossiya";

    public long? MinPrice { get; init; }

    public long? MaxPrice { get; init; }

    /// <summary>Все слова должны быть в заголовке: поиск Авито нестрог и подмешивает чехлы.</summary>
    public IReadOnlyList<string> Include { get; init; } = [];

    /// <summary>Ни одного слова в заголовке. В описании не ищем: «стекло в подарок» пишут везде.</summary>
    public IReadOnlyList<string> Exclude { get; init; } = [];

    /// <summary>А этих — ни в заголовке, ни в описании: «на запчасти», «icloud».</summary>
    public IReadOnlyList<string> ExcludeDescription { get; init; } = [];

    public IReadOnlyList<string> SellerBlacklist { get; init; } = [];

    public bool PrivateOnly { get; init; }

    public bool SkipPromoted { get; init; }

    public bool SkipReserved { get; init; } = true;

    /// <summary>
    /// Сколько объявлений одного продавца брать; 0 — без ограничения. Ноль, а
    /// не null: null в JSON не пишется, и при чтении вернулось бы значение по
    /// умолчанию — «без ограничения» не сохранилось бы.
    /// </summary>
    public int MaxPerSeller { get; init; } = 5;

    /// <summary>Отсеивать повторы одного продавца — см. <see cref="Repeats"/>.</summary>
    public bool SkipRepeats { get; init; } = true;

    /// <summary>
    /// Сколько подходящих объявлений собрать за проход — ползунок «сколько
    /// искать». Считаются только подошедшие: отсеянное фильтром потолок не ест.
    /// </summary>
    public int MaxItems { get; init; } = 200;

    /// <summary>
    /// Период, часов назад от сейчас: «с» — самая старая граница, «по» — самая
    /// новая. Выдача идёт от новых к старым, поэтому за границу «с» листание
    /// не заходит вовсе, а моложе «по» объявления просто не берутся.
    /// Null — без ограничения.
    /// </summary>
    public double? PeriodFromHours { get; init; }

    public double? PeriodToHours { get; init; }

    public bool Notify { get; init; } = true;

    /// <summary>
    /// Следить: проверять по расписанию и присылать новое. Выключено, пока
    /// человек не включит колокольчик на плитке: программа не решает сама,
    /// какие поиски гонять по Авито каждые десять минут.
    /// </summary>
    public bool Watch { get; init; }

    public double PriceDropPercent { get; init; } = 5;

    /// <summary>Устаревшее поле Python-версии: страниц за проход. Читается, чтобы не терять.</summary>
    public int? Pages { get; init; }

    /// <summary>Устаревшее поле Python-версии, заменено периодом.</summary>
    public double? MaxAgeHours { get; init; }

    [JsonIgnore]
    public double? OldestHours => PeriodFromHours ?? MaxAgeHours;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static SearchSpec FromJson(string json) =>
        JsonSerializer.Deserialize<SearchSpec>(json, Json) ?? new SearchSpec();
}
