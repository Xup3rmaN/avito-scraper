using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AvitoMap.App;

/// <summary>
/// Полоска, наливающая поле поиска, пока идёт сбор. Перенесено из NicheMap.
///
/// То же, что и заливка кнопок, но для поля: работа показана там, где её
/// запустили. Полоса под кнопкой сказала бы то же самое, но в стороне, и глаз
/// успел бы уйти.
///
/// Серая и полупрозрачная, а не коралловая. Поле поиска стоит поверх карты и
/// само просвечивает — точки под ним должны оставаться читаемыми. Акцентная
/// заливка сделала бы из него самую яркую вещь на экране ровно в тот момент,
/// когда смотреть надо на карту, куда приезжают объявления.
///
/// Заливка идёт по факту: сбор знает, сколько объявлений ему нужно и сколько уже
/// есть. Часы остаются подстраховкой на случай, если выдача иссякнет раньше
/// цели.
/// </summary>
public sealed class SearchFill
{
    /// <summary>Докуда доходит заливка сама. Дальше — только по факту.</summary>
    private const double Edge = 0.92;

    private readonly Border _field;

    private DateTimeOffset _began;
    private double _shown;
    private double? _reported;
    private TimeSpan _toEdge = TimeSpan.FromSeconds(45);

    private int _run;

    public SearchFill(Border field)
    {
        _field = field;
    }

    public void Begin(TimeSpan? expected = null)
    {
        _toEdge = expected ?? TimeSpan.FromSeconds(45);
        _began = DateTimeOffset.UtcNow;
        _shown = 0;
        _reported = null;

        Run(Tick);
    }

    /// <summary>Сколько роликов из нужных уже собрано.</summary>
    public void Report(double part)
    {
        var want = Math.Clamp(part, 0, 1) * Edge;

        if (_reported is { } had && want <= had) return;

        _reported = want;
    }

    /// <summary>
    /// Подвигает полосу, когда доля неизвестна.
    ///
    /// Досбор — статистика каналов, даты, кадры — идёт после того, как ролики
    /// пересчитаны, и сколько он займёт, заранее не знает никто: у одной ниши
    /// три канала, у другой триста. Полоса, считавшая только ролики, упиралась
    /// в предел и стояла всю эту часть.
    ///
    /// Здесь каждый шаг съедает десятую долю оставшегося пути: полоса всё
    /// медленнее подбирается к краю и никогда его не достигает — до края её
    /// доводит <see cref="End"/>, когда работа действительно кончилась. Это
    /// честнее выдуманных процентов: движение говорит «идёт», а не врёт о
    /// том, сколько осталось.
    /// </summary>
    public void Nudge()
    {
        var from = _reported ?? _shown;
        var want = from + (Edge - from) * 0.1;

        if (want > (_reported ?? 0)) _reported = Math.Min(want, Edge);
    }

    /// <summary>Доводит до края и снимает.</summary>
    public void End()
    {
        var from = _shown;
        var began = DateTimeOffset.UtcNow;

        // Последний отрезок и пауза на полной полосе — одним ходом, по общим
        // часам: вложенные заходы отменяли бы друг друга тем же счётчиком,
        // которым отменяется устаревший.
        const double runsFor = 300;
        const double holdsFor = 200;

        Run(() =>
        {
            var gone = (DateTimeOffset.UtcNow - began).TotalMilliseconds;

            if (gone >= runsFor + holdsFor)
            {
                Clear();
                return false;
            }

            if (gone >= runsFor)
            {
                Paint(1);
                return true;
            }

            _shown = from + (1 - from) * Smooth(gone / runsFor);
            Paint(_shown);
            return true;
        });
    }

    /// <summary>Убирает полосу, ничего не досказывая: сбор прерван.</summary>
    public void Clear()
    {
        _run++;

        // Сбросить свойство, а не вернуть запомненную кисть.
        //
        // Фон поля задан через DynamicResource и меняется вместе с темой.
        // Кисть, снятая в конструкторе, — это та тема, что была при запуске:
        // поставленная обратно, она рвала связь со стилем, и поле оставалось
        // светлым на тёмной теме. ClearValue возвращает его стилю целиком.
        _field.ClearValue(Border.BackgroundProperty);
    }

    private bool Tick()
    {
        var gone = (DateTimeOffset.UtcNow - _began).TotalMilliseconds / _toEdge.TotalMilliseconds;

        var byClock = Edge * Shape(Math.Clamp(gone, 0, 1));

        // Настоящая доля не заменяет ход, а подгоняет его.
        //
        // Сбор сообщает о себе рывками: пришла страница выдачи — счётчик
        // прыгнул на десяток роликов. Если брать это число прямо, полоса
        // движется ступеньками и никакого разгона с замедлением не видно —
        // видны прыжки. Поэтому доля работы только сдвигает часы вперёд:
        // обогнавший сбор проходит свой путь быстрее, но по той же кривой.
        if (_reported is { } told && told > byClock)
        {
            var ahead = Math.Clamp(Ahead(told), 0, 1);
            var owed = ahead * _toEdge.TotalMilliseconds;
            var passed = (DateTimeOffset.UtcNow - _began).TotalMilliseconds;

            if (owed > passed) _began = DateTimeOffset.UtcNow.AddMilliseconds(-owed);

            byClock = Edge * Shape(Math.Clamp(owed / _toEdge.TotalMilliseconds, 0, 1));
        }

        var want = byClock;

        if (want > _shown) _shown += (want - _shown) * 0.14;

        Paint(_shown);
        return true;
    }

    /// <summary>
    /// Три отрезка: рывок, задержка, добор — тот же ход, что у кнопок, чтобы
    /// движение в программе было одного рода.
    /// </summary>
    private static double Shape(double gone)
    {
        if (gone < Dash) return DashTo * Smooth(gone / Dash);

        if (gone < Wait)
            return DashTo + (WaitTo - DashTo) * Smooth((gone - Dash) / (Wait - Dash));

        // Хвост берёт разгон, а не гасит его: середина уже прошла медленно, и
        // конец должен быть вжухом. Куб вместо плавного шага — скорость к краю
        // не падает до нуля, а обрывается на полном ходу, и последний рывок к
        // единице подхватывает её, а не начинает с места.
        var last = (gone - Wait) / (1 - Wait);
        return WaitTo + (1 - WaitTo) * (last * last * last);
    }

    /// <summary>
    /// Где рывок сменяется задержкой, а задержка — добором.
    ///
    /// Рывок заходит дальше прежнего: до 62% пути за 15% времени. Прежние 45%
    /// оставляли слишком много на середину, и она тянулась — а середина здесь и
    /// так самая долгая часть ожидания, её надо проходить по возможности
    /// незаметно.
    /// </summary>
    private const double Dash = 0.15;

    private const double DashTo = 0.62;

    /// <summary>
    /// Задержка короткая и почти без движения: 62% против 72% за полсрока. Это
    /// и есть та часть, где сбор идёт, а сказать о нём нечего.
    /// </summary>
    private const double Wait = 0.62;

    private const double WaitTo = 0.72;

    /// <summary>
    /// Обратный ход кривой: на какой доле времени она даёт такую заливку.
    ///
    /// Нужен, чтобы перевести «собрано столько-то роликов» в «прошло столько-то
    /// пути» и сдвинуть часы, а не саму полосу.
    /// </summary>
    private static double Ahead(double part)
    {
        var of = Math.Clamp(part / Edge, 0, 1);

        if (of <= DashTo) return Dash * Back(of / DashTo);

        if (of <= WaitTo)
            return Dash + (Wait - Dash) * Back((of - DashTo) / (WaitTo - DashTo));

        // Обратное к кубу — корень третьей степени, без делений пополам.
        return Wait + (1 - Wait) * Math.Cbrt((of - WaitTo) / (1 - WaitTo));
    }

    /// <summary>
    /// Обратное к <see cref="Smooth"/>. Формулы у плавного шага нет, поэтому
    /// двадцать делений пополам — точнее, чем ширина полосы в точках.
    /// </summary>
    private static double Back(double want)
    {
        var low = 0.0;
        var high = 1.0;

        for (var i = 0; i < 20; i++)
        {
            var mid = (low + high) / 2;

            if (Smooth(mid) < want) low = mid;
            else high = mid;
        }

        return (low + high) / 2;
    }

    private static double Smooth(double part)
    {
        var x = Math.Clamp(part, 0, 1);
        return x * x * (3 - 2 * x);
    }

    private void Paint(double part)
    {
        var stop = Math.Clamp(part, 0, 1);

        // Резкая граница поверх обычного фона поля: полоса — это отметка,
        // докуда дошло, а не подсветка.
        var wash = Color.FromArgb(38, 128, 128, 128);

        _field.Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(wash, 0),
                new GradientStop(wash, stop),
                new GradientStop(Colors.Transparent, stop),
                new GradientStop(Colors.Transparent, 1)
            }
        };
    }

    /// <summary>
    /// Кадры от композитора, а не от таймера: во время сбора поток занят
    /// раскладкой приезжающих точек, и тик в общей очереди пришёл бы не тогда,
    /// когда рисуется кадр.
    /// </summary>
    private void Run(Func<bool> step)
    {
        var mine = ++_run;

        if (TopLevel.GetTopLevel(_field) is not { } top) return;

        void Frame(TimeSpan now)
        {
            if (mine != _run) return;
            if (!step()) return;

            top.RequestAnimationFrame(Frame);
        }

        top.RequestAnimationFrame(Frame);
    }

    private void Run(Action step) => Run(() => { step(); return true; });
}
