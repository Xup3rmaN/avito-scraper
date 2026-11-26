using System.Runtime.InteropServices;
using Avalonia.Controls;
using AvitoMap.Core.Model;
using Microsoft.Web.WebView2.Core;

namespace AvitoMap.App;

/// <summary>
/// Открывает страницу объявления в невидимом браузере и читает с неё то, чего
/// нет в выдаче: полное описание, просмотры, дату, характеристики.
///
/// Браузер, а не запрос из кода — и это проверено: на страницах объявлений
/// Авито отвечает запросу 439 даже из «прогретой» сессии, а выдачу при этом
/// отдаёт. WebView2 — тот же Edge, что у человека, со своими куками и
/// скриптами.
///
/// Невидимый, как сбор в NicheMap: никаких окон во время работы. Движок
/// привязан к окну программы, но сам не показывается — WebView2 грузит и
/// исполняет страницы со скрытым контроллером. Окно появляется, только если
/// Авито вместо страницы показал проверку и человек сам нажал «Пройти
/// проверку»: тогда тот же движок, с теми же куками, переезжает в маленькое
/// окно, а после — обратно, в невидимость.
/// </summary>
public sealed class DetailFetcher : IDisposable
{
    /// <summary>
    /// Читает страницу. data-marker — разметка самого Авито; запасные пути —
    /// на случай, если её переименуют. «blocked» — страница проверки вместо
    /// объявления.
    /// </summary>
    private const string Script = """
        (function(){
          var q=function(s){var e=document.querySelector(s);return e?(e.innerText||'').trim():'';};
          var d=q('[data-marker="item-view/item-description"]')||q('[itemprop="description"]');
          var head=(document.title||'')+' '+(document.body?document.body.innerText.slice(0,500):'');
          var blocked=!d&&/Доступ ограничен|Подтвердите, что вы не робот|captcha|Слишком много запросов/i.test(head);
          var closed=!d&&/снято с публикации|Объявление закрыто|Срок размещения .* истёк/i.test(document.body?document.body.innerText.slice(0,3000):'');
          return JSON.stringify({blocked:blocked,closed:closed,description:d,
            views:q('[data-marker="item-view/total-views"]'),
            today:q('[data-marker="item-view/today-views"]'),
            date:q('[data-marker="item-view/item-date"]'),
            params:q('[data-marker="item-view/item-params"]')||q('#bx_item-params')});
        })()
        """;

    /// <summary>
    /// Читает страницу продавца: рейтинг, «Активные» и «Завершённые», «На
    /// Авито с …» и последние отзывы — дату, роль, что купили, текст и оценку
    /// (она лежит в разметке: meta itemprop="ratingValue"). Имена авторов не
    /// читаются вовсе.
    /// </summary>
    private const string ProfileScript = """
        (function(){
          var q=function(s){var e=document.querySelector(s);return e?(e.innerText||'').trim():'';};
          var reviews=[];
          for(var i=0;i<30;i++){
            var p='[data-marker="review('+i+')';
            var r=document.querySelector(p+'"]'); if(!r)break;
            var m=r.querySelector('meta[itemprop="ratingValue"]');
            reviews.push({subtitle:q(p+'/header/subtitle"]'),stage:q(p+'/stage"]'),item:q(p+'/itemTitle"]'),
              text:q(p+'/text-section/text"]'),score:m?m.getAttribute('content'):''});
          }
          var rating=q('[data-marker="profile/score"]');
          var body=document.body?document.body.innerText:'';
          var blocked=!rating&&!reviews.length&&/Доступ ограничен|не робот|captcha|Слишком много запросов/i.test((document.title||'')+' '+body.slice(0,500));
          var since=(body.match(/На Авито с [^\n]+/)||[''])[0];
          return JSON.stringify({blocked:blocked,rating:rating,summary:q('[data-marker="profile/summary"]'),
            active:q('[data-marker="extended_profile_tabs/tab(active)"]'),
            completed:q('[data-marker="extended_profile_tabs/tab(closed)"]'),since:since,reviews:reviews});
        })()
        """;

    private readonly Window _owner;
    private CoreWebView2Controller? _controller;
    private TaskCompletionSource? _loaded;
    private Window? _checkWindow;

    public DetailFetcher(Window owner) => _owner = owner;

    /// <summary>Нет движка WebView2 — уточнять нечем; окно скажет об этом словами.</summary>
    public bool Available { get; private set; } = OperatingSystem.IsWindows();

    private static IntPtr Handle(Window window) => window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;

    private async Task<CoreWebView2?> Engine()
    {
        if (_controller is not null) return _controller.CoreWebView2;
        if (!Available) return null;
        try
        {
            var folder = Path.Combine(AppSettings.Folder, "browser");
            Directory.CreateDirectory(folder);
            var environment = await CoreWebView2Environment.CreateAsync(null, folder);
            _controller = await environment.CreateCoreWebView2ControllerAsync(Handle(_owner));
            _controller.IsVisible = false;
            _controller.CoreWebView2.Settings.IsStatusBarEnabled = false;
            _controller.CoreWebView2.NavigationCompleted += (_, _) => _loaded?.TrySetResult();
            return _controller.CoreWebView2;
        }
        catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or COMException or InvalidOperationException)
        {
            Program.Log("WEBVIEW2", ex);
            Available = false;
            return null;
        }
    }

    /// <summary>
    /// Одна страница: загрузить, дождаться разметки, прочесть. Страница
    /// собирается скриптами уже после «загружено», поэтому чтение повторяется,
    /// пока не появится описание или просмотры, — до десяти секунд.
    /// </summary>
    public async Task<(AdDetail? Detail, bool Blocked)> FetchAsync(string url, CancellationToken ct)
    {
        await _turn.WaitAsync(ct);
        try { return await FetchCoreAsync(url, ct); }
        finally { _turn.Release(); }
    }

    private async Task<(AdDetail? Detail, bool Blocked)> FetchCoreAsync(string url, CancellationToken ct)
    {
        if (await Engine() is not { } engine) return (null, false);

        var loaded = _loaded = new TaskCompletionSource();
        engine.Navigate(url);
        await Task.WhenAny(loaded.Task, Task.Delay(TimeSpan.FromSeconds(30), ct));

        var blocked = false;
        for (var attempt = 0; attempt < 14; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            string? result = null;
            try
            {
                result = await engine.ExecuteScriptAsync(Script);
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                // Страница ещё не готова говорить — следующий заход.
            }

            var (detail, isBlocked) = AdDetail.FromPage(result, Core.Storage.AvitoStore.NowMs());
            if (detail is not null) return (detail, false);
            blocked = isBlocked;
            await Task.Delay(TimeSpan.FromMilliseconds(700), ct);
        }
        return (null, blocked);
    }

    /// <summary>
    /// Профиль продавца. Отзывы подгружаются после страницы, поэтому чтение
    /// повторяется, пока не появятся отзывы — или рейтинг без отзывов, когда
    /// отзывов у продавца и правда нет.
    /// </summary>
    public async Task<(SellerProfile? Profile, bool Blocked)> FetchProfileAsync(string url, CancellationToken ct)
    {
        await _turn.WaitAsync(ct);
        try { return await FetchProfileCoreAsync(url, ct); }
        finally { _turn.Release(); }
    }

    private async Task<(SellerProfile? Profile, bool Blocked)> FetchProfileCoreAsync(string url, CancellationToken ct)
    {
        if (await Engine() is not { } engine) return (null, false);

        var loaded = _loaded = new TaskCompletionSource();
        engine.Navigate(url);
        await Task.WhenAny(loaded.Task, Task.Delay(TimeSpan.FromSeconds(30), ct));

        SellerProfile? best = null;
        var blocked = false;
        for (var attempt = 0; attempt < 16; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            string? result = null;
            try
            {
                result = await engine.ExecuteScriptAsync(ProfileScript);
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
            }

            var (profile, isBlocked) = SellerProfile.FromPage(result, Core.Storage.AvitoStore.NowMs());
            blocked = isBlocked;
            if (profile is not null)
            {
                best = profile;
                if (profile.Reviews.Count > 0 || profile.ReviewCount is 0 || attempt >= 6) return (profile, false);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(700), ct);
        }
        return (best, best is null && blocked);
    }

    /// <summary>
    /// Показать проверку Авито человеку — только по его нажатию. Тот же
    /// движок переезжает в маленькое окно: куки, которые даст пройденная
    /// проверка, остаются у невидимого браузера, и уточнение продолжается.
    /// </summary>
    public void ShowCheck(Action closed)
    {
        if (_controller is null || _checkWindow is not null) return;
        var window = new Window
        {
            Title = "Проверка Авито — пройдите её и закройте окно",
            Width = 720, Height = 640, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        _checkWindow = window;
        window.Opened += (_, _) =>
        {
            _controller.ParentWindow = Handle(window);
            Fit(window);
            _controller.IsVisible = true;
        };
        window.SizeChanged += (_, _) => Fit(window);
        window.Closed += (_, _) =>
        {
            _controller.IsVisible = false;
            _controller.ParentWindow = Handle(_owner);
            _checkWindow = null;
            closed();
        };
        window.Show(_owner);
    }

    private void Fit(Window window)
    {
        if (_controller is null) return;
        var scale = window.RenderScaling;
        _controller.Bounds = new System.Drawing.Rectangle(0, 0,
            (int)(window.ClientSize.Width * scale), (int)(window.ClientSize.Height * scale));
    }

    /// <summary>Один движок — одна страница за раз: сбор и уточнение встают в очередь.</summary>
    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>
    /// Страница выдачи целиком, как её видит браузер, — для того же разбора,
    /// что и ответ на запрос из кода: JSON в script[data-mfe-state] лежит в
    /// разметке и после того, как страница ожила.
    ///
    /// Проверку файрвола движок проходит сам: первый ответ бывает 439, а
    /// через секунду-другую скрипт Авито пускает дальше — поэтому ждём, пока
    /// появится выдача, а не верим первому коду. -1 — браузера нет.
    /// </summary>
    public async Task<(int Status, string Body)> FetchPageAsync(string url, CancellationToken ct)
    {
        await _turn.WaitAsync(ct);
        try
        {
            if (await Engine() is not { } engine) return (-1, "");
            var status = 0;
            void Done(object? s, CoreWebView2NavigationCompletedEventArgs e) => status = e.HttpStatusCode;
            engine.NavigationCompleted += Done;
            try
            {
                var loaded = _loaded = new TaskCompletionSource();
                engine.Navigate(url);
                await Task.WhenAny(loaded.Task, Task.Delay(TimeSpan.FromSeconds(30), ct));

                for (var attempt = 0; attempt < 24; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    var ready = await engine.ExecuteScriptAsync("!!document.querySelector('script[data-mfe-state]')");
                    if (ready == "true")
                    {
                        var html = await engine.ExecuteScriptAsync("document.documentElement.outerHTML");
                        return (200, System.Text.Json.JsonSerializer.Deserialize<string>(html) ?? "");
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(600), ct);
                }

                // Выдача так и не появилась — отдать, что есть: разбор узнает
                // страницу проверки, и сбор пойдёт по обычным повторам.
                var body = System.Text.Json.JsonSerializer.Deserialize<string>(await engine.ExecuteScriptAsync("document.documentElement.outerHTML")) ?? "";
                return (status is 0 or 200 ? 439 : status, body);
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or System.Text.Json.JsonException)
            {
                return (0, "");
            }
            finally
            {
                engine.NavigationCompleted -= Done;
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>Забыть куки — следующая страница пойдёт новой сессией.</summary>
    public async Task ResetAsync()
    {
        if (await Engine() is not { } engine) return;
        try { engine.CookieManager.DeleteAllCookies(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }

    public void Blank()
    {
        try { _controller?.CoreWebView2.Navigate("about:blank"); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }

    public void Dispose()
    {
        _checkWindow?.Close();
        _controller?.Close();
        _controller = null;
    }
}
