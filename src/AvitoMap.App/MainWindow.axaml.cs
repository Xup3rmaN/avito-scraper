using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using AvitoMap.Core.Ai;
using AvitoMap.Core.Analysis;
using AvitoMap.Core.Monitoring;
using AvitoMap.Core.Search;
using AvitoMap.Core.Sources.Avito;
using AvitoMap.Core.Storage;

namespace AvitoMap.App;

public partial class MainWindow : Window
{
    /// <summary>Самая длинная граница периода на ползунке — 90 дней.</summary>
    private const double PeriodMaxHours = 2160;

    private readonly AppSettings _settings;
    private readonly string[] _args;
    private readonly AvitoStore _store;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(4) };
    private readonly LlmClient _llm;
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    private AvitoClient _client;
    private Scanner _scanner;
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _packCts;
    private CancellationTokenSource _monitorCts = new();
    private string? _scanningName;
    private DateTime? _nextRound;

    private long? _searchId;
    private IReadOnlyList<SearchEntry> _searches = [];
    private IReadOnlyList<MapRow> _allRows = [];
    private Breakdown? _breakdown;
    private long? _activePack;
    private bool _loadingControls;

    public MainWindow() : this(new AppSettings(), []) { }

    public MainWindow(AppSettings settings, string[] args)
    {
        _settings = settings;
        _args = args;
        if (args.Contains("--snapshot")) _settings.ReadOnly = true;
        InitializeComponent();
        PlaceOnScreen();

        var db = Arg("--db") ?? Path.Combine(AppSettings.Folder, "avitomap.db");
        _store = new AvitoStore(db);
        _llm = new LlmClient(_http);
        (_client, _scanner) = BuildScanner();

        LoadControls();
        Wire();
        RefreshSearches();

        // Правила могли измениться с прошлого запуска — например, появился
        // лимит на продавца, — а собранное лежит под старыми. Пересчитать его
        // можно без Авито, и в фоне: у поиска на десять тысяч объявлений это
        // пара секунд, и ждать их, глядя на пустое окно, незачем.
        _ = Task.Run(() =>
        {
            foreach (var entry in _store.Searches()) _scanner.Refilter(entry.Id, entry.Spec);
        }).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
        {
            ReloadRows(fresh: false);
            RefreshSearches();
        }));

        var start = _searches.FirstOrDefault(s => s.Id == _settings.LastSearch) ?? _searches.FirstOrDefault();
        if (start is not null) OpenSearch(start.Id);
        else ShowEmpty();

        if (_settings.Monitor && !_args.Contains("--snapshot")) _ = MonitorLoopAsync(_monitorCts.Token);
        DispatcherTimer.Run(() => { UpdateStatus(); return true; }, TimeSpan.FromSeconds(20));

        if (Arg("--snapshot") is { } shot) Opened += async (_, _) => await SnapshotAsync(shot);
    }

    private string? Arg(string name)
    {
        var i = Array.IndexOf(_args, name);
        return i >= 0 && i + 1 < _args.Length ? _args[i + 1] : null;
    }

    private (AvitoClient, Scanner) BuildScanner()
    {
        var client = new AvitoClient(new ClientOptions
        {
            DelayMin = Math.Max(3, _settings.DelaySeconds * 0.75),
            DelayMax = _settings.DelaySeconds * 1.5,
            Proxy = _settings.Proxy,
            ProxyChangeUrl = _settings.ProxyChangeUrl,
        });
        if (_settings.BrowserScan)
        {
            client.Browser = (url, ct) => Dispatcher.UIThread.InvokeAsync(() => (_fetcher ??= new DetailFetcher(this)).FetchPageAsync(url, ct));
            client.ResetBrowser = () => Dispatcher.UIThread.InvokeAsync(() => (_fetcher ??= new DetailFetcher(this)).ResetAsync());
        }
        var scanner = new Scanner(_store, client, () => new Telegram(_http, _settings.TelegramToken, _settings.TelegramChat))
        {
            NotifyFirstScan = _settings.NotifyFirstScan,
        };
        return (client, scanner);
    }

    // ---- провода -----------------------------------------------------------

    private void Wire()
    {
        TabSearches.IsCheckedChanged += (_, _) => { if (TabSearches.IsChecked == true) ShowPane(0); };
        TabFilters.IsCheckedChanged += (_, _) => { if (TabFilters.IsChecked == true) ShowPane(1); };
        TabSettings.IsCheckedChanged += (_, _) => { if (TabSettings.IsChecked == true) ShowPane(2); };
        BtnTheme.Click += (_, _) => ToggleTheme();

        SearchFilter.TextChanged += (_, _) => RefreshSearchTiles();
        BtnScanAll.Click += (_, _) => _ = ScanAllAsync(CancellationToken.None, manual: true);

        Query.KeyDown += (_, e) => { if (e.Key == Key.Enter) Search(); };
        BtnSearch.Click += (_, _) =>
        {
            if (_scanCts is not null) StopScanning();
            else Search();
        };

        CapSlider.ValueChanged += (_, _) => { UpdateCapLabel(); MarkTerms(); };
        PerSeller.ValueChanged += (_, _) => { PerSellerLabel.Text = PerSellerText(); MarkTerms(); };
        Period.RangeChanged += (_, _) => { PeriodLabel.Text = PeriodText(); MarkTerms(); };
        PriceRange.RangeChanged += (_, _) => { PriceLabel.Text = PriceText(); MarkTerms(); };
        foreach (var box in new[] { Region, Include, Exclude, ExcludeDescription }) box.TextChanged += (_, _) => MarkTerms();

        // Фильтры карты: всё, что меняет набор точек или шкалы.
        foreach (var check in new[] { HideBumped, PrivateOnly, HidePromoted, ShowRejected, LogX, LogY })
            check.IsCheckedChanged += (_, _) => ApplyMapFilters(fresh: true);
        ShowZone.IsCheckedChanged += (_, _) => { Map.ShowZone = ShowZone.IsChecked == true; Map.InvalidateVisual(); SaveView(); RenderStats(); };
        XMode.SelectionChanged += (_, _) => ApplyMapFilters(fresh: true);
        MapAge.ValueChanged += (_, _) => { LblMapAge.Text = "Не старше: " + HoursText(MapAgeHours()); ApplyMapFilters(fresh: false); };
        MinRating.ValueChanged += (_, _) => { LblMinRating.Text = MinRating.Value <= 0 ? "Рейтинг продавца от: любой" : $"Рейтинг продавца от: {MinRating.Value:0.0}"; ApplyMapFilters(fresh: false); };
        MinReviews.ValueChanged += (_, _) => { LblMinReviews.Text = MinReviewsCount() is { } n ? $"Отзывов у продавца от: {n}" : "Отзывов у продавца от: любое число"; ApplyMapFilters(fresh: false); };
        BtnResetFilters.Click += (_, _) => ResetMapFilters();

        MetricPicker.SelectionChanged += (_, _) =>
        {
            Map.Metric = (MapMetric)Math.Max(0, MetricPicker.SelectedIndex);
            UpdateLegend();
            Map.InvalidateVisual();
            RenderAds();
            SaveView();
        };
        BtnReset.Click += (_, _) => Map.ResetView();

        Map.HoverChanged += _ => UpdateCard();
        Map.SelectedChanged += _ => UpdateCard();
        Map.ViewChanged += UpdateCardPosition;
        Card.SizeChanged += (_, _) => UpdateCardPosition();
        Map.PickedChanged += () => { if (!Map.Spotlight) _activePack = null; RenderPackCards(); RenderAds(); };
        Map.OpenRequested += row => Open(row.Ad.Url);
        CardOpen.Click += (_, _) => { if ((Map.Selected ?? Map.Hovered) is { } row) Open(row.Ad.Url); };
        CardMarket.Click += (_, _) => { if (Map.Selected is { } row) OpenMarket(row); };
        Card.PointerPressed += (_, e) =>
        {
            if (Map.Selected is { } row && e.GetCurrentPoint(Card).Properties.IsLeftButtonPressed) OpenMarket(row);
        };
        SheetBackdrop.PointerPressed += (_, _) => CloseMarket();
        KeyDown += (_, e) => { if (e.Key == Key.Escape && SheetHost.IsVisible) { CloseMarket(); e.Handled = true; } };

        BtnPacks.Click += (_, _) =>
        {
            if (_packCts is not null) _packCts.Cancel();
            else _ = RunPacksAsync();
        };
        SegPacks.IsCheckedChanged += (_, _) => { if (SegPacks.IsChecked == true) ShowRight(packs: true); };
        SegAds.IsCheckedChanged += (_, _) => { if (SegAds.IsChecked == true) ShowRight(packs: false); };
        BtnClearPick.Click += (_, _) => { Map.Select(null); Map.ClearMarked(); };

        Vendor.SelectionChanged += (_, _) => UpdateVendorHint();
        BtnKeysPage.Click += (_, _) => Open(SelectedProvider().KeysUrl);
        BtnTestLlm.Click += async (_, _) => await TestLlmAsync();
        Interval.ValueChanged += (_, _) => LblInterval.Text = $"Проверять каждые {(int)Interval.Value} мин";
        Delay.ValueChanged += (_, _) => LblDelay.Text = $"Пауза между запросами: {(int)Delay.Value} с";
        BtnSaveSettings.Click += (_, _) => SaveSettings();
        foreach (var box in new[] { LlmKey, LlmModel, TgToken, TgChat, ProxyBox, ProxyChange })
        {
            box.TextChanged += (_, _) => ScheduleSave();
            box.LostFocus += (_, _) => { _saveTimer?.Stop(); SaveSettings(); };
        }
        foreach (var check in new[] { NotifyFirst, MonitorOn, BrowserScan }) check.IsCheckedChanged += (_, _) => ScheduleSave();
        Vendor.SelectionChanged += (_, _) => ScheduleSave();
        Interval.ValueChanged += (_, _) => ScheduleSave();
        Delay.ValueChanged += (_, _) => ScheduleSave();
    }

    private void ShowPane(int index)
    {
        PaneSearches.IsVisible = index == 0;
        PaneFilters.IsVisible = index == 1;
        PaneSettings.IsVisible = index == 2;
        TabSearches.IsChecked = index == 0;
        TabFilters.IsChecked = index == 1;
        TabSettings.IsChecked = index == 2;
    }

    private void ShowRight(bool packs)
    {
        PacksView.IsVisible = packs;
        AdsView.IsVisible = !packs;
        SegPacks.IsChecked = packs;
        SegAds.IsChecked = !packs;
    }

    private void ToggleTheme()
    {
        var light = Application.Current!.ActualThemeVariant != ThemeVariant.Light;
        Application.Current.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
        _settings.Theme = light ? "light" : "dark";
        _settings.Save();
        Dispatcher.UIThread.Post(() =>
        {
            UpdateLegend();
            Map.InvalidateVisual();
            Period.InvalidateVisual();
            PriceRange.InvalidateVisual();
            RenderPackCards();
        }, DispatcherPriority.Background);
    }

    private void LoadControls()
    {
        _loadingControls = true;
        MetricPicker.SelectedIndex = _settings.Metric switch
        {
            "drop" => 1, "rating" => 2, "reviews" => 3, "bumps" => 4, "pack" => 5, _ => 0,
        };
        Map.Metric = (MapMetric)MetricPicker.SelectedIndex;
        XMode.SelectedIndex = _settings.ByCreation ? 1 : 0;
        LogX.IsChecked = _settings.LogX;
        LogY.IsChecked = _settings.LogY;
        ShowZone.IsChecked = _settings.ShowZone;
        Map.ShowZone = _settings.ShowZone;

        foreach (var provider in LlmProviders.All) Vendor.Items.Add(provider.Name);
        Vendor.SelectedIndex = LlmProviders.All.ToList().FindIndex(p => p.Vendor == _settings.Vendor);
        LlmKey.Text = _settings.LlmKey;
        LlmModel.Text = _settings.ModelOrDefault;
        TgToken.Text = _settings.TelegramToken;
        TgChat.Text = _settings.TelegramChat;
        NotifyFirst.IsChecked = _settings.NotifyFirstScan;
        MonitorOn.IsChecked = _settings.Monitor;
        BrowserScan.IsChecked = _settings.BrowserScan;
        Interval.Value = _settings.IntervalMinutes;
        Delay.Value = _settings.DelaySeconds;
        ProxyBox.Text = _settings.Proxy;
        ProxyChange.Text = _settings.ProxyChangeUrl;
        LblInterval.Text = $"Проверять каждые {(int)Interval.Value} мин";
        LblDelay.Text = $"Пауза между запросами: {(int)Delay.Value} с";
        UpdateVendorHint();
        UpdateModelLabel();
        UpdateLegend();
        _builtFor = (_settings.Proxy, _settings.ProxyChangeUrl, _settings.DelaySeconds, _settings.NotifyFirstScan, _settings.BrowserScan);
        _monitorInterval = _settings.IntervalMinutes;
        _loadingControls = false;
    }

    private void SaveView()
    {
        if (_loadingControls) return;
        _settings.Metric = Map.Metric switch
        {
            MapMetric.Drop => "drop", MapMetric.Rating => "rating", MapMetric.Reviews => "reviews",
            MapMetric.Bumps => "bumps", MapMetric.Pack => "pack", _ => "deal",
        };
        _settings.ByCreation = XMode.SelectedIndex == 1;
        _settings.LogX = LogX.IsChecked == true;
        _settings.LogY = LogY.IsChecked == true;
        _settings.ShowZone = ShowZone.IsChecked == true;
        _settings.Save();
    }

    // ---- ползунки ----------------------------------------------------------

    /// <summary>Доля дорожки → часы назад, по логарифму: «час» и «месяц» одинаково различимы.</summary>
    private static double? PeriodHours(double t) =>
        t <= 0.001 ? 0 : t >= 0.999 ? null : Math.Pow(10, t * Math.Log10(PeriodMaxHours));

    private static double PeriodT(double? hours) =>
        hours is not { } h ? 1 : h <= 0 ? 0 : Math.Clamp(Math.Log10(Math.Max(1, h)) / Math.Log10(PeriodMaxHours), 0, 1);

    private static string HoursText(double? hours) => hours switch
    {
        null => "без ограничения",
        <= 0 => "сейчас",
        < 1 => $"{Math.Round(hours.Value * 60)} мин",
        < 48 => $"{Math.Round(hours.Value)} ч",
        < 24 * 14 => $"{Math.Round(hours.Value / 24)} дн",
        _ => $"{Math.Round(hours.Value / 24 / 7)} нед",
    };

    private string PeriodText()
    {
        var from = PeriodHours(Period.Lower);
        var to = PeriodHours(Period.Upper);
        if ((from ?? 0) <= 0 && to is null) return "Период: за всё время";
        var start = from is > 0 ? $"от {HoursText(from)} назад" : "от сейчас";
        var end = to is null ? "до самых старых" : $"до {HoursText(to)} назад";
        return $"Период: {start} {end}";
    }

    /// <summary>Доля дорожки → рубли, от 100 ₽ до миллиона, по логарифму и с круглыми числами.</summary>
    private static long? PriceAt(double t, bool upper)
    {
        if (!upper && t <= 0.001) return null;
        if (upper && t >= 0.999) return null;
        var raw = Math.Pow(10, 2 + t * 4);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)) - 1);
        return (long)(Math.Round(raw / magnitude) * magnitude);
    }

    private static double PriceT(long? price, bool upper) =>
        price is not { } p ? (upper ? 1 : 0) : Math.Clamp((Math.Log10(Math.Max(100, p)) - 2) / 4, 0, 1);

    private string PriceText()
    {
        var min = PriceAt(PriceRange.Lower, false);
        var max = PriceAt(PriceRange.Upper, true);
        return (min, max) switch
        {
            (null, null) => "Цена: любая",
            ({ } a, null) => $"Цена: от {MapView.Money(a)}",
            (null, { } b) => $"Цена: до {MapView.Money(b)}",
            ({ } a, { } b) => $"Цена: {MapView.Money(a)} – {MapView.Money(b)}",
        };
    }

    /// <summary>
    /// Сколько это займёт. Тысяча объявлений — двадцать страниц по паузе между
    /// запросами, и человек должен видеть это до того, как двинет ползунок
    /// вправо до упора.
    /// </summary>
    private void UpdateCapLabel()
    {
        var cap = (int)CapSlider.Value;
        CapLabel.Text = $"{cap} {Plural(cap, "объявление", "объявления", "объявлений")}";
        var minutes = Math.Ceiling(cap / 50.0) * _settings.DelaySeconds * 1.1 / 60;
        CapHint.Text = "Считаются только новые подошедшие: отсеянное и уже собранное потолок не ест. "
                       + (minutes < 1 ? "Займёт меньше минуты." : $"Займёт около {Math.Ceiling(minutes)} мин.")
                       + (cap >= 5000 ? " Больше 5000 Авито не отдаёт — 100 страниц." : "");
    }

    /// <summary>Крайнее правое деление ползунка — «без ограничения», в спецификации это 0.</summary>
    private int PerSellerValue() => PerSeller.Value >= PerSeller.Maximum ? 0 : (int)PerSeller.Value;

    private string PerSellerText() => PerSellerValue() is 0 ? "без ограничения" : $"не больше {PerSellerValue()}";

    private void MarkTerms() =>
        TermsDot.IsVisible = (int)CapSlider.Value != 200 || PerSellerValue() != 5 || Period.Lower > 0.001 || Period.Upper < 0.999
                             || PriceRange.Lower > 0.001 || PriceRange.Upper < 0.999
                             || (Region.Text ?? "").Trim() is not ("" or "rossiya")
                             || !string.IsNullOrWhiteSpace(Include.Text) || !string.IsNullOrWhiteSpace(Exclude.Text)
                             || !string.IsNullOrWhiteSpace(ExcludeDescription.Text)
                             || SPrivateOnly.IsChecked == true || SSkipPromoted.IsChecked == true || SSkipRepeats.IsChecked != true;

    private double? MapAgeHours() => MapAge.Value >= 0.999 ? null : Math.Pow(10, MapAge.Value * Math.Log10(PeriodMaxHours));

    private int? MinReviewsCount() => MinReviews.Value <= 0.001 ? null : (int)Math.Round(Math.Pow(10, MinReviews.Value * 4));

    // ---- поиски ------------------------------------------------------------

    private static List<string> Words(string? text) =>
        (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private void Search()
    {
        var query = (Query.Text ?? "").Trim();
        if (query.Length == 0)
        {
            Query.Focus();
            return;
        }

        var link = query.StartsWith("http", StringComparison.OrdinalIgnoreCase);
        var name = link ? new Uri(query).AbsolutePath.Trim('/').Replace("/", " · ") : query;
        var spec = new SearchSpec
        {
            Name = name.Length > 60 ? name[..60] : name,
            Query = link ? "" : query,
            Url = link ? query : "",
            Region = string.IsNullOrWhiteSpace(Region.Text) ? "rossiya" : Region.Text.Trim(),
            MinPrice = PriceAt(PriceRange.Lower, false),
            MaxPrice = PriceAt(PriceRange.Upper, true),
            Include = Words(Include.Text),
            Exclude = Words(Exclude.Text),
            ExcludeDescription = Words(ExcludeDescription.Text),
            PrivateOnly = SPrivateOnly.IsChecked == true,
            SkipPromoted = SSkipPromoted.IsChecked == true,
            MaxItems = (int)CapSlider.Value,
            MaxPerSeller = PerSellerValue(),
            SkipRepeats = SSkipRepeats.IsChecked == true,
            PeriodFromHours = PeriodHours(Period.Upper),
            PeriodToHours = PeriodHours(Period.Lower) is > 0 and var to ? to : null,
        };

        var id = _store.UpsertSearch(spec);
        _scanner.Refilter(id, spec);
        RefreshSearches();
        OpenSearch(id);
        _ = ScanAsync(id);
    }

    /// <summary>Условия открытого поиска — в воронку, чтобы правка начиналась с них.</summary>
    private void FillTerms(SearchSpec spec)
    {
        Query.Text = string.IsNullOrEmpty(spec.Url) ? spec.Query : spec.Url;
        Region.Text = spec.Region;
        CapSlider.Value = Math.Clamp(spec.MaxItems, 50, 5000);
        PerSeller.Value = spec.MaxPerSeller is 0 ? PerSeller.Maximum : Math.Clamp(spec.MaxPerSeller, 1, PerSeller.Maximum - 1);
        PerSellerLabel.Text = PerSellerText();
        SSkipRepeats.IsChecked = spec.SkipRepeats;
        Period.Upper = PeriodT(spec.OldestHours);
        Period.Lower = spec.PeriodToHours is { } to ? PeriodT(to) : 0;
        PriceRange.Lower = PriceT(spec.MinPrice, false);
        PriceRange.Upper = PriceT(spec.MaxPrice, true);
        Include.Text = string.Join(", ", spec.Include);
        Exclude.Text = string.Join(", ", spec.Exclude);
        ExcludeDescription.Text = string.Join(", ", spec.ExcludeDescription);
        SPrivateOnly.IsChecked = spec.PrivateOnly;
        SSkipPromoted.IsChecked = spec.SkipPromoted;
        PeriodLabel.Text = PeriodText();
        PriceLabel.Text = PriceText();
        UpdateCapLabel();
        MarkTerms();
    }

    private void RefreshSearches()
    {
        _searches = _store.Searches();
        RefreshSearchTiles();
    }

    private void RefreshSearchTiles()
    {
        var needle = (SearchFilter.Text ?? "").Trim().ToLowerInvariant();
        SearchTiles.Children.Clear();

        var add = Tile(active: false);
        add.BorderBrush = Brush("AppLineBrush");
        add.Background = Brushes.Transparent;
        add.Child = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = "+", FontSize = 24, FontWeight = FontWeight.Light, HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.6 },
                new TextBlock { Text = "новый поиск —\nстрока над картой", FontSize = 12, TextAlignment = TextAlignment.Center, Opacity = 0.6 },
            },
        };
        add.PointerPressed += (_, _) => Query.Focus();
        SearchTiles.Children.Add(add);

        foreach (var entry in _searches)
        {
            var spec = entry.Spec;
            if (needle.Length > 0 && !spec.Name.ToLowerInvariant().Contains(needle) && !spec.Query.ToLowerInvariant().Contains(needle)) continue;

            var summary = _store.Summary(entry.Id);
            var last = _store.LastScan(entry.Id);
            var tile = Tile(active: entry.Id == _searchId);
            var id = entry.Id;

            var delete = ToolButton("", "Удалить поиск");
            delete.Click += (_, _) =>
            {
                // Вторым нажатием, без модальных окон: первое только просит подтвердить.
                if (delete.Tag is not true)
                {
                    delete.Tag = true;
                    delete.Content = new TextBlock { Text = "удалить?", FontSize = 11, Foreground = Brush("AppWarningBrush") };
                    DispatcherTimer.RunOnce(() => { delete.Tag = null; delete.Content = Glyph("", 10); }, TimeSpan.FromSeconds(2.5));
                    return;
                }
                _store.DeleteSearch(id);
                if (_searchId == id)
                {
                    _searchId = null;
                    _allRows = [];
                    _breakdown = null;
                    ApplyMapFilters(true);
                    RenderPackCards();
                    ShowEmpty();
                }
                RefreshSearches();
            };
            var rescan = ToolButton("", "Собрать сейчас");
            rescan.Click += (_, _) => _ = ScanAsync(id);
            var watch = ToolButton(spec.Watch ? "" : "",
                spec.Watch ? "Слежу: проверяю по расписанию и присылаю новое. Нажмите, чтобы перестать"
                           : "Не слежу. Нажмите, чтобы проверять по расписанию и присылать новое");
            if (spec.Watch) watch.Opacity = 1;
            watch.Click += (_, _) =>
            {
                _store.UpdateSearch(id, spec with { Watch = !spec.Watch });
                RefreshSearches();
            };
            var open = ToolButton("", "Открыть выдачу на Авито");
            open.Click += (_, _) => Open(AvitoClient.BuildUrl(spec));

            var tools = new DockPanel { LastChildFill = false };
            tools.Children.Add(delete);
            tools.Children.Add(new Border
            {
                BorderBrush = Brush("AppMutedBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 0), Margin = new Thickness(4, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = string.IsNullOrEmpty(spec.Url) ? spec.Region : "ссылка", FontSize = 10.5, MaxWidth = 70, TextTrimming = TextTrimming.CharacterEllipsis },
            });
            DockPanel.SetDock(open, Dock.Right);
            DockPanel.SetDock(rescan, Dock.Right);
            tools.Children.Add(open);
            tools.Children.Add(rescan);
            DockPanel.SetDock(watch, Dock.Right);
            tools.Children.Add(watch);

            var body = new StackPanel { Spacing = 5 };
            body.Children.Add(tools);
            body.Children.Add(new TextBlock
            {
                Text = spec.Name + (_scanningName == spec.Name ? "  ·  собирается…" : ""),
                FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, MaxHeight = 56,
            });
            if (spec.MinPrice is not null || spec.MaxPrice is not null)
                body.Children.Add(Small($"{(spec.MinPrice is { } a ? MapView.ShortMoney(a) : "0")} – {(spec.MaxPrice is { } b ? MapView.ShortMoney(b) : "∞")}"));
            body.Children.Add(Small($"{summary.Accepted} {Plural(summary.Accepted, "объявление", "объявления", "объявлений")}"));
            if (spec.OldestHours is { } period && _store.CoveredTo(entry.Id) is { } coveredTo && coveredTo > AvitoStore.NowMs() - period * 3_600_000)
                body.Children.Add(new TextBlock
                {
                    Text = $"охвачено {HoursText((AvitoStore.NowMs() - coveredTo) / 3_600_000.0)} из {HoursText(period)}",
                    FontSize = 12, Foreground = Brush("AppDearBrush"), TextWrapping = TextWrapping.Wrap,
                });
            if (last?.Error is { } error && error != "остановлено")
                body.Children.Add(new TextBlock { Text = "Авито не пустил", FontSize = 12, Foreground = Brush("AppWarningBrush") });
            else if (summary.Fresh > 0)
                body.Children.Add(new TextBlock { Text = $"+{summary.Fresh} новых за сутки", FontSize = 12, Foreground = Brush("AppCheapBrush") });

            tile.Child = body;
            tile.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed) OpenSearch(id);
            };
            SearchTiles.Children.Add(tile);
        }
    }

    private static Border Tile(bool active)
    {
        var tile = new Border { MinHeight = 136, Margin = new Thickness(0, 0, 10, 10) };
        tile.Classes.Add("tile");
        if (active) tile.Classes.Add("active");
        return tile;
    }

    private static TextBlock Glyph(string glyph, double size) =>
        new() { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = size, VerticalAlignment = VerticalAlignment.Center };

    private static Button ToolButton(string glyph, string tip)
    {
        var button = new Button { Content = Glyph(glyph, 10), Padding = new Thickness(4, 2), Opacity = 0.75 };
        button.Classes.Add("flat");
        ToolTip.SetTip(button, tip);
        return button;
    }

    private static TextBlock Small(string text) => new() { Text = text, FontSize = 12, Opacity = 0.6, TextWrapping = TextWrapping.Wrap };

    private IBrush Brush(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush ? brush : Brushes.Gray;

    private void OpenSearch(long id)
    {
        if (_searches.FirstOrDefault(s => s.Id == id) is not { } entry) return;
        _searchId = id;
        _activePack = null;
        _settings.LastSearch = id;
        _settings.Save();
        FillTerms(entry.Spec);
        _breakdown = _store.LoadBreakdown(id);
        ApplyPackColours();
        ReloadRows(fresh: true);
        RenderPackCards();
        RefreshSearchTiles();
    }

    private void ReloadRows(bool fresh)
    {
        if (_searchId is not { } id) return;
        _allRows = _store.MapRows(id);
        ApplyMapFilters(fresh);
    }

    // ---- фильтры карты -----------------------------------------------------

    private void ApplyMapFilters(bool fresh)
    {
        if (!_loadingControls) SaveView();
        Map.ByCreation = XMode.SelectedIndex == 1;
        Map.LogX = LogX.IsChecked == true;
        Map.LogY = LogY.IsChecked == true;

        var now = AvitoStore.NowMs();
        var maxAge = MapAgeHours();
        var minRating = MinRating.Value;
        var minReviews = MinReviewsCount();
        var hidden = new Dictionary<string, int>();
        void Note(string why) => hidden[why] = hidden.GetValueOrDefault(why) + 1;

        var shown = new List<MapRow>();
        foreach (var row in _allRows)
        {
            if (row.Rejected is { } reason && ShowRejected.IsChecked != true) { Note("правила поиска: " + reason); continue; }
            if (row.Price is not > 0) { Note("без цены"); continue; }
            if (maxAge is { } h && row.AgeDays(now, Map.ByCreation) * 24 > h) { Note("старше выбранного"); continue; }
            if (minRating > 0 && (row.Ad.SellerRating ?? 0) < minRating) { Note("рейтинг продавца ниже"); continue; }
            if (minReviews is { } n && (row.Ad.SellerReviews ?? 0) < n) { Note("мало отзывов"); continue; }
            if (HideBumped.IsChecked == true && row.Bumped) { Note("поднятые"); continue; }
            if (PrivateOnly.IsChecked == true && row.Ad.IsCompany) { Note("компании"); continue; }
            if (HidePromoted.IsChecked == true && row.Ad.Promoted) { Note("продвинутые"); continue; }
            shown.Add(row);
        }

        Map.SetRows(shown, now, fresh);
        _hiddenBy = hidden.OrderByDescending(p => p.Value).ToList();
        ShowEmpty();
        RenderAds();
        RenderStats();
        UpdateCard();
    }

    private List<KeyValuePair<string, int>> _hiddenBy = [];

    private void ResetMapFilters()
    {
        _loadingControls = true;
        MapAge.Value = 1;
        MinRating.Value = 0;
        MinReviews.Value = 0;
        foreach (var check in new[] { HideBumped, PrivateOnly, HidePromoted, ShowRejected }) check.IsChecked = false;
        _loadingControls = false;
        ApplyMapFilters(true);
    }

    /// <summary>Пустая карта без объяснения выглядит сломанной программой.</summary>
    private void ShowEmpty()
    {
        string text;
        if (_searchId is null)
            text = "Введите запрос в строке сверху — например, «iphone 13», а в воронке рядом выберите регион, сколько искать, период и цену.\n\nМожно вставить ссылку на выдачу Авито со всеми её фильтрами.";
        else if (_allRows.Count == 0)
            text = _scanningName is not null ? "Идёт первый сбор…" : "Пока ничего не собрано — нажмите ↻ на плитке поиска.";
        else if (Map.Rows.Count == 0)
            text = $"Все {_allRows.Count} объявлений скрыты фильтрами:\n" + string.Join("\n", _hiddenBy.Take(3).Select(p => $"{p.Key} — {p.Value}"));
        else
            text = "";
        EmptyText.Text = text;
        EmptyText.IsVisible = text.Length > 0;
    }

    // ---- сбор --------------------------------------------------------------

    private enum ScanEnd { Done, Stopped, Blocked, Busy, Failed }

    /// <summary>
    /// Остановить сбор целиком — и текущий поиск, и очередь за ним.
    ///
    /// Проверка по расписанию проходит все поиски подряд, и «стоп»,
    /// обрывавший только текущий, тут же запускал следующий: квадрат на
    /// кнопке не пропадал, и казалось, что остановка не сработала.
    /// </summary>
    private void StopScanning()
    {
        _roundCts?.Cancel();
        _scanCts?.Cancel();
    }

    private CancellationTokenSource? _roundCts;
    private SearchFill? _fill;

    /// <param name="deepen">
    /// Идти ли вглубь, если период ещё не собран целиком. Только по воле
    /// человека — кнопкой ↻ или новым поиском. Проверка по расписанию берёт
    /// одно новое: сама она не решает, тратить ли полчаса запросов на архив.
    /// </param>
    private IDisposable? _retryTimer;

    private void ShowRetry(string name, int page, RetryInfo info)
    {
        _retryTimer?.Dispose();
        var why = info.Status == 0 ? "сеть не ответила" : $"Авито ответил {info.Status}";
        var until = DateTime.Now + info.Wait;
        void Tick()
        {
            var left = Math.Max(0, (int)Math.Ceiling((until - DateTime.Now).TotalSeconds));
            Status.Text = $"«{name}», страница {page}: {why} — новая сессия, "
                          + (left > 0 ? $"повтор через {left} с" : "повторяю")
                          + $" (попытка {info.Attempt} из {info.Attempts})";
        }
        Tick();
        _retryTimer = DispatcherTimer.Run(() => { Tick(); return DateTime.Now < until; }, TimeSpan.FromSeconds(1));
    }

    /// <summary>До какого времени расписание не ходит на Авито после блока.</summary>
    private DateTime? _pausedUntil;

    private async Task<ScanEnd> ScanAsync(long id, bool deepen = true, bool scheduled = false)
    {
        if (_store.Search(id) is not { } spec) return ScanEnd.Failed;
        if (!await _scanGate.WaitAsync(0))
        {
            Status.Text = $"уже идёт сбор «{_scanningName}» — подождите";
            return ScanEnd.Busy;
        }
        var end = ScanEnd.Done;

        using var cts = new CancellationTokenSource();
        _scanCts = cts;
        _scanningName = spec.Name;
        SearchGlyph.Text = "";
        ToolTip.SetTip(BtnSearch, "Остановить сбор");
        Map.Collecting = true;
        RefreshSearchTiles();
        _scanScheduled = scheduled;
        Status.Text = $"{(scheduled ? "по расписанию: " : "")}собираю «{spec.Name}»…";
        // Повторы — в строку состояния, с обратным отсчётом: молчание во время
        // них выглядело как зависание.
        var page = 1;
        _client.OnRetry = info => Dispatcher.UIThread.Post(() => ShowRetry(spec.Name, page, info));
        _fill ??= new SearchFill(SearchField);
        _fill.Begin(TimeSpan.FromSeconds(Math.Ceiling(spec.MaxItems / 50.0) * _settings.DelaySeconds * 1.1 + 5));

        try
        {
            var result = await Task.Run(() => _scanner.ScanAsync(id, spec, progress =>
                Dispatcher.UIThread.Post(() =>
                {
                    page = progress.Page + 1;
                    _retryTimer?.Dispose();
                    Status.Text = $"{(scheduled ? "по расписанию: " : "")}собираю «{spec.Name}»: страница {progress.Page}, новых подошло {progress.Accepted} из {spec.MaxItems}"
                                  + (progress.OldestTs is { } o ? $", дошёл до {HoursText((AvitoStore.NowMs() - o) / 3_600_000.0)} назад" : "");
                    // Доля — по тому, что кончится раньше: потолок или период.
                    var part = (double)progress.Accepted / spec.MaxItems;
                    if (spec.OldestHours is { } h && progress.OldestTs is { } reached)
                        part = Math.Max(part, (AvitoStore.NowMs() - reached) / 3_600_000.0 / h);
                    _fill?.Report(part);
                    if (_searchId == id) ReloadRows(fresh: false);
                }), cts.Token, deepen), cts.Token);
            _fill?.End();
            Status.Text = Explain(spec, id, result);
            _pausedUntil = null;  // Авито снова пускает — пауза больше не нужна
        }
        catch (OperationCanceledException)
        {
            end = ScanEnd.Stopped;
            Status.Text = "сбор остановлен — собранное сохранено";
        }
        catch (AvitoBlockedException)
        {
            end = ScanEnd.Blocked;
            // Блок — стоп всего: стучаться дальше значит продлевать бан.
            // Расписание отдыхает час; ↻ руками работает и сейчас.
            _pausedUntil = DateTime.Now.AddHours(1);
            Status.Text = $"Авито не пустил — сбор остановлен, проверки по расписанию на паузе до {_pausedUntil:HH:mm}. "
                          + "Можно нажать ↻ на плитке, чтобы попробовать раньше, или включить прокси в настройках";
        }
        catch (Exception ex)
        {
            end = ScanEnd.Failed;
            Program.Log("SCAN", ex);
            Status.Text = "ошибка сбора: " + ex.Message;
        }
        finally
        {
            if (end != ScanEnd.Done) _fill?.Clear();
            _client.OnRetry = null;
            _retryTimer?.Dispose();
            _scanCts = null;
            _scanningName = null;
            Map.Collecting = false;
            SearchGlyph.Text = "";
            ToolTip.SetTip(BtnSearch, "Найти");
            _scanGate.Release();
            if (_searchId == id) ReloadRows(fresh: false);
            RefreshSearches();
        }
        return end;
    }

    /// <summary>
    /// Почему сбор остановился — словами, с тем, что делать дальше. Без этого
    /// «поставил 12 дней, а собралось за 12 часов» выглядит поломкой, хотя
    /// это потолок «сколько искать».
    /// </summary>
    private string Explain(SearchSpec spec, long id, ScanResult result)
    {
        var head = $"«{spec.Name}»: новых подошло {result.Accepted}";
        var reached = result.OldestTs is { } o ? (AvitoStore.NowMs() - o) / 3_600_000.0 : 0;
        switch (result.Stop)
        {
            case StopReason.Period:
                return $"{head} — дошёл до начала периода, {HoursText(spec.OldestHours)} назад";
            case StopReason.End:
                return $"{head} — выдача кончилась, собрано всё";
            case StopReason.Seen:
                return $"{head} — добрано всё новое с прошлой проверки";
            case StopReason.Exhausted:
                return $"{head} — дальше в выдаче почти одни повторы и копии тех же продавцов: три страницы подряд не дали нового. "
                       + "Сбор остановлен, чтобы не тратить запросы; на этом рынке разных предложений столько и есть";
            case StopReason.PageLimit:
                return $"{head} — Авито не отдаёт дальше 100-й страницы. Чтобы охватить период, сузьте поиск регионом или ценой";
        }

        // Потолок.
        if (spec.OldestHours is not { } period || result.Covered)
            return $"{head} — набран потолок {spec.MaxItems}";

        var covered = _store.CoveredTo(id) is { } to ? (AvitoStore.NowMs() - to) / 3_600_000.0 : reached;
        var total = _store.Summary(id).Accepted;
        var needed = covered > 0 ? (int)Math.Ceiling(total / covered * period) : 0;
        return $"{head} — набран потолок {spec.MaxItems}, охвачено {HoursText(covered)} из {HoursText(period)}. "
               + "Нажмите ↻ на плитке — следующий проход пойдёт глубже, собранное в потолок не считается"
               + (needed > total ? $"; на весь период нужно около {needed} объявлений." : ".");
    }

    private bool _scanScheduled;

    /// <param name="manual">
    /// Нажато руками — все поиски и вглубь. По расписанию — только те, за
    /// которыми просили следить, и только новое.
    /// </param>
    private async Task ScanAllAsync(CancellationToken ct, bool manual = false)
    {
        using var round = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _roundCts = round;
        try
        {
            foreach (var entry in _store.Searches().Where(e => manual || e.Spec.Watch))
            {
                if (round.IsCancellationRequested) return;
                var end = await ScanAsync(entry.Id, deepen: manual, scheduled: !manual);

                // Остановили руками или Авито не пускает — остальные поиски
                // ждут следующей проверки, а не стартуют один за другим.
                if (end is ScanEnd.Stopped or ScanEnd.Blocked) return;
            }
        }
        finally
        {
            if (_roundCts == round) _roundCts = null;
        }
    }

    /// <summary>
    /// Проверка по расписанию. Интервал с разбросом: ровно каждые десять минут —
    /// тоже отпечаток.
    /// </summary>
    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        try
        {
            // Первая проверка — через интервал, а не сразу после запуска:
            // открыть программу, чтобы посмотреть карту, не значит попросить
            // её идти на Авито.
            while (!ct.IsCancellationRequested)
            {
                var minutes = _settings.IntervalMinutes * (0.85 + Random.Shared.NextDouble() * 0.3);
                _nextRound = DateTime.Now.AddMinutes(minutes);
                UpdateStatus();
                await Task.Delay(TimeSpan.FromMinutes(minutes), ct);
                if (_pausedUntil is { } until && DateTime.Now < until) continue;
                await ScanAllAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void UpdateStatus()
    {
        if (_scanningName is not null || _packCts is not null) return;
        if (_pausedUntil is { } until && DateTime.Now < until) return;   // объяснение паузы не затирать
        if (!_store.Searches().Any(e => e.Spec.Watch))
        {
            if (Status.Text?.StartsWith("следующая", StringComparison.Ordinal) == true) Status.Text = "";
            return;
        }
        if (_nextRound is { } next && _settings.Monitor && (Status.Text?.Length ?? 0) < 90)
        {
            var left = Math.Max(0, (int)Math.Round((next - DateTime.Now).TotalMinutes));
            var tail = $"следующая проверка через {left} мин";
            var head = Status.Text?.Split(" · следующая")[0] ?? "";
            Status.Text = head.Length > 0 && !head.StartsWith("следующая", StringComparison.Ordinal) ? $"{head} · {tail}" : tail;
        }
    }

    // ---- паки ----------------------------------------------------------------

    private void ApplyPackColours()
    {
        var map = new Dictionary<long, int>();
        if (_breakdown is { } b)
            for (var i = 0; i < b.Packs.Count; i++)
                foreach (var id in b.Packs[i].AdIds)
                    map.TryAdd(id, i);
        Map.PackOf = map;
        UpdateLegend();
    }

    private async Task RunPacksAsync()
    {
        if (_searchId is not { } id || _store.Search(id) is not { } spec) return;
        if (string.IsNullOrWhiteSpace(_settings.LlmKey) && !string.IsNullOrWhiteSpace(LlmKey.Text)) SaveSettings();
        var provider = _settings.Provider;
        var key = _settings.LlmKey;
        if (string.IsNullOrWhiteSpace(key))
        {
            PacksSummary.Text = "Нужен ключ нейросети: откройте настройки (шестерёнка слева), выберите провайдера и вставьте ключ.";
            ShowRight(packs: true);
            return;
        }

        var brief = PackBrief.Build(string.IsNullOrEmpty(spec.Query) ? spec.Name : spec.Query, _allRows, AvitoStore.NowMs());
        if (brief.Numbered.Count < 3)
        {
            PacksSummary.Text = "Слишком мало объявлений для разбора — соберите хотя бы несколько десятков.";
            return;
        }

        using var cts = new CancellationTokenSource();
        _packCts = cts;
        PacksGlyph.Text = "";
        PacksLabel.Text = "Остановить разбор";
        PacksSummary.Text = $"{provider.Name} раскладывает {brief.Numbered.Count} объявлений на паки… обычно это полминуты–минута.";
        PackCards.Children.Clear();
        ShowRight(packs: true);

        try
        {
            var answer = await _llm.AskAsync(provider, key, _settings.ModelOrDefault, PackBrief.SystemPrompt, brief.Text, cts.Token);
            if (!answer.Ok)
            {
                PacksSummary.Text = "Не получилось: " + answer.Error;
                return;
            }

            if (PackJson.Read(answer.Text!) is not { } found)
            {
                PacksSummary.Text = "Модель ответила не в том виде — вот её ответ как есть:\n\n" + answer.Text;
                return;
            }

            // Номера из брифа — в объявления. Выдуманный номер просто не находит строки.
            var packs = found.Packs.Select(p => (
                p.Name,
                p.About,
                Verdict: Regex.Replace(p.Verdict, @"#(\d+)", m =>
                    brief.Row(int.Parse(m.Groups[1].Value)) is { } row ? $"{{ad:{row.Id}}}" : m.Value),
                Ads: (IReadOnlyList<long>)p.Ads.Select(brief.Row).OfType<MapRow>().Select(r => r.Id).ToList()))
                .Where(p => p.Ads.Count > 0)
                .ToList();

            _store.SaveBreakdown(id, found.Summary, _settings.ModelOrDefault, answer.Text!, packs);
            if (_searchId != id) return;
            _breakdown = _store.LoadBreakdown(id);
            ApplyPackColours();
            MetricPicker.SelectedIndex = (int)MapMetric.Pack;
            RenderPackCards();
        }
        catch (OperationCanceledException)
        {
            PacksSummary.Text = "Разбор остановлен.";
        }
        finally
        {
            _packCts = null;
            PacksGlyph.Text = "";
            PacksLabel.Text = _breakdown is null ? "Разложить на паки" : "Разложить заново";
        }
    }

    private void RenderPackCards()
    {
        if (_packCts is not null) return;
        PackCards.Children.Clear();
        PacksLabel.Text = _breakdown is null ? "Разложить на паки" : "Разложить заново";

        if (_breakdown is not { } breakdown)
        {
            PacksSummary.Text = _searchId is null
                ? "Сначала соберите поиск."
                : "Нейросеть разложит выдачу на паки — группы одинакового товара в одинаковом состоянии, где цены можно честно сравнивать: «iPhone 13 128 ГБ: б/у от частников», «… новые от магазинов», «чехлы — не телефоны».\n\n"
                  + (string.IsNullOrWhiteSpace(_settings.LlmKey) ? "Ключ нейросети задаётся в настройках — шестерёнка на рельсе слева." : "Нажмите «Разложить на паки».");
            return;
        }

        var rows = _allRows.ToDictionary(r => r.Id);
        var palette = Palette.Current;
        PacksSummary.Text = breakdown.Summary
                            + $"\n\n{breakdown.Packs.Count} {Plural(breakdown.Packs.Count, "пак", "пака", "паков")} · {DateTimeOffset.FromUnixTimeMilliseconds(breakdown.Created).ToLocalTime():dd.MM HH:mm} · {breakdown.Model}";

        for (var i = 0; i < breakdown.Packs.Count; i++)
        {
            var pack = breakdown.Packs[i];
            var members = pack.AdIds.Select(id => rows.GetValueOrDefault(id)).OfType<MapRow>().Where(r => r.Price > 0).ToList();
            var prices = members.Select(r => (double)r.Price!.Value).ToList();
            var median = Stat.Median(prices);

            var card = new Border { Padding = new Thickness(12, 10) };
            card.Classes.Add("tile");
            if (_activePack == pack.Id) card.Classes.Add("active");

            var head = new DockPanel();
            head.Children.Add(new Ellipse
            {
                Width = 10, Height = 10, Fill = new SolidColorBrush(palette.Hue(i)), Margin = new Thickness(0, 4, 8, 0),
                VerticalAlignment = VerticalAlignment.Top, [DockPanel.DockProperty] = Dock.Left,
            });
            head.Children.Add(new TextBlock { Text = pack.Name, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, FontSize = 14 });

            var body = new StackPanel { Spacing = 5 };
            body.Children.Add(head);
            var numbers = $"{members.Count} {Plural(members.Count, "объявление", "объявления", "объявлений")}";
            if (prices.Count > 0)
                numbers += $" · {MapView.ShortMoney(prices.Min())} – {MapView.ShortMoney(prices.Max())}, медиана {MapView.ShortMoney(median!.Value)}";
            var fresh = members.Count(r => !r.Bumped && r.Ad.SortTs > AvitoStore.NowMs() - 86_400_000);
            if (fresh > 0) numbers += $" · {fresh} свежих";
            body.Children.Add(Small(numbers));
            if (pack.About.Length > 0) body.Children.Add(new TextBlock { Text = pack.About, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Opacity = 0.85 });
            if (pack.Verdict.Length > 0) body.Children.Add(Verdict(pack.Verdict, rows));
            card.Child = body;

            var packId = pack.Id;
            var ids = pack.AdIds;
            card.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed) return;
                if (_activePack == packId)
                {
                    _activePack = null;
                    Map.ClearMarked();
                }
                else
                {
                    Map.MarkOnly(ids);
                    _activePack = packId;
                }
                RenderPackCards();
                RenderAds();
            };
            PackCards.Children.Add(card);
        }
    }

    /// <summary>
    /// Вывод модели со ссылками: «{ad:ID}» — нажимаемая цена объявления,
    /// которая приводит к нему на карте.
    /// </summary>
    private TextBlock Verdict(string text, Dictionary<long, MapRow> rows)
    {
        var block = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12.5 };
        var inlines = block.Inlines ??= [];
        var at = 0;
        foreach (Match m in Regex.Matches(text, @"\{ad:(\d+)\}"))
        {
            if (m.Index > at) inlines.Add(new Run(text[at..m.Index]));
            if (rows.TryGetValue(long.Parse(m.Groups[1].Value), out var row))
            {
                var link = new Button { Content = MapView.Money(row.Price), FontSize = 12.5, Padding = new Thickness(0) };
                link.Classes.Add("link");
                link.Click += (_, _) => { ShowRight(packs: false); Map.FocusOn(row); };
                inlines.Add(new InlineUIContainer(link) { BaselineAlignment = BaselineAlignment.TextBottom });
            }
            else
            {
                inlines.Add(new Run("(объявление ушло)") { Foreground = Brush("AppMutedBrush") });
            }
            at = m.Index + m.Length;
        }
        if (at < text.Length) inlines.Add(new Run(text[at..]));
        return block;
    }

    // ---- список объявлений -------------------------------------------------

    private void RenderAds()
    {
        AdRows.Children.Clear();
        var picked = Map.Picked;
        var rows = picked.Count > 0 ? Map.Rows.Where(r => picked.Contains(r.Id)).ToList() : Map.Rows.ToList();

        rows = Map.Metric switch
        {
            MapMetric.Deal => rows.OrderBy(r => Map.Value(r) ?? 9).ToList(),
            MapMetric.Pack => rows.OrderBy(r => Map.Value(r) ?? 99).ThenBy(r => r.Price).ToList(),
            _ => rows.OrderByDescending(r => Map.Value(r) ?? double.MinValue).ToList(),
        };

        var pack = _breakdown?.Packs.FirstOrDefault(p => p.Id == _activePack);
        AdsTitle.Text = pack is not null ? $"{pack.Name}: {rows.Count}"
            : picked.Count > 0 ? $"Выделено: {rows.Count}" : $"Объявления: {Map.Rows.Count}";
        SegAds.Content = $"Объявления {Map.Rows.Count}";
        BtnClearPick.IsVisible = picked.Count > 0;

        foreach (var row in rows.Take(300)) AdRows.Children.Add(AdRow(row));
        if (rows.Count > 300) AdRows.Children.Add(new TextBlock { Text = $"и ещё {rows.Count - 300}…", Margin = new Thickness(16, 8), Opacity = 0.6 });
    }

    private Control AdRow(MapRow row)
    {
        var image = new Image { Width = 52, Height = 52, Stretch = Stretch.UniformToFill };
        _ = LoadInto(image, row.Ad.Image, 104);

        var sub = string.Join(" · ", new[]
        {
            MapView.FormatAge(row.AgeDays(Map.NowMs, Map.ByCreation)),
            row.Ad.SellerName.Length > 0 ? row.Ad.SellerName : row.Ad.Location,
            row.Bumped ? "поднято" : "",
        }.Where(s => s.Length > 0));

        var column = MetricColumn(row);
        var price = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        price.Children.Add(new TextBlock { Text = MapView.Money(row.Price), FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Right });
        if (column.Text.Length > 0)
            price.Children.Add(new TextBlock { Text = column.Text, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right, Foreground = column.Brush ?? Brush("AppMutedBrush") });

        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0) };
        texts.Children.Add(new TextBlock { Text = row.Ad.Title, TextTrimming = TextTrimming.CharacterEllipsis });
        texts.Children.Add(new TextBlock { Text = sub, FontSize = 12, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis });

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("52,*,Auto") };
        grid.Children.Add(new Border { CornerRadius = new CornerRadius(5), ClipToBounds = true, Child = image });
        Grid.SetColumn(texts, 1);
        Grid.SetColumn(price, 2);
        grid.Children.Add(texts);
        grid.Children.Add(price);

        var border = new Border { Child = grid };
        border.Classes.Add("row");
        if (row.Rejected is not null) border.Opacity = 0.45;
        if (Map.Selected?.Id == row.Id) border.BorderBrush = Brush("AccentFillColorDefaultBrush");
        border.PointerEntered += (_, _) => Map.Hover(row);
        border.PointerExited += (_, _) => { if (Map.Hovered?.Id == row.Id) Map.Hover(null); };
        border.PointerPressed += (_, e) =>
        {
            if (e.ClickCount == 2) Open(row.Ad.Url);
            else Map.FocusOn(row);
        };
        return border;
    }

    private (string Text, IBrush? Brush) MetricColumn(MapRow row) => Map.Metric switch
    {
        MapMetric.Deal when Map.Median is { } m && row.Price is { } p => (Delta(p / m), p < m ? Brush("AppCheapBrush") : Brush("AppDearBrush")),
        MapMetric.Drop when row.DropPercent > 0 => ($"−{row.DropPercent:0}%", Brush("AppCheapBrush")),
        MapMetric.Rating when row.Ad.SellerRating is { } r => ($"★ {r:0.0}", null),
        MapMetric.Reviews when row.Ad.SellerReviews is { } n => ($"{n} отз.", null),
        MapMetric.Bumps when row.Bumps > 0 || row.Bumped => (row.Bumps > 0 ? $"↑{row.Bumps}" : "↑", null),
        MapMetric.Pack when Map.PackOf.TryGetValue(row.Id, out var i) && _breakdown is { } b && i < b.Packs.Count =>
            (Trim(b.Packs[i].Name, 26), new SolidColorBrush(Palette.Current.Hue(i))),
        _ => ("", null),
    };

    private static string Trim(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    private static string Delta(double ratio)
    {
        var d = (ratio - 1) * 100;
        return $"{(d > 0 ? "+" : "−")}{Math.Abs(d):0}%";
    }

    private void RenderStats()
    {
        var rows = Map.Rows;
        if (rows.Count == 0)
        {
            Stats.Text = "";
            return;
        }
        var prices = rows.Where(r => r.Rejected is null).Select(r => (double)r.Price!.Value).ToList();
        var day = rows.Count(r => !r.Bumped && r.Ad.SortTs > Map.NowMs - 86_400_000);
        var bumped = rows.Count(r => r.Bumped);
        var zone = rows.Count(Map.InZone);
        var lines = new List<string>();
        if (prices.Count > 0)
            lines.Add($"медиана {MapView.Money(Map.Median)}, половина цен в {MapView.Money(Stat.Quantile(prices, 0.25))} – {MapView.Money(Stat.Quantile(prices, 0.75))}");
        lines.Add($"новых за сутки {day} · поднятых {Math.Round(100.0 * bumped / rows.Count)}%" + (Map.ShowZone && zone > 0 ? $" · в зоне выгоды {zone}" : ""));
        lines.Add("размер точки — отзывов у продавца, кольцо — поднятое");
        Stats.Text = string.Join("\n", lines);
    }

    // ---- карточка над картой -----------------------------------------------

    private long? _cardFor;
    private bool _cardHasWarnings;

    private void UpdateCard()
    {
        var row = Map.Selected ?? Map.Hovered;
        if (row is null)
        {
            Card.IsVisible = false;
            _cardFor = null;
            return;
        }

        if (_cardFor != row.Id)
        {
            _cardFor = row.Id;
            var ad = row.Ad;
            var now = Map.NowMs;
            CardTitle.Text = ad.Title;
            CardPrice.Text = MapView.Money(ad.Price);
            if (Map.Median is { } m && ad.Price is { } p)
            {
                CardDelta.Text = Delta(p / m) + " к медиане";
                CardDelta.Foreground = p < m ? Brush("AppCheapBrush") : Brush("AppDearBrush");
            }
            else
            {
                CardDelta.Text = "";
            }

            var warnings = new List<string>();
            if (MapView.Suspicious(row, Map.Median)) warnings.Add($"Подозрительно дёшево: меньше {MapView.SuspiciousRatio * 100:0}% медианы");
            if (row.Rejected is { } reason) warnings.Add("Отсеяно поиском: " + reason);
            if (row.DropPercent > 0) warnings.Add($"Подешевело на {row.DropPercent:0}%, было {MapView.Money(row.MaxPrice)}");
            CardWarn.Text = string.Join("\n", warnings);
            _cardHasWarnings = warnings.Count > 0;
            CardWarn.Foreground = row.DropPercent > 0 && warnings.Count == 1 ? Brush("AppCheapBrush") : Brush("AppWarningBrush");

            string Ago(long ms) => MapView.FormatAge(Math.Max(1.0 / 1440, (now - ms) / 86_400_000.0));
            CardWhen.Text = row.Bumped
                ? $"поднято {Ago(ad.SortTs)} назад · " + (row.HasEstimate
                    ? $"создано ≈ {Ago(row.CreatedEst)} назад (оценка по номеру), точно не позже чем {Ago(row.CreatedBy)}"
                    : $"создано не позже чем {Ago(row.CreatedBy)} назад")
                : $"опубликовано {Ago(ad.SortTs)} назад";
            CardSeller.Text = string.Join(" · ", new[]
            {
                ad.SellerName.Length > 0 ? ad.SellerName + (ad.IsCompany ? " (компания)" : "") : (ad.IsCompany ? "компания" : ""),
                ad.SellerRating is { } r ? $"★ {r:0.0}" : "",
                ad.SellerReviews is { } n ? $"{n} отз." : "",
            }.Where(s => s.Length > 0));
            CardPlace.Text = string.Join(" · ", new[] { ad.Location, ad.Metro, ad.Condition, ad.Delivery ? "доставка" : "" }.Where(s => s.Length > 0));

            CardBadges.Children.Clear();
            var badges = (ad.Promoted ? new[] { "Продвинуто" } : []).Concat(ad.BadgeList);
            if (Map.PackOf.TryGetValue(row.Id, out var packIndex) && _breakdown is { } b && packIndex < b.Packs.Count)
                badges = badges.Prepend("пак: " + b.Packs[packIndex].Name);
            foreach (var badge in badges)
                CardBadges.Children.Add(new Border
                {
                    BorderBrush = Brush("AppMutedBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 0), Margin = new Thickness(0, 2, 4, 0),
                    Child = new TextBlock { Text = badge, FontSize = 10.5, Opacity = 0.85 },
                });

            CardImage.Source = null;
            CardImage.IsVisible = ad.Image.Length > 0;
            _ = LoadInto(CardImage, ad.Image, 540, () => _cardFor == row.Id);
        }

        // Под курсором — маленькая, полупрозрачная и сквозная: фото, цена и
        // начало заголовка, карта под ней видна, а мышь, заехав на карточку,
        // не теряет точку. Выбранная щелчком — разворачивается целиком,
        // плотная и нажимаемая: её читают и из неё открывают объявление.
        var pinned = Map.Selected?.Id == row.Id;
        Card.Opacity = pinned ? 1 : 0.62;
        Card.IsHitTestVisible = pinned;
        Card.Width = pinned ? 270 : 165;
        CardImage.Height = pinned ? 165 : 92;
        CardTitle.MaxLines = pinned ? 0 : 2;
        CardTitle.TextTrimming = pinned ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        CardTitle.FontSize = pinned ? 14 : 11.5;
        CardPrice.FontSize = pinned ? 17 : 13;
        CardDelta.IsVisible = pinned;
        CardWarn.IsVisible = pinned && _cardHasWarnings;
        foreach (var detail in new Control[] { CardWhen, CardSeller, CardPlace, CardBadges, CardActions }) detail.IsVisible = pinned;
        Card.IsVisible = true;
        UpdateCardPosition();
    }

    /// <summary>Рядом с точкой, но не на ней и не за краем карты.</summary>
    private void UpdateCardPosition()
    {
        if (!Card.IsVisible || (Map.Selected ?? Map.Hovered) is not { } row) return;
        Card.Measure(Size.Infinity);
        var size = Card.DesiredSize;
        var area = MapArea.Bounds.Size;
        var at = Map.ScreenOf(row);
        double x, y;
        if (at is { } p)
        {
            x = p.X + 18;
            if (x + size.Width > area.Width - 8) x = p.X - size.Width - 18;
            y = p.Y - size.Height / 2;
        }
        else
        {
            x = area.Width - size.Width - 12;
            y = 100;
        }
        Canvas.SetLeft(Card, Math.Max(8, x));
        Canvas.SetTop(Card, Math.Clamp(y, 8, Math.Max(8, area.Height - size.Height - 8)));
    }

    // ---- разбор рынка ------------------------------------------------------

    /// <summary>
    /// Рынок объявления — его пак, если выдачу разложила нейросеть: внутри
    /// пака цены и продавцы про один товар. Без разбора — весь поиск.
    /// </summary>
    private void OpenMarket(MapRow row)
    {
        if (_searchId is not { } id) return;
        var pack = _breakdown?.Packs.FirstOrDefault(p => p.AdIds.Contains(row.Id));
        var market = pack is null ? _allRows : _allRows.Where(r => pack.AdIds.Contains(r.Id)).ToList();
        var name = pack?.Name ?? (_store.Search(id)?.Name ?? "") + " — вся выдача";

        // Сделки по отзывам — по продавцам этого рынка: прибавка отзывов из
        // истории сбора и отзывы с их страниц, если их читали.
        var keys = market.Select(r => SellerLimit.Key(r.Ad)).OfType<string>().ToHashSet();
        var spec = _store.Search(id);
        var query = pack?.Name ?? (string.IsNullOrEmpty(spec?.Query) ? spec?.Name ?? "" : spec.Query);
        var deals = Deals.Build(market.Where(r => r.Rejected is null).ToList(), query, _store.SellerStats(keys), _store.Profiles(keys), AvitoStore.NowMs());

        var report = MarketReport.Build(row, market, name, _store.GoneAds(id), _store.DepthScans(id) >= 2, AvitoStore.NowMs(), deals);
        var keep = SheetHost.IsVisible && _marketFor == row.Id ? SheetScroll.Offset : default;
        _marketKey = $"{id}:{pack?.Name ?? "*"}";
        _marketTitle = pack?.Name ?? (spec?.Name ?? "");
        SheetScroll.Content = MarketSheet.Build(report, Brush, Open, CloseMarket, DetailSection(report), InsightSection(report));
        SheetScroll.Offset = keep;
        var reopening = SheetHost.IsVisible && _marketFor == row.Id;
        _marketFor = row.Id;
        if (reopening) return;

        SheetHost.IsVisible = true;
        SheetBackdrop.Opacity = 0;
        SheetFrame.Opacity = 0;
        SheetFrame.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("translateX(64px)");
        Dispatcher.UIThread.Post(() =>
        {
            SheetBackdrop.Opacity = 1;
            SheetFrame.Opacity = 1;
            SheetFrame.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("translateX(0px)");
        }, DispatcherPriority.Background);
    }

    private long? _marketFor;
    private CancellationTokenSource? _detailCts;
    private DetailFetcher? _fetcher;

    /// <summary>Сколько объявлений уточнять за раз: само объявление и самые свежие из его рынка.</summary>
    private const int DetailBatch = 15;

    /// <summary>
    /// «Уточнить с Авито»: само объявление и до четырнадцати соседей по рынку,
    /// которых ещё не открывали, — по одному, с паузами, в невидимом браузере.
    /// Пятнадцати хватает, чтобы спица спроса встала на просмотры, и это пара
    /// минут, а не полчаса. Никаких окон, как сбор в NicheMap: ход — полоской.
    /// </summary>
    private Control DetailSection(MarketReport report)
    {
        var targets = report.Market.Where(r => r.Detail is null)
            .OrderByDescending(r => r.Id == report.Ad.Id)
            .ThenByDescending(r => r.Ad.SortTs)
            .Take(DetailBatch)
            .ToList();

        var button = new Button
        {
            Content = targets.Count == 0 ? "Всё уточнено" : $"Уточнить с Авито — {targets.Count} {Plural(targets.Count, "объявление", "объявления", "объявлений")}",
            IsEnabled = targets.Count > 0 && _detailCts is null,
            FontWeight = FontWeight.SemiBold, Padding = new Thickness(14, 6),
        };
        var check = new Button { Content = "Пройти проверку", IsVisible = false, Padding = new Thickness(14, 6), Margin = new Thickness(10, 0, 0, 0) };
        var status = new TextBlock
        {
            Text = report.Detailed > 0
                ? $"уже уточнено {report.Detailed} из {report.Market.Count}: полное описание, просмотры, дата"
                : "полное описание, просмотры и дата есть только на странице объявления — откроем её незаметно, без окон",
            FontSize = 12.5, Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
        };

        // Полоска хода — та же SearchFill, что у поля поиска.
        var bar = new Border { Height = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 2, 0, 0) };
        var fill = new SearchFill(bar);

        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            await FetchDetailsAsync(targets, status, check, fill, report.Ad);
        };

        var row = new DockPanel();
        DockPanel.SetDock(button, Dock.Left);
        DockPanel.SetDock(check, Dock.Left);
        row.Children.Add(button);
        row.Children.Add(check);
        status.Margin = new Thickness(14, 0, 0, 0);
        row.Children.Add(status);
        return new StackPanel { Spacing = 6, Children = { row, bar, ReviewsSection(report) } };
    }

    private string _marketKey = "";
    private string _marketTitle = "";
    private CancellationTokenSource? _insightCts;

    /// <summary>
    /// «Мнение покупателей»: отзывы ниши — нейросети. Разбор хранится с рынком
    /// (поиск и пак) и не перезапрашивается сам: за ответ платит человек.
    /// </summary>
    private Control? InsightSection(MarketReport report)
    {
        if (report.Deals is not { Profiles: > 0 } deals) return null;
        var nicheOnly = deals.Niche.Count >= 10;
        var reviews = nicheOnly ? deals.Niche : deals.All;
        var market = _marketKey;
        var title = _marketTitle;

        var button = new Button { FontWeight = FontWeight.SemiBold, Padding = new Thickness(14, 6) };
        var status = new TextBlock { FontSize = 12.5, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
        void Ready()
        {
            button.Content = $"Разобрать отзывы нейросетью — {Math.Min(reviews.Count, ReviewBrief.MaxReviews)}";
            button.IsEnabled = reviews.Count >= 5;
            status.Text = reviews.Count < 5
                ? "мало отзывов — прочитайте отзывы продавцов выше"
                : (nicheOnly ? "уйдут отзывы на товары этой ниши" : "отзывов именно на нишу мало — уйдут все отзывы продавцов рынка") + $" · {_settings.Provider.Name}";
        }
        Ready();
        button.Click += async (_, _) =>
        {
            if (_insightCts is not null)
            {
                _insightCts.Cancel();
                return;
            }
            if (string.IsNullOrWhiteSpace(_settings.LlmKey))
            {
                status.Text = "нужен ключ нейросети — шестерёнка на рельсе слева";
                return;
            }
            using var cts = new CancellationTokenSource();
            _insightCts = cts;
            button.Content = "Остановить";
            status.Text = $"{_settings.Provider.Name} читает {Math.Min(reviews.Count, ReviewBrief.MaxReviews)} отзывов… обычно полминуты";
            try
            {
                var answer = await _llm.AskAsync(_settings.Provider, _settings.LlmKey, _settings.ModelOrDefault,
                    ReviewBrief.SystemPrompt, ReviewBrief.Build(title, reviews, nicheOnly), cts.Token);
                if (!answer.Ok)
                {
                    status.Text = "не получилось: " + answer.Error;
                }
                else if (ReviewFinding.Read(answer.Text) is not { } found)
                {
                    status.Text = "модель ответила не в том виде — попробуйте ещё раз";
                }
                else
                {
                    _store.SaveInsight(market, _settings.ModelOrDefault, Math.Min(reviews.Count, ReviewBrief.MaxReviews), found);
                    if (SheetHost.IsVisible && _marketKey == market && _allRows.FirstOrDefault(r => r.Id == report.Ad.Id) is { } row)
                        OpenMarket(row);
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                status.Text = "разбор остановлен";
            }
            finally
            {
                _insightCts = null;
            }
            button.Content = $"Разобрать отзывы нейросетью — {Math.Min(reviews.Count, ReviewBrief.MaxReviews)}";
        };

        if (_store.LoadInsight(market) is { } saved)
        {
            button.Content = "разобрать заново";
            button.Classes.Add("link");
            button.FontWeight = FontWeight.Normal;
            var meta = $"{saved.Reviews} отзывов · {DateTimeOffset.FromUnixTimeMilliseconds(saved.Created).ToLocalTime():dd.MM HH:mm} · {saved.Model}";
            return MarketSheet.Insight(saved.Finding, meta, Brush, button);
        }

        var row = new DockPanel();
        DockPanel.SetDock(button, Dock.Left);
        row.Children.Add(button);
        row.Children.Add(status);
        return row;
    }

    /// <summary>Сколько продавцов читать за раз и как давно прочитанное считать свежим.</summary>
    private const int ProfileBatch = 12;
    private static readonly TimeSpan ProfileFresh = TimeSpan.FromDays(3);

    /// <summary>
    /// «Отзывы продавцов»: главные продавцы рынка — по числу объявлений, до
    /// двенадцати, — по одному в невидимом браузере. Прочитанные за последние
    /// три дня не перечитываются.
    /// </summary>
    private Control ReviewsSection(MarketReport report)
    {
        var sellers = report.Market
            .Where(r => r.Ad.SellerLink.Length > 0 && SellerLimit.Key(r.Ad) is not null)
            .GroupBy(r => SellerLimit.Key(r.Ad)!)
            .OrderByDescending(g => g.Count())
            .Select(g => (Key: g.Key, Link: g.First().Ad.SellerLink, Name: g.First().Ad.SellerName))
            .ToList();
        var known = _store.Profiles(sellers.Select(s => s.Key));
        var cutoff = AvitoStore.NowMs() - (long)ProfileFresh.TotalMilliseconds;
        var targets = sellers.Where(s => !known.TryGetValue(s.Key, out var p) || p.FetchedAt < cutoff).Take(ProfileBatch).ToList();

        var button = new Button
        {
            Content = targets.Count == 0 ? "Отзывы прочитаны" : $"Отзывы продавцов — {targets.Count}",
            IsEnabled = targets.Count > 0 && _detailCts is null,
            FontWeight = FontWeight.SemiBold, Padding = new Thickness(14, 6),
        };
        var check = new Button { Content = "Пройти проверку", IsVisible = false, Padding = new Thickness(14, 6), Margin = new Thickness(10, 0, 0, 0) };
        var status = new TextBlock
        {
            Text = known.Count > 0
                ? $"прочитаны отзывы {known.Count} из {sellers.Count} продавцов рынка"
                : "отзыв оставляют только после сделки — по отзывам продавцов видно, что в нише покупают и чем недовольны",
            FontSize = 12.5, Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(14, 0, 0, 0),
        };
        var bar = new Border { Height = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 2, 0, 0) };
        var fill = new SearchFill(bar);

        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            await FetchProfilesAsync(targets, status, check, fill, report.Ad);
        };

        var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        DockPanel.SetDock(button, Dock.Left);
        DockPanel.SetDock(check, Dock.Left);
        row.Children.Add(button);
        row.Children.Add(check);
        row.Children.Add(status);
        return new StackPanel { Spacing = 6, Children = { row, bar } };
    }

    /// <summary>
    /// Проверка «вы не робот» — окно только по нажатию: человек проходит её,
    /// закрывает окно, и та же страница открывается снова уже с его куками.
    /// </summary>
    private async Task WaitForCheckAsync(Button check, TextBlock status, CancellationToken ct)
    {
        status.Text = "Авито просит подтвердить, что вы не робот. Нажмите «Пройти проверку», пройдите её и закройте окно — чтение продолжится";
        var passed = new TaskCompletionSource();
        void Show(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _fetcher?.ShowCheck(() => passed.TrySetResult());
        check.IsVisible = true;
        check.Click += Show;
        try
        {
            await passed.Task.WaitAsync(ct);
        }
        finally
        {
            check.Click -= Show;
            check.IsVisible = false;
        }
    }

    private async Task FetchProfilesAsync(IReadOnlyList<(string Key, string Link, string Name)> targets, TextBlock status, Button check, SearchFill fill, MapRow studied)
    {
        using var cts = new CancellationTokenSource();
        _detailCts = cts;
        _fetcher ??= new DetailFetcher(this);
        fill.Begin(TimeSpan.FromSeconds(targets.Count * 12));
        var done = 0;
        var reviews = 0;
        try
        {
            for (var i = 0; i < targets.Count; i++)
            {
                var (key, link, name) = targets[i];
                status.Text = $"читаю отзывы {i + 1} из {targets.Count}: {name}";
                var (profile, blocked) = await _fetcher.FetchProfileAsync(link, cts.Token);
                while (profile is null && blocked)
                {
                    await WaitForCheckAsync(check, status, cts.Token);
                    (profile, blocked) = await _fetcher.FetchProfileAsync(link, cts.Token);
                }
                if (!_fetcher.Available)
                {
                    status.Text = "встроенный браузер не запустился — нужен Microsoft Edge WebView2 Runtime";
                    fill.Clear();
                    return;
                }
                if (profile is not null)
                {
                    _store.SaveProfile(key, link, profile);
                    done++;
                    reviews += profile.Reviews.Count;
                }
                fill.Report((i + 1.0) / targets.Count);
                if (i < targets.Count - 1)
                    await Task.Delay(TimeSpan.FromSeconds(4 + Random.Shared.NextDouble() * 4), cts.Token);
            }
            status.Text = $"прочитано продавцов: {done} из {targets.Count}, отзывов: {reviews}";
            fill.End();
        }
        catch (OperationCanceledException)
        {
            status.Text = $"остановлено: прочитано продавцов {done}";
            fill.Clear();
        }
        finally
        {
            _detailCts = null;
            _fetcher?.Blank();
        }

        if (done > 0 && SheetHost.IsVisible && _marketFor == studied.Id)
            if (_allRows.FirstOrDefault(r => r.Id == studied.Id) is { } fresh) OpenMarket(fresh);
    }

    private async Task FetchDetailsAsync(IReadOnlyList<MapRow> targets, TextBlock status, Button check, SearchFill? fill, MapRow studied)
    {
        using var cts = new CancellationTokenSource();
        _detailCts = cts;
        _fetcher ??= new DetailFetcher(this);
        fill?.Begin(TimeSpan.FromSeconds(targets.Count * 10));
        var done = 0;
        var closed = 0;
        try
        {
            for (var i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                status.Text = $"уточняю {i + 1} из {targets.Count}: {target.Ad.Title}";
                var (detail, blocked) = await _fetcher.FetchAsync(target.Ad.Url, cts.Token);

                // Проверка вместо страницы. Окно — только по нажатию: человек
                // проходит проверку, закрывает окно, и та же страница
                // открывается снова уже с его куками.
                while (detail is null && blocked)
                {
                    status.Text = "Авито просит подтвердить, что вы не робот. Нажмите «Пройти проверку», пройдите её и закройте окно — уточнение продолжится";
                    var passed = new TaskCompletionSource();
                    void Show(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _fetcher.ShowCheck(() => passed.TrySetResult());
                    check.IsVisible = true;
                    check.Click += Show;
                    try
                    {
                        await passed.Task.WaitAsync(cts.Token);
                    }
                    finally
                    {
                        check.Click -= Show;
                        check.IsVisible = false;
                    }
                    status.Text = $"уточняю {i + 1} из {targets.Count}: {target.Ad.Title}";
                    (detail, blocked) = await _fetcher.FetchAsync(target.Ad.Url, cts.Token);
                }

                if (!_fetcher.Available)
                {
                    status.Text = "встроенный браузер не запустился — нужен Microsoft Edge WebView2 Runtime";
                    fill?.Clear();
                    return;
                }
                if (detail is not null)
                {
                    _store.SaveDetail(target.Id, detail);
                    done++;
                    if (detail.Closed) closed++;
                }
                fill?.Report((i + 1.0) / targets.Count);
                if (i < targets.Count - 1)
                    await Task.Delay(TimeSpan.FromSeconds(4 + Random.Shared.NextDouble() * 4), cts.Token);
            }
            status.Text = (done == targets.Count ? $"уточнено {done}" : $"уточнено {done} из {targets.Count} — у остальных страница не отдала описание и просмотры")
                          + (closed > 0 ? $"; {closed} уже сняты с публикации — проданы или убраны" : "");
            fill?.End();
        }
        catch (OperationCanceledException)
        {
            status.Text = $"остановлено: уточнено {done}";
            fill?.Clear();
        }
        finally
        {
            _detailCts = null;
            _fetcher?.Blank();
        }

        // Пересобрать разбор с новыми данными — тот же лист, на том же месте.
        if (done > 0 && SheetHost.IsVisible && _marketFor == studied.Id)
        {
            ReloadRows(fresh: false);
            if (_allRows.FirstOrDefault(r => r.Id == studied.Id) is { } fresh) OpenMarket(fresh);
        }
    }

    private void CloseMarket()
    {
        if (!SheetHost.IsVisible) return;
        _detailCts?.Cancel();
        _marketFor = null;
        SheetBackdrop.Opacity = 0;
        SheetFrame.Opacity = 0;
        SheetFrame.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("translateX(64px)");
        DispatcherTimer.RunOnce(() => { if (SheetFrame.Opacity == 0) SheetHost.IsVisible = false; }, TimeSpan.FromMilliseconds(240));
    }

    private static async Task LoadInto(Image image, string url, int width, Func<bool>? stillWanted = null)
    {
        if (string.IsNullOrEmpty(url)) return;
        var bitmap = await Thumbnails.GetAsync(url, width);
        if (bitmap is not null && (stillWanted?.Invoke() ?? true)) image.Source = bitmap;
    }

    // ---- легенда -----------------------------------------------------------

    private void UpdateLegend()
    {
        var palette = Palette.Current;
        var metric = (MapMetric)Math.Max(0, MetricPicker.SelectedIndex);
        var gradient = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative) };

        (string lo, string hi) = metric switch
        {
            MapMetric.Deal => ("дешевле", "дороже"),
            MapMetric.Drop => ("0%", "−30%"),
            MapMetric.Rating => ("3.5", "5.0"),
            MapMetric.Reviews => ("1", "10 000"),
            MapMetric.Bumps => ("0", "10+"),
            _ => (_breakdown is null ? "нет разбора" : "", ""),
        };

        if (metric == MapMetric.Deal)
        {
            gradient.GradientStops.Add(new GradientStop(palette.Cheap, 0));
            gradient.GradientStops.Add(new GradientStop(palette.Mid, 0.5));
            gradient.GradientStops.Add(new GradientStop(palette.Dear, 1));
        }
        else if (metric == MapMetric.Pack)
        {
            // Цвета паков — полосами, а не плавным переходом: это категории.
            var count = Math.Max(1, _breakdown?.Packs.Count ?? 1);
            for (var i = 0; i < count; i++)
            {
                gradient.GradientStops.Add(new GradientStop(palette.Hue(i), (double)i / count));
                gradient.GradientStops.Add(new GradientStop(palette.Hue(i), (double)(i + 1) / count));
            }
        }
        else
        {
            for (var i = 0; i < palette.Ramp.Length; i++)
                gradient.GradientStops.Add(new GradientStop(palette.Ramp[i], (double)i / (palette.Ramp.Length - 1)));
        }

        LegendBar.Background = gradient;
        LegendLo.Text = lo;
        LegendHi.Text = hi;
    }

    // ---- настройки ---------------------------------------------------------

    private LlmProvider SelectedProvider() => LlmProviders.All[Math.Max(0, Vendor.SelectedIndex)];

    private void UpdateVendorHint()
    {
        var provider = SelectedProvider();
        VendorHint.Text = provider.Hint;
        if (!_loadingControls && LlmProviders.All.Any(p => p.DefaultModel == LlmModel.Text))
            LlmModel.Text = provider.DefaultModel;
    }

    private void UpdateModelLabel() => ModelLabel.Text = $"{_settings.Provider.Name} · {_settings.ModelOrDefault}";

    private void SaveSettings()
    {
        _settings.Vendor = SelectedProvider().Vendor;
        _settings.LlmKey = (LlmKey.Text ?? "").Trim();
        _settings.Model = (LlmModel.Text ?? "").Trim();
        _settings.TelegramToken = (TgToken.Text ?? "").Trim();
        _settings.TelegramChat = (TgChat.Text ?? "").Trim();
        _settings.NotifyFirstScan = NotifyFirst.IsChecked == true;
        _settings.IntervalMinutes = Interval.Value;
        _settings.DelaySeconds = Delay.Value;
        _settings.Proxy = (ProxyBox.Text ?? "").Trim();
        _settings.ProxyChangeUrl = (ProxyChange.Text ?? "").Trim();

        var wasMonitoring = _settings.Monitor;
        _settings.Monitor = MonitorOn.IsChecked == true;
        _settings.Save();

        // Сеть пересобирается, только если поменялось то, что её касается, —
        // иначе каждая буква ключа роняла бы сессию с Авито.
        _settings.BrowserScan = BrowserScan.IsChecked == true;
        var network = (_settings.Proxy, _settings.ProxyChangeUrl, _settings.DelaySeconds, _settings.NotifyFirstScan, _settings.BrowserScan);
        if (_scanCts is null && network != _builtFor)
        {
            _client.Dispose();
            (_client, _scanner) = BuildScanner();
            _builtFor = network;
        }

        // И расписание — только если его меняли: перезапуск начинает с
        // проверки через 20 секунд, и сохранение ключа запускало бы сбор.
        if (_settings.Monitor != wasMonitoring || (_settings.Monitor && _settings.IntervalMinutes != _monitorInterval))
        {
            _monitorInterval = _settings.IntervalMinutes;
            _monitorCts.Cancel();
            _monitorCts = new CancellationTokenSource();
            _nextRound = null;
            if (_settings.Monitor) _ = MonitorLoopAsync(_monitorCts.Token);
        }

        UpdateModelLabel();
        RenderPackCards();
        UpdateCapLabel();
        SettingsSaved.Text = SecretStore.IsEncrypted
            ? "Сохраняется само. Ключи зашифрованы под вашей учётной записью Windows."
            : "Сохраняется само. На этой системе ключи хранятся без шифрования.";
    }

    private (string, string, double, bool, bool) _builtFor;
    private double _monitorInterval;
    private DispatcherTimer? _saveTimer;

    /// <summary>
    /// Настройки сохраняются сами, через полсекунды после правки.
    ///
    /// Кнопка «Сохранить» стояла внизу длинной панели, под Telegram и прокси,
    /// и ключ, вставленный в поле, оставался в поле: «Проверить» с ним
    /// работал, а разбор говорил «нужен ключ». Вставил — значит, сохранил.
    /// </summary>
    private void ScheduleSave()
    {
        if (_loadingControls) return;
        _saveTimer?.Stop();
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer?.Stop();
            SaveSettings();
        };
        _saveTimer.Start();
    }

    private async Task TestLlmAsync()
    {
        var provider = SelectedProvider();
        LlmTestResult.Text = "спрашиваю…";
        var answer = await _llm.AskAsync(provider, (LlmKey.Text ?? "").Trim(),
            string.IsNullOrWhiteSpace(LlmModel.Text) ? provider.DefaultModel : LlmModel.Text.Trim(),
            "Отвечай одним словом.", "Скажи «работает».");
        LlmTestResult.Text = answer.Ok ? $"Работает: «{answer.Text!.Trim()}». Ключ сохранён." : "Не работает: " + answer.Error;
        if (answer.Ok) SaveSettings();
    }

    // ---- прочее ------------------------------------------------------------

    private void Open(string url)
    {
        if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            _ = launcher.LaunchUriAsync(uri);
    }

    private static string Plural(int n, string one, string few, string many)
    {
        var m10 = n % 10;
        var m100 = n % 100;
        return m10 == 1 && m100 != 11 ? one : m10 is >= 2 and <= 4 && (m100 < 12 || m100 > 14) ? few : many;
    }

    /// <summary>
    /// Окно — в пределах экрана, с заголовком на виду.
    ///
    /// 1500×900 — это размер в точках, а не в пикселях: при масштабе Windows
    /// 125–150% окно выходило больше экрана, заголовок уезжал за верхний
    /// край, и ухватить окно, чтобы вернуть его, было не за что. Поэтому
    /// размер ограничивается рабочей областью монитора, а сохранённое место
    /// берётся, только если оно всё ещё лежит на каком-нибудь мониторе.
    /// </summary>
    private void PlaceOnScreen()
    {
        if (Screens.Primary is not { } primary) return;
        var all = Screens.All;

        var savedAt = _settings.WindowX is { } sx && _settings.WindowY is { } sy ? new PixelPoint(sx, sy) : (PixelPoint?)null;
        var screen = savedAt is { } at ? all.FirstOrDefault(s => s.WorkingArea.Contains(at + new PixelPoint(60, 15))) ?? primary : primary;
        var area = screen.WorkingArea;
        var scale = screen.Scaling;
        var maxWidth = area.Width / scale;
        var maxHeight = area.Height / scale;

        var width = Math.Min(_settings.WindowWidth > 0 ? _settings.WindowWidth : 1500, maxWidth * 0.95);
        var height = Math.Min(_settings.WindowHeight > 0 ? _settings.WindowHeight : 900, maxHeight * 0.95);
        Width = Math.Max(Math.Min(MinWidth, maxWidth), width);
        Height = Math.Max(Math.Min(MinHeight, maxHeight), height);

        var pixelWidth = (int)(Width * scale);
        var pixelHeight = (int)(Height * scale);
        var position = savedAt is { } p && screen.WorkingArea.Contains(p + new PixelPoint(60, 15))
            ? p
            : new PixelPoint(area.X + (area.Width - pixelWidth) / 2, area.Y + (area.Height - pixelHeight) / 2);

        // Заголовок — всегда на экране, иначе окно не ухватить.
        position = new PixelPoint(
            Math.Clamp(position.X, area.X - pixelWidth + 120, area.Right - 120),
            Math.Clamp(position.Y, area.Y, Math.Max(area.Y, area.Bottom - 60)));
        Position = position;

        if (_settings.Maximized || maxWidth < 1100 || maxHeight < 650) WindowState = WindowState.Maximized;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        _settings.Maximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            _settings.WindowWidth = Width;
            _settings.WindowHeight = Height;
            _settings.WindowX = Position.X;
            _settings.WindowY = Position.Y;
        }
        _settings.Save();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _fetcher?.Dispose();
        _monitorCts.Cancel();
        _scanCts?.Cancel();
        _packCts?.Cancel();
        base.OnClosed(e);
    }

    /// <summary>
    /// <c>--snapshot файл.png</c>: снимок окна для проверки без человека у
    /// экрана. <c>--pack N</c> — показать N-й пак, <c>--pick</c> — выбрать
    /// самое дешёвое объявление, <c>--light</c> — светлая тема,
    /// <c>--pane filters|settings</c>, <c>--terms</c> — открыть воронку.
    /// </summary>
    private async Task SnapshotAsync(string path)
    {
        if (_args.Contains("--light")) ToggleTheme();
        if (Arg("--pane") is { } pane) ShowPane(pane == "filters" ? 1 : pane == "settings" ? 2 : 0);
        await Task.Delay(2500);
        if (Arg("--pack") is { } n && int.TryParse(n, out var index) && PackCards.Children.Count > index && _breakdown is { } b)
        {
            Map.MarkOnly(b.Packs[index].AdIds);
            _activePack = b.Packs[index].Id;
            RenderPackCards();
            RenderAds();
        }
        if (_args.Contains("--pick") && Map.Rows.Where(r => r.Price > 0).MinBy(r => r.Price) is { } cheapest) Map.Select(cheapest);
        if (_args.Contains("--hover") && Map.Rows.Where(r => r.Price > 0).MinBy(r => r.Price) is { } hovered) Map.Hover(hovered);
        if (_args.Contains("--market") && Map.Rows.Where(r => r.Price > 0).MinBy(r => r.Price) is { } studied) OpenMarket(studied);
        if (Arg("--detail") is { } count && int.TryParse(count, out var detailCount) && SheetHost.IsVisible)
        {
            // Проверка уточнения без человека: n объявлений, итог — в файл рядом со снимком.
            var targets = _store.MapRows(_searchId!.Value).Where(r => r.Rejected is null && r.Detail is null).OrderByDescending(r => r.Ad.SortTs).Take(detailCount).ToList();
            var status = new TextBlock();
            await FetchDetailsAsync(targets, status, new Button(), null, targets[0]);
            File.WriteAllText(Path.ChangeExtension(path, ".detail.txt"), status.Text + "\n" + string.Join("\n\n",
                _store.MapRows(_searchId!.Value).Where(r => r.Detail is not null).Take(detailCount)
                    .Select(r => $"{r.Ad.Title} | {r.Detail!.Views} просм. (+{r.Detail.ViewsToday}) | {r.Detail.Date}\n{r.Detail.Params}\n{r.Detail.Description}")));
        }
        if (_args.Contains("--fill"))
        {
            _fill ??= new SearchFill(SearchField);
            _fill.Begin(TimeSpan.FromSeconds(20));
            _fill.Report(0.4);
        }
        if (_args.Contains("--ads")) ShowRight(packs: false);
        if (_args.Contains("--terms")) BtnTerms.Flyout?.ShowAt(BtnTerms);
        await Task.Delay(2500);

        var size = new PixelSize((int)Bounds.Width, (int)Bounds.Height);
        using var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));
        bitmap.Render(this);
        bitmap.Save(path);

        // Лист разбора длиннее экрана — его низ снимается отдельно.
        if (_args.Contains("--market") && SheetHost.IsVisible)
        {
            SheetScroll.Offset = new Vector(0, 100_000);
            await Task.Delay(600);
            using var bottom = new RenderTargetBitmap(size, new Vector(96, 96));
            bottom.Render(this);
            bottom.Save(Path.ChangeExtension(path, ".bottom.png"));
        }

        // Всплывающая панель живёт в своём окне и в снимок окна не попадает —
        // снимаем её отдельно.
        if (_args.Contains("--terms") && BtnTerms.Flyout is Flyout { Content: Control content })
        {
            var fs = new PixelSize((int)content.Bounds.Width + 8, (int)content.Bounds.Height + 8);
            if (fs.Width > 10)
            {
                using var flyout = new RenderTargetBitmap(fs, new Vector(96, 96));
                flyout.Render(content);
                flyout.Save(Path.ChangeExtension(path, ".terms.png"));
            }
        }
        Close();
    }
}
