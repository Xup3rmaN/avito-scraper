using System.Text.Json;
using AvitoMap.Core.Analysis;
using AvitoMap.Core.Model;
using AvitoMap.Core.Search;
using Microsoft.Data.Sqlite;

namespace AvitoMap.Core.Storage;

public sealed record SearchEntry(long Id, SearchSpec Spec);

public sealed record ScanEntry(long Id, long SearchId, long Started, long? Finished, int? Found, int? New, long? NewestTs, string? Error);

public sealed record SearchSummary(int Total, int Accepted, int Fresh, double? Median);

public sealed record Changes(HashSet<long> NewAds, Dictionary<long, (long? Was, long? Now)> PriceChanged, HashSet<long> Bumped)
{
    public static Changes Empty() => new([], [], []);
}

/// <summary>Пак — группа объявлений, которую выделила нейросеть.</summary>
public sealed record Pack(long Id, long SearchId, string Name, string About, string Verdict, IReadOnlyList<long> AdIds);

public sealed record Breakdown(long SearchId, string Summary, long Created, string Model, IReadOnlyList<Pack> Packs);

/// <summary>
/// SQLite: объявления, история цен, попадания в поиски, проходы, паки.
///
/// Схема версионируется через <c>PRAGMA user_version</c> и нумерованные
/// миграции. Первая совпадает с прежней версией на Python байт в байт, поэтому
/// её база открывается как своя. Базу не стоит класть в синхронизируемую
/// облаком папку — облачные клиенты повреждают SQLite.
/// </summary>
public sealed class AvitoStore
{
    private static readonly string[] Migrations =
    [
        """
        CREATE TABLE search (
            id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE, spec TEXT NOT NULL, created INTEGER NOT NULL);
        CREATE TABLE ad (
            id INTEGER PRIMARY KEY, title TEXT NOT NULL, url TEXT NOT NULL, price INTEGER,
            sort_ts INTEGER NOT NULL, first_sort_ts INTEGER NOT NULL, bumps INTEGER NOT NULL DEFAULT 0,
            first_seen INTEGER NOT NULL, last_seen INTEGER NOT NULL,
            category TEXT, location TEXT, metro TEXT, seller_name TEXT, seller_link TEXT,
            seller_rating REAL, seller_reviews INTEGER, is_company INTEGER, condition TEXT,
            promoted INTEGER, delivery INTEGER, reserved INTEGER, description TEXT, badges TEXT, images TEXT);
        CREATE TABLE price_history (
            ad_id INTEGER NOT NULL REFERENCES ad(id), seen_at INTEGER NOT NULL, price INTEGER,
            PRIMARY KEY (ad_id, seen_at));
        CREATE TABLE hit (
            search_id INTEGER NOT NULL REFERENCES search(id) ON DELETE CASCADE,
            ad_id INTEGER NOT NULL REFERENCES ad(id), first_seen INTEGER NOT NULL, rejected TEXT,
            notified_at INTEGER, notified_price INTEGER, PRIMARY KEY (search_id, ad_id));
        CREATE INDEX hit_pending ON hit(search_id, notified_at);
        CREATE TABLE scan (
            id INTEGER PRIMARY KEY, search_id INTEGER NOT NULL REFERENCES search(id) ON DELETE CASCADE,
            started INTEGER NOT NULL, finished INTEGER, found INTEGER, new INTEGER, newest_ts INTEGER, error TEXT);
        """,
        """
        CREATE TABLE breakdown (
            search_id INTEGER PRIMARY KEY REFERENCES search(id) ON DELETE CASCADE,
            summary TEXT NOT NULL, created INTEGER NOT NULL, model TEXT NOT NULL, answer TEXT NOT NULL);
        CREATE TABLE pack (
            id INTEGER PRIMARY KEY, search_id INTEGER NOT NULL REFERENCES search(id) ON DELETE CASCADE,
            position INTEGER NOT NULL, name TEXT NOT NULL, about TEXT NOT NULL, verdict TEXT NOT NULL);
        CREATE TABLE pack_ad (
            pack_id INTEGER NOT NULL REFERENCES pack(id) ON DELETE CASCADE,
            ad_id INTEGER NOT NULL, PRIMARY KEY (pack_id, ad_id));
        """,
        // Докуда в прошлое поиск собран без пропусков; 0 — до конца выдачи.
        "ALTER TABLE search ADD COLUMN covered_to INTEGER;",
        // Докуда в прошлое дошёл каждый проход: по этому видно, какие
        // объявления он должен был встретить, — и какие из них пропали.
        "ALTER TABLE scan ADD COLUMN oldest_ts INTEGER;",
        // Подробности со страницы объявления — JSON AdDetail.
        "ALTER TABLE ad ADD COLUMN detail TEXT;",
        // Продавцы: сколько у них отзывов в каждый проход (прибавка — сделки),
        // их профили и отзывы со страницы — что покупают и как часто.
        """
        CREATE TABLE seller_stat (
            seller_key TEXT NOT NULL, at INTEGER NOT NULL, reviews INTEGER NOT NULL, rating REAL,
            PRIMARY KEY (seller_key, at));
        CREATE TABLE seller_profile (
            seller_key TEXT PRIMARY KEY, link TEXT NOT NULL, rating REAL, reviews INTEGER,
            active INTEGER, completed INTEGER, since TEXT, fetched_at INTEGER NOT NULL);
        CREATE TABLE seller_review (
            seller_key TEXT NOT NULL, date INTEGER NOT NULL, score INTEGER, role TEXT, deal INTEGER,
            item TEXT NOT NULL, text TEXT NOT NULL, PRIMARY KEY (seller_key, date, item, text));
        """,
        // Разбор отзывов нейросетью — по рынку: поиск и пак.
        """
        CREATE TABLE review_insight (
            market TEXT PRIMARY KEY, created INTEGER NOT NULL, model TEXT NOT NULL,
            reviews INTEGER NOT NULL, finding TEXT NOT NULL);
        """,
    ];

    /// <summary>Время поднятия дальше оценки создания больше чем на столько — объявление поднято.</summary>
    public const long BumpSlackMs = 2 * 3_600_000;

    private readonly string _connectionString;

    public AvitoStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
        using var db = Open();
        Execute(db, "PRAGMA journal_mode=WAL");
        Migrate(db);
    }

    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        Execute(db, "PRAGMA foreign_keys=ON");
        return db;
    }

    private static void Execute(SqliteConnection db, string sql, params (string, object?)[] args)
    {
        using var cmd = Command(db, sql, args);
        cmd.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection db, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private static object? Scalar(SqliteConnection db, string sql, params (string, object?)[] args)
    {
        using var cmd = Command(db, sql, args);
        var value = cmd.ExecuteScalar();
        return value is DBNull ? null : value;
    }

    private static void Migrate(SqliteConnection db)
    {
        var version = Convert.ToInt32(Scalar(db, "PRAGMA user_version"));
        for (var i = version; i < Migrations.Length; i++)
        {
            using var tx = db.BeginTransaction();
            using (var cmd = db.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = Migrations[i] + $"\nPRAGMA user_version = {i + 1};";
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    // ---- поиски ----------------------------------------------------------

    public long UpsertSearch(SearchSpec spec)
    {
        using var db = Open();
        Execute(db, """
            INSERT INTO search(name, spec, created) VALUES ($name, $spec, $now)
            ON CONFLICT(name) DO UPDATE SET spec = excluded.spec
            """, ("$name", spec.Name), ("$spec", spec.ToJson()), ("$now", NowMs()));
        return Convert.ToInt64(Scalar(db, "SELECT id FROM search WHERE name = $name", ("$name", spec.Name)));
    }

    public void UpdateSearch(long id, SearchSpec spec)
    {
        using var db = Open();
        Execute(db, "UPDATE search SET name = $name, spec = $spec WHERE id = $id",
            ("$name", spec.Name), ("$spec", spec.ToJson()), ("$id", id));
    }

    public IReadOnlyList<SearchEntry> Searches()
    {
        using var db = Open();
        using var cmd = Command(db, "SELECT id, spec FROM search ORDER BY id");
        using var r = cmd.ExecuteReader();
        var list = new List<SearchEntry>();
        while (r.Read()) list.Add(new SearchEntry(r.GetInt64(0), SearchSpec.FromJson(r.GetString(1))));
        return list;
    }

    public SearchSpec? Search(long id) => Searches().FirstOrDefault(s => s.Id == id)?.Spec;

    public void DeleteSearch(long id)
    {
        using var db = Open();
        Execute(db, "DELETE FROM search WHERE id = $id", ("$id", id));
    }

    // ---- проходы ---------------------------------------------------------

    public long StartScan(long searchId)
    {
        using var db = Open();
        Execute(db, "INSERT INTO scan(search_id, started) VALUES ($s, $now)", ("$s", searchId), ("$now", NowMs()));
        return Convert.ToInt64(Scalar(db, "SELECT last_insert_rowid()"));
    }

    public void FinishScan(long scanId, int found, int fresh, long? newestTs, string? error = null, long? oldestTs = null)
    {
        using var db = Open();
        Execute(db, "UPDATE scan SET finished = $now, found = $f, new = $n, newest_ts = $t, error = $e, oldest_ts = $o WHERE id = $id",
            ("$now", NowMs()), ("$f", found), ("$n", fresh), ("$t", newestTs), ("$e", error), ("$o", oldestTs), ("$id", scanId));
    }

    /// <summary>
    /// Объявления, которые ушли с рынка, и когда это заметили.
    ///
    /// Ушедшим считается объявление, которое проход должен был встретить и не
    /// встретил: проход начался после того, как объявление видели в последний
    /// раз, и долистал глубже его места в выдаче. Поднятое объявление
    /// всплыло бы наверх и попалось бы, так что пропажа — это продажа, снятие
    /// или истёкший срок. Различить их выдача не даёт, но для спроса это одно
    /// и то же: предложение ушло.
    ///
    /// Нужны хотя бы два прохода с запомненной глубиной; до них ушедших нет —
    /// и это «не знаем», а не «никто не покупает».
    /// </summary>
    public Dictionary<long, long> GoneAds(long searchId)
    {
        using var db = Open();
        using var cmd = Command(db, """
            SELECT ad.id, MIN(scan.started) FROM hit
            JOIN ad ON ad.id = hit.ad_id
            JOIN scan ON scan.search_id = hit.search_id
            WHERE hit.search_id = $s AND scan.error IS NULL AND scan.oldest_ts IS NOT NULL
              AND scan.started > ad.last_seen AND scan.oldest_ts < ad.sort_ts
            GROUP BY ad.id
            """, ("$s", searchId));
        using var r = cmd.ExecuteReader();
        var gone = new Dictionary<long, long>();
        while (r.Read()) gone[r.GetInt64(0)] = r.GetInt64(1);
        return gone;
    }

    /// <summary>Сколько удачных проходов запомнили свою глубину — без двух уходимость не посчитать.</summary>
    public int DepthScans(long searchId)
    {
        using var db = Open();
        return Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM scan WHERE search_id = $s AND error IS NULL AND oldest_ts IS NOT NULL",
            ("$s", searchId)));
    }

    /// <summary>Самое новое время поднятия, виденное прошлыми удачными проходами.</summary>
    public long? LastNewestTs(long searchId)
    {
        using var db = Open();
        return Scalar(db, "SELECT MAX(newest_ts) FROM scan WHERE search_id = $s AND error IS NULL", ("$s", searchId)) is { } v
            ? Convert.ToInt64(v) : null;
    }

    public bool ScannedBefore(long searchId)
    {
        using var db = Open();
        return Scalar(db, "SELECT 1 FROM scan WHERE search_id = $s AND finished IS NOT NULL AND error IS NULL LIMIT 1",
            ("$s", searchId)) is not null;
    }

    /// <summary>
    /// Запомнить, докуда сбор дошёл без пропусков.
    ///
    /// Каждый проход начинается с первой страницы, то есть с «сейчас», и
    /// листает подряд — значит, всё от сейчас до его самого старого
    /// объявления собрано. Остановка на «уже виденном» продолжает прошлое
    /// покрытие и его не меняет; конец выдачи — покрыто всё.
    /// </summary>
    public void UpdateCoverage(long searchId, Sources.Avito.StopReason stop, long? oldestTs)
    {
        if (stop == Sources.Avito.StopReason.Seen) return;
        using var db = Open();
        // Исчерпан — то же, что кончилась: дальше только копии уже собранного.
        if (stop is Sources.Avito.StopReason.End or Sources.Avito.StopReason.Exhausted)
        {
            Execute(db, "UPDATE search SET covered_to = 0 WHERE id = $id", ("$id", searchId));
            return;
        }
        if (oldestTs is not { } oldest) return;
        Execute(db, "UPDATE search SET covered_to = MIN(COALESCE(covered_to, $t), $t) WHERE id = $id",
            ("$t", oldest), ("$id", searchId));
    }

    public long? CoveredTo(long searchId)
    {
        using var db = Open();
        return Scalar(db, "SELECT covered_to FROM search WHERE id = $id", ("$id", searchId)) is { } v ? Convert.ToInt64(v) : null;
    }

    /// <summary>
    /// Собран ли период целиком. Без периода — да, как только был удачный
    /// проход: тогда повторные проходы только добирают новое.
    /// </summary>
    public bool Covered(long searchId, long? periodStart) =>
        periodStart is { } start
            ? CoveredTo(searchId) is { } to && to <= start
            : ScannedBefore(searchId);

    public ScanEntry? LastScan(long searchId)
    {
        using var db = Open();
        using var cmd = Command(db, "SELECT id, search_id, started, finished, found, new, newest_ts, error FROM scan WHERE search_id = $s ORDER BY id DESC LIMIT 1",
            ("$s", searchId));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new ScanEntry(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), NLong(r, 3), (int?)NLong(r, 4), (int?)NLong(r, 5), NLong(r, 6), NString(r, 7));
    }

    // ---- объявления ------------------------------------------------------

    public Changes SaveAds(IReadOnlyList<Ad> ads)
    {
        var changes = Changes.Empty();
        var seen = NowMs();
        using var db = Open();
        using var tx = db.BeginTransaction();

        foreach (var ad in ads)
        {
            long? oldPrice = null, oldTs = null;
            var exists = false;
            using (var q = Command(db, "SELECT price, sort_ts FROM ad WHERE id = $id", ("$id", ad.Id)))
            {
                q.Transaction = tx;
                using var r = q.ExecuteReader();
                if (r.Read()) { exists = true; oldPrice = NLong(r, 0); oldTs = r.GetInt64(1); }
            }

            var args = new (string, object?)[]
            {
                ("$id", ad.Id), ("$title", ad.Title), ("$url", ad.Url), ("$price", ad.Price), ("$ts", ad.SortTs),
                ("$seen", seen), ("$category", ad.Category), ("$location", ad.Location), ("$metro", ad.Metro),
                ("$seller", ad.SellerName), ("$link", ad.SellerLink), ("$rating", ad.SellerRating),
                ("$reviews", ad.SellerReviews), ("$company", ad.IsCompany ? 1 : 0), ("$condition", ad.Condition),
                ("$promoted", ad.Promoted ? 1 : 0), ("$delivery", ad.Delivery ? 1 : 0), ("$reserved", ad.Reserved ? 1 : 0),
                ("$description", ad.Description), ("$badges", JsonSerializer.Serialize(ad.BadgeList)),
                ("$images", JsonSerializer.Serialize(ad.ImageList.Take(10))),
            };

            if (!exists)
            {
                changes.NewAds.Add(ad.Id);
                Run(db, tx, """
                    INSERT INTO ad(id, title, url, price, sort_ts, first_sort_ts, first_seen, last_seen, category, location, metro,
                        seller_name, seller_link, seller_rating, seller_reviews, is_company, condition, promoted, delivery, reserved,
                        description, badges, images)
                    VALUES ($id, $title, $url, $price, $ts, $ts, $seen, $seen, $category, $location, $metro, $seller, $link, $rating,
                        $reviews, $company, $condition, $promoted, $delivery, $reserved, $description, $badges, $images)
                    """, args);
                Run(db, tx, "INSERT OR REPLACE INTO price_history VALUES ($id, $seen, $price)", args);
                continue;
            }

            var bumped = ad.SortTs > oldTs;
            if (bumped) changes.Bumped.Add(ad.Id);
            if (oldPrice != ad.Price)
            {
                changes.PriceChanged[ad.Id] = (oldPrice, ad.Price);
                Run(db, tx, "INSERT OR REPLACE INTO price_history VALUES ($id, $seen, $price)", args);
            }
            Run(db, tx, """
                UPDATE ad SET title = $title, url = $url, price = $price, sort_ts = MAX(sort_ts, $ts), bumps = bumps + $bumped,
                    last_seen = $seen, category = $category, location = $location, metro = $metro, seller_name = $seller,
                    seller_link = $link, seller_rating = $rating, seller_reviews = $reviews, is_company = $company,
                    condition = $condition, promoted = $promoted, delivery = $delivery, reserved = $reserved,
                    description = $description, badges = $badges, images = $images
                WHERE id = $id
                """, [.. args, ("$bumped", bumped ? 1 : 0)]);
        }

        // Сколько отзывов у продавца сейчас — строкой, только если изменилось.
        // Прибавка между проходами — это сделки, и посчитать их можно без
        // единого лишнего запроса к Авито.
        foreach (var (key, reviews, rating) in ads
                     .Where(a => a.SellerReviews is not null && SellerLimit.Key(a) is not null)
                     .GroupBy(a => SellerLimit.Key(a)!)
                     .Select(g => (g.Key, g.Max(a => a.SellerReviews!.Value), g.First().SellerRating)))
        {
            using var last = Command(db, "SELECT reviews FROM seller_stat WHERE seller_key = $k ORDER BY at DESC LIMIT 1", ("$k", key));
            last.Transaction = tx;
            if (last.ExecuteScalar() is { } had && Convert.ToInt32(had) == reviews) continue;
            Run(db, tx, "INSERT OR REPLACE INTO seller_stat VALUES ($k, $at, $r, $rt)", [("$k", key), ("$at", seen), ("$r", reviews), ("$rt", rating)]);
        }

        tx.Commit();
        return changes;
    }

    /// <summary>История числа отзывов у продавцов: ключ → (когда, сколько), по времени.</summary>
    public Dictionary<string, List<(long At, int Reviews)>> SellerStats(IEnumerable<string> keys)
    {
        var wanted = keys.ToHashSet();
        var result = new Dictionary<string, List<(long, int)>>();
        if (wanted.Count == 0) return result;
        using var db = Open();
        using var cmd = Command(db, "SELECT seller_key, at, reviews FROM seller_stat ORDER BY at");
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var key = r.GetString(0);
            if (!wanted.Contains(key)) continue;
            if (!result.TryGetValue(key, out var list)) result[key] = list = [];
            list.Add((r.GetInt64(1), r.GetInt32(2)));
        }
        return result;
    }

    public void SaveProfile(string sellerKey, string link, SellerProfile profile)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        Run(db, tx, "INSERT OR REPLACE INTO seller_profile VALUES ($k, $l, $r, $c, $a, $d, $s, $f)",
            [("$k", sellerKey), ("$l", link), ("$r", profile.Rating), ("$c", profile.ReviewCount), ("$a", profile.Active),
             ("$d", profile.Completed), ("$s", profile.Since), ("$f", profile.FetchedAt)]);
        foreach (var review in profile.Reviews)
            Run(db, tx, "INSERT OR IGNORE INTO seller_review VALUES ($k, $d, $s, $r, $deal, $i, $t)",
                [("$k", sellerKey), ("$d", review.Date), ("$s", review.Score), ("$r", review.Role),
                 ("$deal", review.Deal ? 1 : 0), ("$i", review.Item), ("$t", review.Text)]);
        tx.Commit();
    }

    public void SaveInsight(string market, string model, int reviews, Ai.ReviewFinding finding)
    {
        using var db = Open();
        Execute(db, "INSERT OR REPLACE INTO review_insight VALUES ($m, $c, $model, $n, $f)",
            ("$m", market), ("$c", NowMs()), ("$model", model), ("$n", reviews), ("$f", finding.ToJson()));
    }

    /// <summary>Сохранённый разбор отзывов рынка: когда, какой моделью, по скольким отзывам.</summary>
    public (Ai.ReviewFinding Finding, long Created, string Model, int Reviews)? LoadInsight(string market)
    {
        using var db = Open();
        using var cmd = Command(db, "SELECT finding, created, model, reviews FROM review_insight WHERE market = $m", ("$m", market));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        try
        {
            var finding = System.Text.Json.JsonSerializer.Deserialize<Ai.ReviewFinding>(r.GetString(0));
            return finding is null ? null : (finding, r.GetInt64(1), r.GetString(2), r.GetInt32(3));
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Профили продавцов с их отзывами — по ключам продавцов.</summary>
    public Dictionary<string, SellerProfile> Profiles(IEnumerable<string> keys)
    {
        var wanted = keys.ToHashSet();
        var result = new Dictionary<string, SellerProfile>();
        if (wanted.Count == 0) return result;
        using var db = Open();
        var reviews = new Dictionary<string, List<SellerReview>>();
        using (var cmd = Command(db, "SELECT seller_key, date, score, role, deal, item, text FROM seller_review ORDER BY date DESC"))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var key = r.GetString(0);
                if (!wanted.Contains(key)) continue;
                if (!reviews.TryGetValue(key, out var list)) reviews[key] = list = [];
                list.Add(new SellerReview(r.GetInt64(1), (int?)NLong(r, 2), NString(r, 3) ?? "", NLong(r, 4) == 1, r.GetString(5), r.GetString(6)));
            }
        using (var cmd = Command(db, "SELECT seller_key, rating, reviews, active, completed, since, fetched_at FROM seller_profile"))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var key = r.GetString(0);
                if (!wanted.Contains(key)) continue;
                result[key] = new SellerProfile(r.IsDBNull(1) ? null : r.GetDouble(1), (int?)NLong(r, 2), (int?)NLong(r, 3),
                    (int?)NLong(r, 4), NString(r, 5) ?? "", r.GetInt64(6), reviews.GetValueOrDefault(key) ?? []);
            }
        return result;
    }

    private static void Run(SqliteConnection db, SqliteTransaction tx, string sql, (string, object?)[] args)
    {
        using var cmd = Command(db, sql, args);
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Записывает, что поиск нашёл эти объявления; возвращает впервые найденные.</summary>
    public HashSet<long> RecordHits(long searchId, IReadOnlyDictionary<long, string?> verdicts)
    {
        var fresh = new HashSet<long>();
        var seen = NowMs();
        using var db = Open();
        using var tx = db.BeginTransaction();
        foreach (var (adId, reason) in verdicts)
        {
            using var q = Command(db, "SELECT 1 FROM hit WHERE search_id = $s AND ad_id = $a", ("$s", searchId), ("$a", adId));
            q.Transaction = tx;
            var known = q.ExecuteScalar() is not null;
            if (known)
            {
                Run(db, tx, "UPDATE hit SET rejected = $r WHERE search_id = $s AND ad_id = $a", [("$r", reason), ("$s", searchId), ("$a", adId)]);
            }
            else
            {
                Run(db, tx, "INSERT INTO hit(search_id, ad_id, first_seen, rejected) VALUES ($s, $a, $seen, $r)",
                    [("$s", searchId), ("$a", adId), ("$seen", seen), ("$r", reason)]);
                fresh.Add(adId);
            }
        }
        tx.Commit();
        return fresh;
    }

    public void MarkNotified(long searchId, IEnumerable<long> adIds)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        foreach (var adId in adIds)
            Run(db, tx, """
                UPDATE hit SET notified_at = $now, notified_price = (SELECT price FROM ad WHERE id = hit.ad_id)
                WHERE search_id = $s AND ad_id = $a
                """, [("$now", NowMs()), ("$s", searchId), ("$a", adId)]);
        tx.Commit();
    }

    /// <summary>
    /// Подходящие объявления, о которых ещё не сообщили. «Отправлено» ставится
    /// только после настоящей отправки: если Telegram недоступен, сообщение
    /// уйдёт на следующем проходе, а не потеряется.
    /// </summary>
    public IReadOnlyList<Ad> Pending(long searchId, long maxAgeMs = 24 * 3_600_000) =>
        Ads("""
            SELECT ad.* FROM hit JOIN ad ON ad.id = hit.ad_id
            WHERE hit.search_id = $s AND hit.rejected IS NULL AND hit.notified_at IS NULL AND hit.first_seen > $since
            ORDER BY ad.sort_ts
            """, ("$s", searchId), ("$since", NowMs() - maxAgeMs));

    /// <summary>Объявления, подешевевшие с момента последнего сообщения о них.</summary>
    public IReadOnlyList<(Ad Ad, long Was)> PriceDrops(long searchId, double percent)
    {
        using var db = Open();
        using var cmd = Command(db, """
            SELECT ad.*, hit.notified_price AS was FROM hit JOIN ad ON ad.id = hit.ad_id
            WHERE hit.search_id = $s AND hit.rejected IS NULL AND hit.notified_at IS NOT NULL
              AND ad.price IS NOT NULL AND hit.notified_price IS NOT NULL
              AND ad.price <= hit.notified_price * (1 - $p / 100.0)
            """, ("$s", searchId), ("$p", percent));
        using var r = cmd.ExecuteReader();
        var list = new List<(Ad, long)>();
        while (r.Read()) list.Add((ReadAd(r), r.GetInt64(r.GetOrdinal("was"))));
        return list;
    }

    public void SaveDetail(long adId, AdDetail detail)
    {
        using var db = Open();
        Execute(db, "UPDATE ad SET detail = $d WHERE id = $id", ("$d", detail.ToJson()), ("$id", adId));
    }

    /// <summary>Что поиск решил о каждом своём объявлении: null — принято, иначе причина.</summary>
    public Dictionary<long, string?> Verdicts(long searchId)
    {
        using var db = Open();
        using var cmd = Command(db, "SELECT ad_id, rejected FROM hit WHERE search_id = $s", ("$s", searchId));
        using var r = cmd.ExecuteReader();
        var verdicts = new Dictionary<long, string?>();
        while (r.Read()) verdicts[r.GetInt64(0)] = NString(r, 1);
        return verdicts;
    }

    public IReadOnlyList<Ad> AdsForSearch(long searchId) =>
        Ads("SELECT ad.* FROM hit JOIN ad ON ad.id = hit.ad_id WHERE hit.search_id = $s", ("$s", searchId));

    private IReadOnlyList<Ad> Ads(string sql, params (string, object?)[] args)
    {
        using var db = Open();
        using var cmd = Command(db, sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<Ad>();
        while (r.Read()) list.Add(ReadAd(r));
        return list;
    }

    private static Ad ReadAd(SqliteDataReader r)
    {
        string S(string c) => NString(r, r.GetOrdinal(c)) ?? "";
        return new Ad(
            Id: r.GetInt64(r.GetOrdinal("id")), Title: S("title"), Url: S("url"),
            Price: NLong(r, r.GetOrdinal("price")), SortTs: r.GetInt64(r.GetOrdinal("sort_ts")),
            Category: S("category"), Location: S("location"), Metro: S("metro"),
            SellerName: S("seller_name"), SellerLink: S("seller_link"),
            SellerRating: r.IsDBNull(r.GetOrdinal("seller_rating")) ? null : r.GetDouble(r.GetOrdinal("seller_rating")),
            SellerReviews: (int?)NLong(r, r.GetOrdinal("seller_reviews")),
            IsCompany: NLong(r, r.GetOrdinal("is_company")) == 1, Condition: S("condition"),
            Promoted: NLong(r, r.GetOrdinal("promoted")) == 1, Delivery: NLong(r, r.GetOrdinal("delivery")) == 1,
            Reserved: NLong(r, r.GetOrdinal("reserved")) == 1, Description: S("description"),
            Badges: JsonList(S("badges")), Images: JsonList(S("images")));
    }

    private static List<string> JsonList(string json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static long? NLong(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);

    private static string? NString(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    public double? MedianPrice(long searchId, double days = 14)
    {
        using var db = Open();
        using var cmd = Command(db, """
            SELECT ad.price FROM hit JOIN ad ON ad.id = hit.ad_id
            WHERE hit.search_id = $s AND hit.rejected IS NULL AND ad.price > 0 AND ad.last_seen > $since
            """, ("$s", searchId), ("$since", NowMs() - (long)(days * 86_400_000)));
        using var r = cmd.ExecuteReader();
        var prices = new List<double>();
        while (r.Read()) prices.Add(r.GetInt64(0));
        return Stat.Median(prices);
    }

    /// <summary>Для плитки поиска. «Свежее» — опубликованное за сутки, а не впервые увиденное.</summary>
    public SearchSummary Summary(long searchId)
    {
        var dates = CreationDates();
        var rows = MapRows(searchId, dates);
        var accepted = rows.Where(r => r.Rejected is null).ToList();
        var dayAgo = NowMs() - 86_400_000;
        return new SearchSummary(rows.Count, accepted.Count,
            accepted.Count(r => r.Ad.SortTs > dayAgo && !r.Bumped), MedianPrice(searchId));
    }

    // ---- дата создания ---------------------------------------------------

    /// <summary>Сырьё для <see cref="CreationDates"/>: номер, первое время, когда увидели.</summary>
    public CreationDates CreationDates()
    {
        using var db = Open();
        using var cmd = Command(db, "SELECT id, first_sort_ts, first_seen FROM ad");
        using var r = cmd.ExecuteReader();
        var points = new List<(long Id, long FirstSortTs, long FirstSeen)>();
        while (r.Read()) points.Add((r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
        return Analysis.CreationDates.From(points);
    }

    // ---- для карты -------------------------------------------------------

    public IReadOnlyList<MapRow> MapRows(long searchId, CreationDates? dates = null)
    {
        dates ??= CreationDates();
        using var db = Open();

        var history = new Dictionary<long, List<(long At, long? Price)>>();
        using (var cmd = Command(db, """
                   SELECT ph.ad_id, ph.seen_at, ph.price FROM price_history ph
                   JOIN hit ON hit.ad_id = ph.ad_id AND hit.search_id = $s ORDER BY ph.seen_at
                   """, ("$s", searchId)))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                if (!history.TryGetValue(r.GetInt64(0), out var list)) history[r.GetInt64(0)] = list = [];
                list.Add((r.GetInt64(1), NLong(r, 2)));
            }
        }

        using var q = Command(db, """
            SELECT ad.*, hit.rejected AS rejected, hit.first_seen AS hit_seen FROM hit JOIN ad ON ad.id = hit.ad_id
            WHERE hit.search_id = $s
            """, ("$s", searchId));
        using var rr = q.ExecuteReader();
        var rows = new List<MapRow>();
        while (rr.Read())
        {
            var ad = ReadAd(rr);
            var bound = dates.Bound(ad.Id) ?? ad.SortTs;
            rows.Add(new MapRow(
                ad,
                CreatedBy: bound,
                CreatedEst: dates.Estimate(ad.Id) ?? bound,
                Bumps: (int)rr.GetInt64(rr.GetOrdinal("bumps")),
                FirstSeen: rr.GetInt64(rr.GetOrdinal("first_seen")),
                Rejected: NString(rr, rr.GetOrdinal("rejected")),
                Prices: history.TryGetValue(ad.Id, out var h) ? h : [])
            {
                Detail = AdDetail.FromJson(NString(rr, rr.GetOrdinal("detail"))),
            });
        }
        return rows;
    }

    // ---- паки -------------------------------------------------------------

    public void SaveBreakdown(long searchId, string summary, string model, string answer, IReadOnlyList<(string Name, string About, string Verdict, IReadOnlyList<long> Ads)> packs)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        Run(db, tx, "DELETE FROM pack WHERE search_id = $s", [("$s", searchId)]);
        Run(db, tx, "INSERT OR REPLACE INTO breakdown VALUES ($s, $sum, $now, $m, $a)",
            [("$s", searchId), ("$sum", summary), ("$now", NowMs()), ("$m", model), ("$a", answer)]);

        for (var i = 0; i < packs.Count; i++)
        {
            var p = packs[i];
            using var ins = Command(db, "INSERT INTO pack(search_id, position, name, about, verdict) VALUES ($s, $i, $n, $a, $v); SELECT last_insert_rowid();",
                ("$s", searchId), ("$i", i), ("$n", p.Name), ("$a", p.About), ("$v", p.Verdict));
            ins.Transaction = tx;
            var packId = Convert.ToInt64(ins.ExecuteScalar());
            foreach (var adId in p.Ads.Distinct())
                Run(db, tx, "INSERT OR IGNORE INTO pack_ad VALUES ($p, $a)", [("$p", packId), ("$a", adId)]);
        }
        tx.Commit();
    }

    public Breakdown? LoadBreakdown(long searchId)
    {
        using var db = Open();
        string summary, model;
        long created;
        using (var cmd = Command(db, "SELECT summary, created, model FROM breakdown WHERE search_id = $s", ("$s", searchId)))
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read()) return null;
            (summary, created, model) = (r.GetString(0), r.GetInt64(1), r.GetString(2));
        }

        var packs = new List<Pack>();
        using (var cmd = Command(db, "SELECT id, name, about, verdict FROM pack WHERE search_id = $s ORDER BY position", ("$s", searchId)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) packs.Add(new Pack(r.GetInt64(0), searchId, r.GetString(1), r.GetString(2), r.GetString(3), []));

        for (var i = 0; i < packs.Count; i++)
        {
            using var cmd = Command(db, "SELECT ad_id FROM pack_ad WHERE pack_id = $p", ("$p", packs[i].Id));
            using var r = cmd.ExecuteReader();
            var ids = new List<long>();
            while (r.Read()) ids.Add(r.GetInt64(0));
            packs[i] = packs[i] with { AdIds = ids };
        }
        return new Breakdown(searchId, summary, created, model, packs);
    }
}
