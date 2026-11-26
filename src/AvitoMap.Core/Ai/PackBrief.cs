using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AvitoMap.Core.Analysis;

namespace AvitoMap.Core.Ai;

/// <summary>
/// Разбор выдачи на паки — то же, что в NicheMap разбор на ниши.
///
/// Выдача Авито по одному запросу — это несколько разных рынков под одним
/// словом: «iphone 13» — это и новые 512 ГБ от магазинов, и потёртые 128 ГБ от
/// частников, и чехлы, и «на запчасти». Цены внутри каждого рынка сравнимы, а
/// между ними — нет, и медиана по всей выдаче врёт про все сразу. Программа
/// может посчитать числа, но не может прочесть, что под одним словом три
/// разных товара. Это и есть работа для модели.
/// </summary>
public static class PackBrief
{
    /// <summary>Сколько объявлений уходит в бриф. Больше — дорого и модель начинает терять номера.</summary>
    public const int MaxRows = 300;

    public const string SystemPrompt =
        """
        Ты помогаешь покупателю на Авито разобраться в выдаче. Отвечай по-русски.

        # Что такое пак

        ПАК — группа объявлений об одном и том же товаре в одном и том же
        состоянии, внутри которой цены можно честно сравнивать. Одна выдача по
        одному запросу почти всегда содержит несколько паков: разные модели,
        объёмы памяти, комплектации, состояние (новое, б/у, на запчасти),
        продавцы (магазины против частников) — и посторонний товар, который
        Авито подмешал к запросу (чехлы, аксессуары, другие модели).

        Делить нужно по тому, что меняет цену. Если два объявления различаются
        так, что покупатель не стал бы сравнивать их цены напрямую, — это разные
        паки. Если различие на цену не влияет (цвет, город внутри региона), —
        один пак.

        # Имя пака

        Начинай с главного — с самого товара, а уточнение ставь после двоеточия.
        Имя читают в узкой плитке, где видно только начало.

        Так надо:   «iPhone 13 128 ГБ: б/у от частников»,
                    «iPhone 13 512 ГБ: новые от магазинов»,
                    «iPhone 13 на запчасти»,
                    «Чехлы и стёкла — не телефоны»
        Так не надо: «Б/у» (непонятно что), «Хорошие предложения» (это оценка,
                    а не товар), «Разное» (если можно назвать точнее)

        # Что тебе дали

        Таблицу объявлений с номерами, ценой, состоянием, продавцом и тем,
        поднято ли объявление. Числа уже посчитаны:

        - Не выдумывай цены и не пересчитывай медианы.
        - Номера бери только из таблицы.
        - Поднятое объявление выглядит свежим, но висит давно — это повод
          насторожиться при низкой цене, а не признак выгоды.
        - Заголовок на Авито часто собран из параметров, которые продавец
          выбрал в форме, и бывает неточным: «Электросамокат kugoo s3 бу» у
          двадцати объявлений подряд. Если описание называет другую модель,
          верь описанию и клади объявление в пак этой модели, а не в «Прочее».

        # Как отвечать

        Один объект JSON и ничего кроме него. Без ```, без слов до и после:
        программа раскладывает его по плиткам и подсвечивает паки на карте.

        {
          "summary": "1–3 предложения: что на самом деле лежит в выдаче",
          "packs": [
            {
              "name": "iPhone 13 128 ГБ: б/у от частников",
              "about": "что это за объявления и чем пак отличается от соседних",
              "verdict": "где здесь выгода и где подвох, со ссылками на номера — «#12»",
              "ads": [3, 12, 45, 58]
            }
          ]
        }

        Про поля:

        - ads — ВСЕ объявления таблицы, относящиеся к паку, а не примеры. Каждое
          объявление таблицы должно попасть ровно в один пак; то, что ни к чему
          не подходит, сложи в пак «Прочее».
        - verdict — одно-два предложения. Если цена в паке подозрительно низкая
          (приманка, «цена за предоплату», копия), скажи прямо.
        - Без markdown внутри полей: ## и ** покажут символами.
        - Паков обычно 3–8. Не дроби мельче, чем различается цена.
        """;

    /// <summary>Что отправлено и на какие строки указывают номера.</summary>
    public sealed record Brief(string Text, IReadOnlyList<MapRow> Numbered, int Total)
    {
        public MapRow? Row(int number) => number >= 1 && number <= Numbered.Count ? Numbered[number - 1] : null;
    }

    public static Brief Build(string query, IReadOnlyList<MapRow> rows, long nowMs)
    {
        // Отсеянное правилами поиска в паки не идёт: человек его уже отверг.
        var eligible = rows.Where(r => r.Rejected is null && r.Price > 0)
            .OrderBy(r => r.Bumped)
            .ThenByDescending(r => r.Ad.SortTs)
            .Take(MaxRows)
            .OrderBy(r => r.Price)
            .ToList();

        var median = Stat.Median(eligible.Select(r => (double)r.Price!.Value));
        var text = new StringBuilder();
        text.AppendLine($"Поисковый запрос: «{query}»");
        text.AppendLine($"В таблице {eligible.Count} объявлений"
                        + (rows.Count(r => r.Rejected is null) > eligible.Count ? $" из {rows.Count(r => r.Rejected is null)} (самые свежие)" : "")
                        + (median is { } m ? $", медиана цены по всем — {m:N0} ₽ (по разным пакам она мало что значит)." : "."));
        text.AppendLine();
        text.AppendLine("№ | заголовок | цена, ₽ | состояние | продавец | время | описание");

        for (var i = 0; i < eligible.Count; i++)
        {
            var r = eligible[i];
            var ad = r.Ad;
            var seller = (ad.IsCompany ? "компания" : "частник")
                         + (ad.SellerRating is { } rating ? $", ★{rating:0.#}" : "")
                         + (ad.SellerReviews is { } reviews ? $", {reviews} отз." : "");
            var age = Age((nowMs - ad.SortTs) / 3_600_000.0);
            var when = r.Bumped ? $"поднято {age} назад, создано давно" : $"{age} назад";
            var about = Squash(r.Description, r.Detail is null ? 220 : 400);  // уточнённое — полным описанием
            text.AppendLine($"#{i + 1} | {Squash(ad.Title, 80)} | {ad.Price:N0} | {Or(ad.Condition)} | {seller} | {when} | {about}");
        }

        text.AppendLine();
        text.AppendLine("Ссылаясь на объявление, ставь его номер решёткой — «#12»: читатель нажмёт и увидит его на карте.");
        return new Brief(text.ToString(), eligible, rows.Count);
    }

    private static string Or(string value) => string.IsNullOrWhiteSpace(value) ? "—" : value;

    private static string Squash(string value, int max)
    {
        var flat = string.Join(' ', value.Split((char[])['\n', '\r', '\t', '|'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return flat.Length <= max ? (flat.Length == 0 ? "—" : flat) : flat[..max] + "…";
    }

    private static string Age(double hours) => hours switch
    {
        < 1 => $"{Math.Max(1, (int)(hours * 60))} мин",
        < 48 => $"{(int)hours} ч",
        _ => $"{(int)(hours / 24)} дн",
    };
}

public sealed record FoundPack(string Name, string About, string Verdict, IReadOnlyList<int> Ads);

public sealed record PackFinding(string Summary, IReadOnlyList<FoundPack> Packs)
{
    public bool Any => Packs.Count > 0;
}

public static class PackJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    /// <summary>
    /// Ответ модели, во что бы он ни был завёрнут.
    ///
    /// Модели обносят JSON ```json-блоками и дописывают фразу от себя, как ни
    /// проси. Поэтому берётся всё от первой «{» до последней «}», а если и это
    /// не разбирается — null, и окно покажет ответ текстом. Никогда не
    /// исключение: за ответ уже заплачено, лучше показать его плохо, чем никак.
    /// </summary>
    public static PackFinding? Read(string answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return null;
        var start = answer.IndexOf('{');
        var end = answer.LastIndexOf('}');
        if (start < 0 || end <= start) return null;

        try
        {
            var parsed = JsonSerializer.Deserialize<Payload>(answer[start..(end + 1)], Options);
            if (parsed is null) return null;
            var read = new PackFinding(parsed.Summary ?? "",
                [.. (parsed.Packs ?? []).Select(p => new FoundPack(p.Name ?? "", p.About ?? "", p.Verdict ?? "", p.Ads ?? []))]);
            return read.Any || read.Summary.Length > 0 ? read : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record Payload(string? Summary, List<PackPayload>? Packs);

    private sealed record PackPayload(string? Name, string? About, string? Verdict, List<int>? Ads);
}
