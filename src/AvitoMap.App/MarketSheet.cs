using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using AvitoMap.Core.Analysis;

namespace AvitoMap.App;

/// <summary>
/// Разбор рынка объявления — лист, который въезжает поверх карты.
///
/// Картинки, а не таблицы: каждая карточка отвечает на один вопрос одним
/// графиком и одной строкой над ним. Числа остаются там, где их нужно
/// проверить, — на спицах паутины и на столбиках.
/// </summary>
public static class MarketSheet
{
    /// <param name="detail">Блок «Уточнить с Авито» — его собирает окно: там живёт браузер.</param>
    /// <param name="insight">Блок «Мнение покупателей» — его собирает окно: там нейросеть и ключ.</param>
    public static Control Build(MarketReport r, Func<string, IBrush> brush, Action<string> open, Action close, Control? detail = null, Control? insight = null)
    {
        var root = new StackPanel { Margin = new Thickness(26, 20, 26, 30), Spacing = 16 };
        root.Children.Add(Header(r, brush, open, close));
        if (detail is not null) root.Children.Add(detail);

        // Описание целиком — только у уточнённого: в выдаче оно обрезано.
        if (r.Ad.Detail is { Closed: true })
        {
            root.Children.Add(Card("Снято с публикации", "страница объявления говорит, что его уже нет — продали или убрали",
                new TextBlock { Text = "На карте оно осталось с последней цены; в спросе рынка учтено как ушедшее.", FontSize = 13, TextWrapping = TextWrapping.Wrap }, brush));
        }
        else if (r.Ad.Detail is { } d)
        {
            var text = new StackPanel { Spacing = 8 };
            if (d.Views is { } v)
                text.Children.Add(new TextBlock
                {
                    Text = $"{v} просмотров" + (d.ViewsToday is { } t ? $", сегодня +{t}" : "") + (d.Date.Length > 0 ? $" · {d.Date}" : ""),
                    FontWeight = FontWeight.SemiBold, FontSize = 13,
                });
            if (d.Params.Length > 0) text.Children.Add(new TextBlock { Text = d.Params, FontSize = 12.5, Opacity = 0.8, TextWrapping = TextWrapping.Wrap });
            text.Children.Add(new TextBlock { Text = d.Description, FontSize = 13, TextWrapping = TextWrapping.Wrap, LineHeight = 19 });
            root.Children.Add(Card("Описание и характеристики", "со страницы объявления", text, brush));
        }

        // Паутина и итог рядом: форма слева, её смысл справа.
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("500,*") };
        top.Children.Add(Card("Рынок для продавца", "больше — лучше для того, кто приходит без отзывов и без продвижения",
            new RadarChart { Report = r }, brush));
        var verdict = Verdict(r, brush);
        Grid.SetColumn(verdict, 1);
        top.Children.Add(verdict);
        root.Children.Add(top);

        var head = r.Market.OrderByDescending(m => m.Ad.SortTs).Take(MarketReport.TopOfFeed).Count();
        var fresh = r.Flow.Sum(d => d.Fresh);
        var raised = r.Flow.Sum(d => d.Raised);
        var gone = r.Flow.Sum(d => d.Gone);
        var adReviews = r.Ad.Ad.SellerReviews ?? 0;

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,16,*"), RowDefinitions = new RowDefinitions("Auto,16,Auto,16,Auto") };
        void Put(Control control, int row, int column)
        {
            Grid.SetRow(control, row);
            Grid.SetColumn(control, column);
            grid.Children.Add(control);
        }

        Put(Card("Где эта цена",
            r.Percentile is { } pc
                ? (pc >= 0.5 ? $"дешевле {pc:P0} предложений этого рынка" : $"дороже {1 - pc:P0} предложений этого рынка")
                : "сравнить не с чем",
            new PriceStrip { Report = r }, brush), 0, 0);
        Put(Card("Новичок пробивается",
            $"продавцам до {MarketReport.SmallSeller} отзывов без продвижения достаётся {r.Feed.Newcomers} из {head} верхних мест",
            new FeedMix { Report = r }, brush), 0, 2);
        Put(Card("Актуальный спрос",
            (r.KnowsGone ? $"за две недели вышло {fresh} новых и {raised} вернулись наверх, ушло {gone}"
                         : $"за две недели вышло {fresh} новых и {raised} вернулись наверх; ушедших пока не видно — нужны повторные проверки"),
            new FlowBars { Report = r }, brush), 2, 0);
        Put(Card("Спрос поделён",
            $"три крупнейших продавца держат {r.Top3Share:P0} объявлений, всего продавцов {r.SellerCount}",
            new SellerBars { Report = r }, brush), 2, 2);
        if (r.Views.Count > 0)
            Put(Card("Просмотры в день",
                $"уточнено {r.Views.Count} объявлений рынка" + (r.Views.Count < MarketReport.MinViewed ? $" — для спицы спроса нужно хотя бы {MarketReport.MinViewed}" : ""),
                new ViewsBars { Report = r }, brush), 4, 2);
        Put(Card("Мелкий конкурент",
            adReviews > 0 ? $"у продавца этого объявления {adReviews} {Reviews(adReviews)}" : "у продавца этого объявления отзывов нет",
            new ReviewBins { Report = r }, brush), 4, 0);
        root.Children.Add(grid);

        // Отзывы — отдельным блоком: это другой вид знания. Остальное лист
        // выводит из выдачи, а здесь — что люди на самом деле купили.
        if (r.Deals is { Any: true } deals)
        {
            var title = new TextBlock { Text = "Что заходит — по отзывам", FontSize = 17, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) };
            root.Children.Add(title);
            root.Children.Add(Card("Сделки по дням",
                deals.Profiles > 0
                    ? $"{deals.NicheReviews} отзывов на товары ниши из {deals.AllReviews} у {deals.Profiles} продавцов" + (deals.PerSellerMonth is { } pm ? $" · типичный продавец ≈{pm:0.#} сделок в месяц" : "")
                    : "отзывы продавцов ещё не читали — нажмите «Отзывы продавцов» выше",
                new DealsBars { Report = r }, brush));
            if (insight is not null) root.Children.Add(insight);

            var pair = new Grid { ColumnDefinitions = new ColumnDefinitions("*,16,*") };
            if (deals.TopItems.Count > 0)
                pair.Children.Add(Card("Что покупают", "товары ниши, по которым оставили отзывы", new TopItemsBars { Report = r }, brush));
            if (deals.Scores.Sum() > 0)
            {
                var scores = new StackPanel { Spacing = 10 };
                scores.Children.Add(new ScoreBar { Report = r });
                foreach (var q in deals.Complaints)
                    scores.Children.Add(new TextBlock
                    {
                        Text = $"{q.Score}★ · {q.Item}\n«{(q.Text.Length > 220 ? q.Text[..220] + "…" : q.Text)}»",
                        FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Opacity = 0.85,
                    });
                var card = Card("Оценки покупателей", deals.Complaints.Count > 0 ? "и свежие недовольные — что не заходит" : "недовольных среди прочитанных нет", scores, brush);
                Grid.SetColumn(card, 2);
                pair.Children.Add(card);
            }
            if (pair.Children.Count > 0) root.Children.Add(pair);
        }

        return root;
    }

    private static Control Header(MarketReport r, Func<string, IBrush> brush, Action<string> open, Action close)
    {
        var ad = r.Ad.Ad;
        var image = new Image { Width = 112, Height = 112, Stretch = Stretch.UniformToFill };
        _ = Load(image, ad.Image);

        var median = Stat.Median(r.Prices);
        var price = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        price.Children.Add(new TextBlock { Text = MapView.Money(ad.Price), FontSize = 24, FontWeight = FontWeight.SemiBold });
        if (median is { } m && ad.Price is { } p && m > 0)
        {
            var delta = (p / m - 1) * 100;
            price.Children.Add(new TextBlock
            {
                Text = $"{(delta > 0 ? "+" : "−")}{Math.Abs(delta):0}% к медиане рынка",
                VerticalAlignment = VerticalAlignment.Center, FontSize = 13,
                Foreground = brush(p < m ? "AppCheapBrush" : "AppDearBrush"),
            });
        }

        var text = new StackPanel { Spacing = 4, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = ad.Title, FontSize = 17, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        text.Children.Add(price);
        text.Children.Add(new TextBlock
        {
            Text = $"Рынок: {r.MarketName} · {r.Market.Count} объявлений · {r.SellerCount} продавцов",
            FontSize = 12.5, Opacity = 0.7, TextWrapping = TextWrapping.Wrap,
        });
        var link = new Button { Content = "Открыть на Авито →", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 4, 0, 0) };
        link.Classes.Add("link");
        link.Click += (_, _) => open(ad.Url);
        text.Children.Add(link);

        var shut = new Button { Content = "✕", FontSize = 16, Padding = new Thickness(10, 4), VerticalAlignment = VerticalAlignment.Top };
        shut.Classes.Add("flat");
        ToolTip.SetTip(shut, "Закрыть разбор (Esc)");
        shut.Click += (_, _) => close();

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("112,*,Auto") };
        grid.Children.Add(new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = image, VerticalAlignment = VerticalAlignment.Top });
        Grid.SetColumn(text, 1);
        Grid.SetColumn(shut, 2);
        grid.Children.Add(text);
        grid.Children.Add(shut);
        return grid;
    }

    /// <summary>Итог паутины одним числом и каждая спица одной строкой — то, из чего форма сложилась.</summary>
    private static Control Verdict(MarketReport r, Func<string, IBrush> brush)
    {
        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(18, 34, 0, 0) };
        var score = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        score.Children.Add(new TextBlock
        {
            Text = r.Overall is { } o ? o.ToString("0.00", CultureInfo.GetCultureInfo("ru-RU")) : "—",
            FontSize = 40, FontWeight = FontWeight.SemiBold,
            Foreground = r.Overall is { } v ? new SolidColorBrush(Shade(v)) : brush("AppMutedBrush"),
        });
        score.Children.Add(new TextBlock
        {
            Text = r.Overall is { } w
                ? "оценка рынка\n" + (w >= 0.67 ? "простор для новичка" : w >= 0.34 ? "зайти можно, но тесно" : "рынок держат крупные")
                : "оценка рынка\nмало данных — меньше трёх спиц",
            VerticalAlignment = VerticalAlignment.Center, FontSize = 13, Opacity = 0.8,
        });
        panel.Children.Add(score);

        // Доверие — полосой: про нас, а не про рынок.
        var trust = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(0, 0, 0, 6) };
        trust.Children.Add(new TextBlock { Text = "доверие", FontSize = 12, Opacity = 0.65, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
        var track = new Border { Height = 6, CornerRadius = new CornerRadius(3), Background = brush("AppLineBrush"), VerticalAlignment = VerticalAlignment.Center };
        track.Child = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(3),
            Background = brush("AccentFillColorDefaultBrush"), Width = 220 * r.Trust,
        };
        Grid.SetColumn(track, 1);
        trust.Children.Add(track);
        panel.Children.Add(trust);

        foreach (var axis in r.Axes)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            line.Children.Add(new Avalonia.Controls.Shapes.Ellipse
            {
                Width = 9, Height = 9, VerticalAlignment = VerticalAlignment.Center,
                Fill = axis.Score is { } s ? new SolidColorBrush(Shade(s)) : brush("AppMutedBrush"),
            });
            line.Children.Add(new TextBlock { Text = axis.Label, FontWeight = FontWeight.SemiBold, FontSize = 12.5 });
            line.Children.Add(new TextBlock { Text = axis.Reading, FontSize = 12.5, Opacity = 0.7, TextWrapping = TextWrapping.Wrap, MaxWidth = 360 });
            ToolTip.SetTip(line, axis.Rule);
            panel.Children.Add(line);
        }
        return panel;
    }

    private static string Reviews(int n) =>
        n % 10 == 1 && n % 100 != 11 ? "отзыв" : n % 10 is >= 2 and <= 4 && (n % 100 < 12 || n % 100 > 14) ? "отзыва" : "отзывов";

    private static Color Shade(double score)
    {
        var light = Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light;
        return score switch
        {
            < 0.34 => Color.Parse(light ? "#a8342a" : "#e2645c"),
            < 0.67 => Color.Parse(light ? "#96690c" : "#e0b04a"),
            _ => Color.Parse(light ? "#1f7a43" : "#6fce93"),
        };
    }

    /// <summary>
    /// Разбор отзывов нейросетью: итог, за что хвалят и на что жалуются —
    /// полосами по числу отзывов, с цитатами, — что берут и совет новичку.
    /// </summary>
    public static Control Insight(AvitoMap.Core.Ai.ReviewFinding f, string meta, Func<string, IBrush> brush, Control? again)
    {
        var body = new StackPanel { Spacing = 12 };
        if (f.Summary.Length > 0) body.Children.Add(new TextBlock { Text = f.Summary, FontSize = 13.5, TextWrapping = TextWrapping.Wrap, LineHeight = 20 });

        var max = Math.Max(1, f.Praise.Concat(f.Complaints).Select(p => p.Count).DefaultIfEmpty(1).Max());
        Control Points(string title, IReadOnlyList<AvitoMap.Core.Ai.ReviewPoint> points, string colour)
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 13.5 });
            if (points.Count == 0) panel.Children.Add(new TextBlock { Text = "не нашлось", FontSize = 12.5, Opacity = 0.6 });
            foreach (var p in points)
            {
                var row = new StackPanel { Spacing = 3 };
                var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                head.Children.Add(new TextBlock { Text = p.Point, FontSize = 13, TextWrapping = TextWrapping.Wrap });
                var count = new TextBlock { Text = p.Count > 0 ? $"{p.Count}" : "", FontSize = 12, Opacity = 0.7, Margin = new Thickness(8, 0, 0, 0) };
                Grid.SetColumn(count, 1);
                head.Children.Add(count);
                row.Children.Add(head);
                row.Children.Add(new Border
                {
                    Height = 5, CornerRadius = new CornerRadius(2.5), HorizontalAlignment = HorizontalAlignment.Left,
                    Width = Math.Max(6, 300.0 * Math.Max(p.Count, 1) / max), Background = brush(colour),
                });
                foreach (var q in p.Quotes.Take(2))
                    row.Children.Add(new TextBlock { Text = $"«{q}»", FontSize = 12, Opacity = 0.65, TextWrapping = TextWrapping.Wrap, FontStyle = FontStyle.Italic });
                panel.Children.Add(row);
            }
            return panel;
        }

        var pair = new Grid { ColumnDefinitions = new ColumnDefinitions("*,24,*") };
        pair.Children.Add(Points("За что хвалят", f.Praise, "AppCheapBrush"));
        var bad = Points("На что жалуются", f.Complaints, "AppWarningBrush");
        Grid.SetColumn(bad, 2);
        pair.Children.Add(bad);
        body.Children.Add(pair);

        if (f.Sells.Count > 0)
        {
            var chips = new WrapPanel();
            chips.Children.Add(new TextBlock { Text = "Берут: ", FontWeight = FontWeight.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            foreach (var s in f.Sells.Take(10))
                chips.Children.Add(new Border
                {
                    BorderBrush = brush("AppLineBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(7, 2), Margin = new Thickness(0, 2, 6, 2),
                    Child = new TextBlock { Text = s, FontSize = 12 },
                });
            body.Children.Add(chips);
        }
        if (f.Advice.Length > 0)
            body.Children.Add(new Border
            {
                Background = brush("AppPaneBrush"), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 8),
                Child = new TextBlock { Text = "Совет новичку: " + f.Advice, FontSize = 13, TextWrapping = TextWrapping.Wrap },
            });

        var foot = new DockPanel();
        if (again is not null)
        {
            DockPanel.SetDock(again, Dock.Right);
            foot.Children.Add(again);
        }
        foot.Children.Add(new TextBlock { Text = meta, FontSize = 11.5, Opacity = 0.55, VerticalAlignment = VerticalAlignment.Center });
        body.Children.Add(foot);
        return Card("Мнение покупателей", "что нейросеть прочла в отзывах ниши", body, brush);
    }

    private static Border Card(string title, string verdict, Control chart, Func<string, IBrush> brush)
    {
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 14 });
        body.Children.Add(new TextBlock { Text = verdict, FontSize = 12.5, Opacity = 0.72, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
        body.Children.Add(chart);
        return new Border
        {
            Background = brush("AppOverlayBrush"), BorderBrush = brush("AppLineBrush"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(16, 12), Child = body,
        };
    }

    private static async Task Load(Image image, string url)
    {
        if (await Thumbnails.GetAsync(url, 240) is { } bitmap) image.Source = bitmap;
    }
}
