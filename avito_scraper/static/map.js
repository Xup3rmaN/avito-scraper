// Карта объявлений: точка — объявление, по горизонтали возраст, по вертикали
// цена, обе шкалы по умолчанию логарифмические — цены в одной выдаче легко
// расходятся на порядок, а «пять минут» и «пять дней» должны быть видны
// одинаково хорошо.
//
// Механика перенесена из NicheMap (MapView.cs): размер точки — третий канал
// (здесь отзывы продавца вместо подписчиков), цвет — выбранный показатель,
// который же задаёт порядок таблицы; колесо приближает вокруг курсора и вид
// плавно догоняет цель; вид привязан к данным; подписи осей редеют при
// отдалении; ближайшая точка в радиусе, а не попадание в пиксель; рамка
// правой кнопкой; новые точки проявляются, а не выскакивают; «зона выгоды»
// — пятно под подходящими точками, а не прямоугольник вокруг чисел.

"use strict";

const PAD = { left: 66, right: 22, top: 100, bottom: 78 };
const MIN_R = 3.5, MAX_R = 10, HIT_R = 22;
const MAX_ZOOM_IN = 14, MAX_ZOOM_OUT = 1.15;
const CLICK_SLACK = 4;
const FOCUS_ZOOM = 4;
const FADE_MS = 650;
const ZONE_BLOB = 34;
const MINUTE_DAYS = 1 / 1440;
const LABEL_PAD = 8;

// Зона выгоды: свежее суток и хотя бы на 20% дешевле медианы. Ниже 35%
// медианы — уже не выгода, а почти всегда приманка, аксессуар или
// «цена за предоплату»: такие помечаются, а не подсвечиваются.
const ZONE_DAYS = 1, ZONE_RATIO = 0.8, SUSPICIOUS_RATIO = 0.35;

const $ = (id) => document.getElementById(id);
const canvas = $("map"), ctx = canvas.getContext("2d");
const wrap = $("map-wrap"), card = $("card"), empty = $("empty");

const state = {
  searchId: null,
  searches: [],
  data: null,       // ответ /api/ads
  rows: [],         // после фильтров, с вычисленными полями
  median: null,
  view: null,       // показанный вид {x0,x1,y0,y1} в единицах шкал
  want: null,       // куда вид едет
  extent: null,     // данные целиком
  chasing: false,
  placed: [],       // [{row, x, y, r}] — что нарисовано, для попаданий
  hovered: null,
  selected: null,
  picked: new Set(),
  born: new Map(),  // id → когда точка появилась (для проявления)
  knownIds: null,
  drag: null,
  band: null,
  peekTimer: 0,
  lastScanFinished: null,
};

const opts = () => ({
  xMode: $("x-mode").value,
  metric: $("metric").value,
  maxAge: +$("max-age").value,
  logX: $("log-x").checked,
  logY: $("log-y").checked,
  hideBumped: $("hide-bumped").checked,
  privateOnly: $("private-only").checked,
  hidePromoted: $("hide-promoted").checked,
  showRejected: $("show-rejected").checked,
  zone: $("zone").checked,
});

// ---------------------------------------------------------------- цвета ---

function css(name) {
  return getComputedStyle(document.documentElement).getPropertyValue(name).trim();
}

function hex(c) {
  const m = c.replace("#", "");
  return [0, 2, 4].map((i) => parseInt(m.slice(i, i + 2), 16));
}

function mix(a, b, t) {
  const A = hex(a), B = hex(b);
  return `rgb(${A.map((v, i) => Math.round(v + (B[i] - v) * t)).join(",")})`;
}

function alpha(color, a) {
  if (color.startsWith("rgb(")) return color.replace("rgb(", "rgba(").replace(")", `,${a})`);
  const [r, g, b] = hex(color);
  return `rgba(${r},${g},${b},${a})`;
}

let palette = readPalette();
function readPalette() {
  return {
    surface: css("--surface"), ink: css("--ink"), ink2: css("--ink-2"), muted: css("--muted"),
    grid: css("--grid"), axis: css("--axis"), link: css("--link"), zone: css("--zone"),
    cheap: css("--cheap"), mid: css("--mid"), dear: css("--dear"),
    seq0: css("--seq-0"), seq1: css("--seq-1"),
  };
}
// Тема, как в NicheMap: тёмная по умолчанию, светлая «бумажная» по выбору.
function setTheme(theme) {
  document.documentElement.dataset.theme = theme;
  try { localStorage.setItem("avito-theme", theme); } catch { /* приватное окно */ }
  palette = readPalette();
  updateLegend();
  draw();
}
try { if (localStorage.getItem("avito-theme") === "light") document.documentElement.dataset.theme = "light"; } catch { /* */ }
palette = readPalette();

// ------------------------------------------------------------ показатели ---

// Показатель задаёт три вещи сразу: цвет точки, порядок строк в таблице и
// последнюю колонку. Картинка и список не могут разойтись в том, что меряют.
const METRICS = {
  deal: {
    legend: ["дешевле", "дороже"],
    diverging: true,
    // log2 отношения к медиане, от −1 (вдвое дешевле) до +1 (вдвое дороже).
    value: (r) => (r.price && state.median ? Math.log2(r.price / state.median) : null),
    order: (a, b) => (a.value ?? 9) - (b.value ?? 9),
    column: (r) => (r.value == null ? "" : deltaText(r.price / state.median)),
  },
  drop: {
    legend: ["0%", "−30%"],
    value: (r) => (r.dropPct > 0 ? r.dropPct : null),
    scale: [0, 30],
    order: (a, b) => (b.dropPct || 0) - (a.dropPct || 0),
    column: (r) => (r.dropPct > 0 ? `−${r.dropPct.toFixed(0)}%` : ""),
  },
  rating: {
    legend: ["3.5", "5.0"],
    value: (r) => r.rating,
    scale: [3.5, 5],
    order: (a, b) => (b.rating || 0) - (a.rating || 0),
    column: (r) => (r.rating ? `★ ${r.rating}` : ""),
  },
  reviews: {
    legend: ["1", "10 000"],
    value: (r) => (r.reviews ? Math.log10(r.reviews) : null),
    scale: [0, 4],
    order: (a, b) => (b.reviews || 0) - (a.reviews || 0),
    column: (r) => (r.reviews ? `${r.reviews} отз.` : ""),
  },
  bumps: {
    legend: ["0", "10+"],
    value: (r) => (r.bumps || r.bumped ? Math.min(10, r.bumps + (r.bumped ? 1 : 0)) : null),
    scale: [0, 10],
    order: (a, b) => (b.bumps || 0) - (a.bumps || 0),
    column: (r) => (r.bumps ? `↑${r.bumps}` : r.bumped ? "↑" : ""),
  },
};

function colourFor(row, metric) {
  if (row.value == null) return palette.muted;
  if (metric.diverging) {
    const t = Math.max(-1, Math.min(1, row.value));
    return t < 0 ? mix(palette.mid, palette.cheap, -t) : mix(palette.mid, palette.dear, t);
  }
  const [lo, hi] = metric.scale;
  const t = Math.max(0, Math.min(1, (row.value - lo) / (hi - lo)));
  return mix(palette.seq0, palette.seq1, t);
}

// Размер — отзывы продавца, логарифмом: от «новый частник» до магазина с
// десятью тысячами отзывов. Большие бледные круги наверху — магазины,
// маленькие внизу — частники, у которых и стоит искать.
function radiusFor(row) {
  if (!row.reviews) return MIN_R;
  const t = Math.log10(row.reviews) / 4;
  return Math.max(MIN_R, Math.min(MAX_R, MIN_R + t * (MAX_R - MIN_R)));
}

// --------------------------------------------------------------- данные ---

function prepare() {
  const o = opts();
  const data = state.data;
  if (!data) { state.rows = []; return; }

  const now = data.now;
  const accepted = data.ads.filter((a) => !a.rejected && a.price > 0).map((a) => a.price).sort((a, b) => a - b);
  state.median = accepted.length ? quantile(accepted, 0.5) : null;

  const reasons = new Map();
  const note = (why) => reasons.set(why, (reasons.get(why) || 0) + 1);

  const rows = [];
  for (const ad of data.ads) {
    const t = o.xMode === "created" ? Math.min(ad.createdEst, ad.ts) : ad.ts;
    const age = Math.max(MINUTE_DAYS, (now - t) / 86400000);

    if (ad.rejected && !o.showRejected) { note("фильтр поиска: " + ad.rejected); continue; }
    if (!ad.price) { note("без цены"); continue; }
    if (o.maxAge && age * 24 > o.maxAge) { note("старше выбранного"); continue; }
    if (o.hideBumped && ad.bumped) { note("поднятые"); continue; }
    if (o.privateOnly && ad.company) { note("компании"); continue; }
    if (o.hidePromoted && ad.promoted) { note("продвинутые"); continue; }

    const maxPrice = Math.max(ad.price, ...ad.prices.map((p) => p[1] || 0));
    rows.push({
      ...ad,
      age,
      dropPct: maxPrice > ad.price ? (1 - ad.price / maxPrice) * 100 : 0,
      suspicious: state.median ? ad.price < state.median * SUSPICIOUS_RATIO : false,
    });
  }

  const metric = METRICS[o.metric];
  for (const r of rows) r.value = metric.value(r);

  state.rows = rows;
  state.hiddenBy = [...reasons.entries()].sort((a, b) => b[1] - a[1]);
}

function quantile(sorted, q) {
  const i = (sorted.length - 1) * q, lo = Math.floor(i), hi = Math.ceil(i);
  return sorted[lo] + (sorted[hi] - sorted[lo]) * (i - lo);
}

// ---------------------------------------------------------------- шкалы ---

const sx = (days) => (opts().logX ? Math.log10(Math.max(MINUTE_DAYS, days)) : days);
const sy = (price) => (opts().logY ? Math.log10(Math.max(1, price)) : price);
const ux = (v) => (opts().logX ? 10 ** v : v);
const uy = (v) => (opts().logY ? 10 ** v : v);

function plotRect() {
  const w = wrap.clientWidth, h = wrap.clientHeight;
  return { x: PAD.left, y: PAD.top, w: Math.max(10, w - PAD.left - PAD.right), h: Math.max(10, h - PAD.top - PAD.bottom) };
}

function toScreen(p, vx, vy) {
  const v = state.view;
  return [p.x + ((vx - v.x0) / (v.x1 - v.x0)) * p.w, p.y + p.h - ((vy - v.y0) / (v.y1 - v.y0)) * p.h];
}

function fromScreen(p, px, py, v = state.view) {
  return [v.x0 + ((px - p.x) / p.w) * (v.x1 - v.x0), v.y0 + ((p.y + p.h - py) / p.h) * (v.y1 - v.y0)];
}

// Данные с запасом, чтобы крайние точки не резались осью. Минимальный
// размах не даёт выборке «всё по одной цене» схлопнуть ось в ноль.
function fitWithAir(min, max, minimumSpan) {
  const span = Math.max(max - min, minimumSpan) * 1.08;
  const c = (min + max) / 2;
  return [c - span / 2, c + span / 2];
}

function fitExtent() {
  const o = opts();
  if (!state.rows.length) return null;
  const xs = state.rows.map((r) => sx(r.age)), ys = state.rows.map((r) => sy(r.price));
  const [x0, x1] = fitWithAir(Math.min(...xs), Math.max(...xs), o.logX ? 0.3 : 1 / 24);
  const [y0, y1] = fitWithAir(Math.min(...ys), Math.max(...ys), o.logY ? 0.2 : Math.max(...ys) * 0.1 || 100);
  return { x0, x1, y0, y1 };
}

// Вид привязан к данным: не глубже MAX_ZOOM_IN и чуть дальше полного
// размаха. Ограничивается весь вид, а не только центр — иначе отдаление
// за предел продолжало тянуть карту к курсору при каждом щелчке колеса.
function clampAxis(min, max, dMin, dMax) {
  const dSpan = Math.max(1e-9, dMax - dMin);
  const span = Math.min(Math.max(max - min, dSpan / MAX_ZOOM_IN), dSpan * MAX_ZOOM_OUT);
  const margin = (dSpan * (MAX_ZOOM_OUT - 1)) / 2;
  const lo = dMin - margin + span / 2, hi = dMax + margin - span / 2;
  const c = lo <= hi ? Math.min(Math.max((min + max) / 2, lo), hi) : (dMin + dMax) / 2;
  return [c - span / 2, c + span / 2];
}

function clampView(v) {
  const e = state.extent;
  const [x0, x1] = clampAxis(v.x0, v.x1, e.x0, e.x1);
  const [y0, y1] = clampAxis(v.y0, v.y1, e.y0, e.y1);
  return { x0, x1, y0, y1 };
}

// Колесо правит только цель, а картинка догоняет её долей расстояния за
// кадр. Десять щелчков подряд — одно длинное плавное приближение, а не
// десять рывков; погоня сама затухает.
function chase() {
  if (state.chasing) return;
  state.chasing = true;
  const step = () => {
    const v = state.view, w = state.want, k = 0.28;
    for (const key of ["x0", "x1", "y0", "y1"]) v[key] += (w[key] - v[key]) * k;
    const close = (w.x1 - w.x0) * 1e-3, closeY = (w.y1 - w.y0) * 1e-3;
    if (Math.abs(w.x0 - v.x0) < close && Math.abs(w.x1 - v.x1) < close &&
        Math.abs(w.y0 - v.y0) < closeY && Math.abs(w.y1 - v.y1) < closeY) {
      Object.assign(v, w);
      state.chasing = false;
      draw();
      return;
    }
    draw();
    requestAnimationFrame(step);
  };
  requestAnimationFrame(step);
}

function settle() { state.want = { ...state.view }; }

function resetView(smooth = true) {
  state.extent = fitExtent();
  if (!state.extent) { state.view = null; draw(); return; }
  if (!state.view || !smooth) {
    state.view = { ...state.extent };
    settle();
    draw();
    return;
  }
  state.want = { ...state.extent };
  chase();
}

// --------------------------------------------------------------- деления ---

const AGE_TICKS = [
  [1, "1 мин"], [2, "2 мин"], [5, "5 мин"], [10, "10 мин"], [15, "15 мин"], [30, "30 мин"],
  [60, "1 ч", 1], [120, "2 ч"], [180, "3 ч"], [360, "6 ч"], [720, "12 ч"],
  [1440, "1 д", 1], [2880, "2 д"], [4320, "3 д"], [10080, "1 нед", 1], [20160, "2 нед"],
  [43200, "1 мес", 1], [86400, "2 мес"], [129600, "3 мес"], [259200, "6 мес"],
  [525600, "1 год", 1], [1051200, "2 года"],
].map(([min, label, major]) => ({ days: min / 1440, label, major: !!major }));

function ageTicks(v) {
  if (opts().logX) return AGE_TICKS.filter((t) => sx(t.days) >= v.x0 && sx(t.days) <= v.x1);
  // Линейная шкала: шаг из того же ряда, чтобы делений было 5–9.
  const span = v.x1 - v.x0;
  const step = AGE_TICKS.find((t) => span / t.days <= 8) || AGE_TICKS[AGE_TICKS.length - 1];
  const out = [];
  for (let d = Math.ceil(Math.max(0, v.x0) / step.days) * step.days; d <= v.x1; d += step.days) {
    out.push({ days: d, label: formatAge(d), major: true });
  }
  return out;
}

// Деления лог-шкалы цены редеют при отдалении: одни десятичные порядки
// читаются так, будто 1–10–100 тысяч — равные шаги.
function priceTicks(v) {
  const out = [];
  if (opts().logY) {
    const span = v.y1 - v.y0;
    const m = span > 4 ? [1] : span > 2 ? [1, 3] : span > 1 ? [1, 2, 5] : span > 0.5 ? [1, 2, 3, 5, 7] : [1, 1.5, 2, 2.5, 3, 4, 5, 6, 7, 8, 9];
    for (let d = Math.floor(v.y0); d <= Math.ceil(v.y1); d++) {
      for (const k of m) {
        const val = k * 10 ** d, y = Math.log10(val);
        if (y >= v.y0 && y <= v.y1) out.push({ value: val, major: k === 1 });
      }
    }
    return out;
  }
  const raw = (v.y1 - v.y0) / 6, p = 10 ** Math.floor(Math.log10(raw));
  const step = [1, 2, 5, 10].map((k) => k * p).find((s) => s >= raw);
  for (let y = Math.ceil(v.y0 / step) * step; y <= v.y1; y += step) out.push({ value: y, major: true });
  return out;
}

// --------------------------------------------------------------- формат ---

function money(v) {
  return v == null ? "—" : Math.round(v).toLocaleString("ru-RU").replace(/,/g, " ") + " ₽";
}

function shortMoney(v) {
  if (v >= 1e6) return (v / 1e6).toLocaleString("ru-RU", { maximumFractionDigits: 1 }) + " млн";
  if (v >= 1e3) return (v / 1e3).toLocaleString("ru-RU", { maximumFractionDigits: 1 }) + " тыс";
  return Math.round(v) + " ₽";
}

function formatAge(days) {
  const m = days * 1440;
  if (m < 1) return "<1 мин";
  if (m < 60) return `${Math.round(m)} мин`;
  if (m < 1440) return `${Math.round(m / 60)} ч`;
  if (days < 14) return `${Math.round(days)} д`;
  if (days < 60) return `${Math.round(days / 7)} нед`;
  if (days < 365) return `${Math.round(days / 30)} мес`;
  return `${(days / 365).toLocaleString("ru-RU", { maximumFractionDigits: 1 })} г`;
}

function deltaText(ratio) {
  const d = (ratio - 1) * 100;
  return `${d > 0 ? "+" : "−"}${Math.abs(d).toFixed(0)}%`;
}

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));

// ------------------------------------------------------------- рисование ---

function resize() {
  const dpr = window.devicePixelRatio || 1;
  canvas.width = Math.round(wrap.clientWidth * dpr);
  canvas.height = Math.round(wrap.clientHeight * dpr);
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  draw();
}

let frameQueued = false;
function draw() {
  if (frameQueued) return;
  frameQueued = true;
  requestAnimationFrame(() => { frameQueued = false; render(); });
}

function render() {
  const w = wrap.clientWidth, h = wrap.clientHeight;
  ctx.clearRect(0, 0, w, h);
  state.placed = [];

  explainEmpty();
  if (!state.view || !state.rows.length) return;

  const p = plotRect();
  drawGrid(p);

  ctx.save();
  ctx.beginPath();
  ctx.rect(p.x, p.y, p.w, p.h);
  ctx.clip();
  if (opts().zone) drawZone(p);
  drawPoints(p);
  drawSelectedExtras(p);
  ctx.restore();

  drawBand();
}

function text(str, x, y, color, align = "left", size = 11, weight = "") {
  ctx.fillStyle = color;
  ctx.font = `${weight} ${size}px system-ui, "Segoe UI", sans-serif`;
  ctx.textAlign = align;
  ctx.fillText(str, x, y);
  return ctx.measureText(str).width;
}

function drawGrid(p) {
  const v = state.view;
  ctx.lineWidth = 1;

  let lastRight = -Infinity;
  for (const t of ageTicks(v)) {
    const [x] = toScreen(p, sx(t.days), v.y0);
    ctx.strokeStyle = t.major ? palette.grid : alpha(palette.grid, 0.55);
    ctx.beginPath(); ctx.moveTo(Math.round(x) + 0.5, p.y); ctx.lineTo(Math.round(x) + 0.5, p.y + p.h); ctx.stroke();
    ctx.font = "11px system-ui";
    const width = ctx.measureText(t.label).width;
    if (x - width / 2 > lastRight + LABEL_PAD) {
      text(t.label, x, p.y + p.h + 16, t.major ? palette.ink2 : palette.muted, "center");
      lastRight = x + width / 2;
    }
  }

  let lastTop = Infinity;
  for (const t of priceTicks(v)) {
    const [, y] = toScreen(p, v.x0, sy(t.value));
    ctx.strokeStyle = t.major ? palette.grid : alpha(palette.grid, 0.55);
    ctx.beginPath(); ctx.moveTo(p.x, Math.round(y) + 0.5); ctx.lineTo(p.x + p.w, Math.round(y) + 0.5); ctx.stroke();
    if (y + 6 < lastTop - 2) {
      text(shortMoney(t.value), p.x - 8, y + 4, t.major ? palette.ink2 : palette.muted, "right");
      lastTop = y - 6;
    }
  }

  // Медиана — пунктир поперёк: от неё и читается «дёшево».
  if (state.median) {
    const [, y] = toScreen(p, v.x0, sy(state.median));
    if (y > p.y && y < p.y + p.h) {
      ctx.save();
      ctx.setLineDash([4, 4]);
      ctx.strokeStyle = palette.muted;
      ctx.beginPath(); ctx.moveTo(p.x, y); ctx.lineTo(p.x + p.w, y); ctx.stroke();
      ctx.restore();
      text(`медиана ${shortMoney(state.median)}`, p.x + 6, y - 5, palette.ink2);
    }
  }

  ctx.strokeStyle = palette.axis;
  ctx.beginPath();
  ctx.moveTo(p.x + 0.5, p.y); ctx.lineTo(p.x + 0.5, p.y + p.h + 0.5); ctx.lineTo(p.x + p.w, p.y + p.h + 0.5);
  ctx.stroke();

  // Подписи осей — как в NicheMap: величина над осью, время справа под ней.
  text("цена", p.x - 8, p.y - 14, palette.ink2, "left", 13);
  const xTitle = opts().xMode === "created" ? "публикация — сколько назад" : "последнее поднятие — сколько назад";
  text(xTitle, p.x + p.w, p.y + p.h + 44, palette.ink2, "right", 13);
}

// Пятно под подходящими точками, а не прямоугольник вокруг порогов: порог
// — пара диапазонов, нарисованная как фигура, она висит над пустотой. Диски
// рисуются непрозрачно в отдельном слое и кладутся одной прозрачностью —
// иначе альфа складывается, и середина толпы выходит сплошной.
const zoneLayer = document.createElement("canvas");

// Поднятое объявление в зону не входит: свежим оно только выглядит.
function inZone(r) {
  return !r.rejected && !r.suspicious && !r.bumped && r.age <= ZONE_DAYS && r.price <= state.median * ZONE_RATIO;
}
function drawZone(p) {
  if (!state.median) return;
  const inside = state.rows.filter(inZone);
  if (!inside.length) return;

  const dpr = window.devicePixelRatio || 1;
  zoneLayer.width = canvas.width; zoneLayer.height = canvas.height;
  const z = zoneLayer.getContext("2d");
  z.setTransform(dpr, 0, 0, dpr, 0, 0);
  z.fillStyle = palette.zone;
  for (const r of inside) {
    const [x, y] = toScreen(p, sx(r.age), sy(r.price));
    z.beginPath(); z.arc(x, y, ZONE_BLOB, 0, Math.PI * 2); z.fill();
  }
  ctx.save();
  ctx.setTransform(1, 0, 0, 1, 0, 0);
  ctx.globalAlpha = 0.14;
  ctx.drawImage(zoneLayer, 0, 0);
  ctx.restore();
}

function arrival(id, now) {
  const born = state.born.get(id);
  if (born == null) return 1;
  const t = Math.min(1, (now - born) / FADE_MS);
  if (t >= 1) { state.born.delete(id); return 1; }
  return 1 - (1 - t) ** 3;
}

function drawPoints(p) {
  const metric = METRICS[opts().metric];
  const now = performance.now();
  const spotlight = state.picked.size > 1;
  let fading = false;

  // Сначала дорогие и крупные, свежие дешёвые — сверху: их и ищут.
  const order = [...state.rows].sort((a, b) => radiusFor(b) - radiusFor(a) || b.price - a.price);

  for (const row of order) {
    const [x, y] = toScreen(p, sx(row.age), sy(row.price));
    if (x < p.x - 40 || x > p.x + p.w + 40 || y < p.y - 40 || y > p.y + p.h + 40) continue;

    let r = radiusFor(row);
    const a = arrival(row.id, now);
    if (a < 1) { r *= 0.55 + 0.45 * a; fading = true; }

    const lit = !spotlight || state.picked.has(row.id);
    const colour = colourFor(row, metric);
    const base = row.rejected ? 0.18 : lit ? 0.88 : 0.1;

    ctx.beginPath();
    ctx.arc(x, y, r, 0, Math.PI * 2);
    // Поднятое объявление — кольцо: оно выглядит свежим, но им не является.
    if (row.bumped && opts().xMode === "bumped") {
      ctx.fillStyle = alpha(palette.surface, 0.9 * a);
      ctx.fill();
      ctx.lineWidth = 2;
      ctx.strokeStyle = alpha(colour, base * a);
      ctx.stroke();
    } else {
      ctx.fillStyle = alpha(colour, base * a);
      ctx.fill();
      if (lit && !row.rejected) {
        ctx.lineWidth = 1.5;
        ctx.strokeStyle = palette.surface;
        ctx.stroke();
      }
    }
    // Известно лишь «создано не позже»: точка стоит на границе, а хвост
    // говорит, что на деле объявление может быть старше.
    if (opts().xMode === "created" && row.bumped && row.createdEst >= row.createdBy && lit) {
      ctx.beginPath();
      ctx.moveTo(x + r + 1, y); ctx.lineTo(x + r + 9, y);
      ctx.moveTo(x + r + 6, y - 3); ctx.lineTo(x + r + 9, y); ctx.lineTo(x + r + 6, y + 3);
      ctx.lineWidth = 1.2;
      ctx.strokeStyle = alpha(palette.ink2, 0.5 * a);
      ctx.stroke();
    }
    if (row.suspicious && lit) {
      text("!", x + r + 2, y - r + 2, palette.zone, "left", 11, "700");
    }
    state.placed.push({ row, x, y, r });
  }

  const ring = (row, color, width, gap = 4) => {
    const hit = state.placed.find((q) => q.row.id === row.id);
    if (!hit) return;
    ctx.beginPath();
    ctx.arc(hit.x, hit.y, hit.r + gap, 0, Math.PI * 2);
    ctx.lineWidth = width;
    ctx.strokeStyle = color;
    ctx.stroke();
  };

  if (state.hovered && state.hovered !== state.selected) ring(state.hovered, alpha(palette.ink2, 0.55), 1.5);
  for (const q of state.placed) if (state.picked.has(q.row.id)) ring(q.row, palette.link, 2.5);

  if (fading) draw();
}

// Для выбранного — то, что на всех сразу было бы стогом сена: усы от
// оценки публикации до последнего поднятия и прежние цены.
function drawSelectedExtras(p) {
  const row = state.selected && state.rows.find((r) => r.id === state.selected.id);
  if (!row) return;
  const now = state.data.now;
  const [x, y] = toScreen(p, sx(row.age), sy(row.price));
  ctx.strokeStyle = alpha(palette.ink, 0.5);
  ctx.lineWidth = 1.5;

  if (row.bumped) {
    const createdAge = Math.max(MINUTE_DAYS, (now - row.createdEst) / 86400000);
    const bumpAge = Math.max(MINUTE_DAYS, (now - row.ts) / 86400000);
    const [xa] = toScreen(p, sx(createdAge), 0), [xb] = toScreen(p, sx(bumpAge), 0);
    ctx.beginPath();
    ctx.moveTo(xa, y); ctx.lineTo(xb, y);
    ctx.moveTo(xa, y - 4); ctx.lineTo(xa, y + 4);
    ctx.moveTo(xb, y - 4); ctx.lineTo(xb, y + 4);
    ctx.stroke();
  }

  const history = row.prices.filter((h) => h[1] && h[1] !== row.price);
  if (history.length) {
    const top = Math.max(...history.map((h) => h[1]));
    const [, yTop] = toScreen(p, 0, sy(top));
    ctx.setLineDash([3, 3]);
    ctx.beginPath(); ctx.moveTo(x, yTop); ctx.lineTo(x, y); ctx.stroke();
    ctx.setLineDash([]);
    for (const h of history) {
      const [, yh] = toScreen(p, 0, sy(h[1]));
      ctx.beginPath(); ctx.arc(x, yh, 3, 0, Math.PI * 2); ctx.stroke();
    }
  }
}

// Легенда цвета живёт над картой справа, рядом с выбором показателя.
function updateLegend() {
  const metric = METRICS[opts().metric];
  $("legend-lo").textContent = metric.legend[0];
  $("legend-hi").textContent = metric.legend[1];
  $("legend-bar").style.background = metric.diverging
    ? `linear-gradient(90deg, ${palette.cheap}, ${palette.mid}, ${palette.dear})`
    : `linear-gradient(90deg, ${palette.seq0}, ${palette.seq1})`;
}

function drawBand() {
  if (!state.band) return;
  const b = bandRect();
  ctx.fillStyle = alpha(palette.muted, 0.14);
  ctx.strokeStyle = palette.muted;
  ctx.lineWidth = 1;
  ctx.fillRect(b.x, b.y, b.w, b.h);
  ctx.strokeRect(b.x + 0.5, b.y + 0.5, b.w, b.h);
}

function bandRect() {
  const { from, to } = state.band;
  return { x: Math.min(from[0], to[0]), y: Math.min(from[1], to[1]), w: Math.abs(to[0] - from[0]), h: Math.abs(to[1] - from[1]) };
}

// Пустая карта без объяснения выглядит сломанной программой.
function explainEmpty() {
  let message = "";
  if (!state.searchId) {
    message = "Введите запрос сверху — например, «iphone 13» и регион rossiya.<br>Можно вставить ссылку на выдачу Авито со всеми её фильтрами.";
  } else if (!state.data || !state.data.ads.length) {
    message = state.status?.scanning ? "Идёт первый сбор…" : "Пока ничего не собрано.";
  } else if (!state.rows.length) {
    const top = (state.hiddenBy || []).slice(0, 3).map(([why, n]) => `${esc(why)} — ${n}`).join("<br>");
    message = `Все ${state.data.ads.length} объявлений скрыты:<br>${top}`;
  }
  empty.hidden = !message;
  empty.innerHTML = message;
}

// ------------------------------------------------------------- карточка ---

function showCard(row) {
  if (!row) { card.hidden = true; return; }
  const hit = state.placed.find((q) => q.row.id === row.id);
  const ratio = state.median && row.price ? row.price / state.median : null;
  const now = state.data.now;

  const when = row.bumped
    ? `поднято ${formatAge((now - row.ts) / 86400000)} назад · ` + (row.createdEst < row.createdBy
      ? `создано ≈ ${formatAge((now - row.createdEst) / 86400000)} назад (оценка по номеру), точно не позже чем ${formatAge((now - row.createdBy) / 86400000)}`
      : `создано не позже чем ${formatAge((now - row.createdBy) / 86400000)} назад`)
    : `опубликовано ${formatAge((now - row.ts) / 86400000)} назад`;
  const seller = [row.seller && esc(row.seller) + (row.company ? " (компания)" : ""),
    row.rating && `★ ${row.rating}`, row.reviews && `${row.reviews} отз.`].filter(Boolean).join(" · ");
  const drop = row.dropPct > 0 ? ` · было ${money(Math.max(...row.prices.map((h) => h[1] || 0)))}` : "";

  card.innerHTML = `
    ${row.image ? `<img src="${esc(row.image)}" referrerpolicy="no-referrer" alt="">` : ""}
    <div class="body">
      <div class="title">${esc(row.title)}</div>
      <div><span class="price">${money(row.price)}</span>
        ${ratio ? `<span class="delta ${ratio < 1 ? "cheap" : "dear"}">${deltaText(ratio)} к медиане</span>` : ""}
        <span class="meta">${drop}</span></div>
      ${row.suspicious ? `<div class="warn">Подозрительно дёшево: меньше ${Math.round(SUSPICIOUS_RATIO * 100)}% медианы</div>` : ""}
      ${row.rejected ? `<div class="warn">Отсеяно поиском: ${esc(row.rejected)}</div>` : ""}
      <div class="meta">${when}</div>
      ${seller ? `<div class="meta">${seller}</div>` : ""}
      <div class="meta">${esc([row.location, row.metro, row.condition, row.delivery && "доставка"].filter(Boolean).join(" · "))}</div>
      ${row.badges.length || row.promoted ? `<div class="badges">${row.promoted ? "<span>Продвинуто</span>" : ""}${row.badges.map((b) => `<span>${esc(b)}</span>`).join("")}</div>` : ""}
      <a class="open" href="${esc(row.url)}" target="_blank" rel="noopener">Открыть на Авито →</a>
    </div>`;
  card.hidden = false;

  // Рядом с точкой, но не на ней и не за краем карты.
  const W = wrap.clientWidth, H = wrap.clientHeight;
  const cw = card.offsetWidth, ch = card.offsetHeight;
  let x = hit ? hit.x + 18 : W - cw - 12, y = hit ? hit.y - ch / 2 : 12;
  if (x + cw > W - 8) x = hit ? hit.x - cw - 18 : 8;
  y = Math.max(8, Math.min(H - ch - 8, y));
  card.style.left = `${Math.max(8, x)}px`;
  card.style.top = `${y}px`;
}

function peek(row) {
  clearTimeout(state.peekTimer);
  if (state.selected) return;
  if (!row) { state.peekTimer = setTimeout(() => showCard(null), 180); return; }
  state.peekTimer = setTimeout(() => showCard(row), 90);
}

// --------------------------------------------------------------- таблица ---

function renderTable() {
  const metric = METRICS[opts().metric];
  let rows = state.picked.size ? state.rows.filter((r) => state.picked.has(r.id)) : state.rows;
  rows = [...rows].sort(metric.order);

  $("table-title").textContent = state.picked.size
    ? `Выделено: ${rows.length}`
    : `Объявления: ${state.rows.length}`;
  $("clear-pick").hidden = !state.picked.size;

  const shown = rows.slice(0, 300);
  $("table").innerHTML = shown.map((r) => {
    const col = metric.column(r);
    const cls = opts().metric === "deal" && r.value != null ? (r.value < 0 ? "cheap" : "dear") : "";
    return `<div class="row${r.rejected ? " rejected" : ""}${state.picked.has(r.id) ? " picked" : ""}" data-id="${r.id}">
      ${r.image ? `<img loading="lazy" src="${esc(r.image)}" referrerpolicy="no-referrer" alt="">` : "<img alt=''>"}
      <div><div class="t">${esc(r.title)}</div>
        <div class="s">${esc([formatAge(r.age), r.seller || r.location, r.bumped && "поднято"].filter(Boolean).join(" · "))}</div></div>
      <div class="p">${money(r.price)}<small class="${cls}">${esc(col)}</small></div>
    </div>`;
  }).join("") + (rows.length > shown.length ? `<div class="row"><div></div><div class="s">и ещё ${rows.length - shown.length}…</div></div>` : "");
}

$("table").addEventListener("mouseover", (e) => {
  const el = e.target.closest(".row[data-id]");
  const row = el && state.rows.find((r) => r.id === +el.dataset.id);
  if (row !== state.hovered) { state.hovered = row || null; draw(); }
});
$("table").addEventListener("mouseleave", () => { state.hovered = null; draw(); });
$("table").addEventListener("click", (e) => {
  const el = e.target.closest(".row[data-id]");
  const row = el && state.rows.find((r) => r.id === +el.dataset.id);
  if (row) focusOn(row);
});
$("table").addEventListener("dblclick", (e) => {
  const el = e.target.closest(".row[data-id]");
  const row = el && state.rows.find((r) => r.id === +el.dataset.id);
  if (row) window.open(row.url, "_blank", "noopener");
});

// Приехать к объявлению из таблицы: приблизить вокруг него и выбрать.
function focusOn(row) {
  if (!state.extent) return;
  const e = state.extent;
  const w = (e.x1 - e.x0) / FOCUS_ZOOM, h = (e.y1 - e.y0) / FOCUS_ZOOM;
  const cx = sx(row.age), cy = sy(row.price);
  state.want = clampView({ x0: cx - w / 2, x1: cx + w / 2, y0: cy - h / 2, y1: cy + h / 2 });
  select(row);
  chase();
  setTimeout(() => showCard(row), 350);
}

function select(row) {
  state.selected = row;
  state.picked = row ? new Set([row.id]) : new Set();
  showCard(row);
  renderTable();
  draw();
}

// ----------------------------------------------------------------- жесты ---

function nearest(px, py) {
  let best = null, bestD = HIT_R;
  for (const q of state.placed) {
    const d = Math.hypot(px - q.x, py - q.y);
    if (d <= bestD) { bestD = d; best = q.row; }
  }
  return best;
}

function pointer(e) {
  const b = canvas.getBoundingClientRect();
  return [e.clientX - b.left, e.clientY - b.top];
}

canvas.addEventListener("contextmenu", (e) => e.preventDefault());

canvas.addEventListener("pointerdown", (e) => {
  if (!state.view) return;
  const at = pointer(e);
  canvas.setPointerCapture(e.pointerId);
  if (e.button === 2) {
    state.band = { from: at, to: at, add: e.ctrlKey || e.shiftKey };
  } else if (e.button === 0) {
    state.drag = { from: at, view: { ...state.view }, moved: false };
  }
});

canvas.addEventListener("pointermove", (e) => {
  const at = pointer(e);
  if (state.band) { state.band.to = at; draw(); return; }
  if (state.drag) {
    const d = state.drag;
    if (!d.moved && Math.hypot(at[0] - d.from[0], at[1] - d.from[1]) > CLICK_SLACK) {
      d.moved = true;
      canvas.classList.add("panning");
      card.hidden = !state.selected;
    }
    if (d.moved) {
      const p = plotRect();
      const dx = ((at[0] - d.from[0]) / p.w) * (d.view.x1 - d.view.x0);
      const dy = ((at[1] - d.from[1]) / p.h) * (d.view.y1 - d.view.y0);
      state.view = clampView({ x0: d.view.x0 - dx, x1: d.view.x1 - dx, y0: d.view.y0 + dy, y1: d.view.y1 + dy });
      settle();
      if (state.selected) showCard(state.selected);
      draw();
    }
    return;
  }
  const row = nearest(...at);
  canvas.classList.toggle("over-dot", !!row);
  if (row !== state.hovered) {
    state.hovered = row;
    peek(row);
    draw();
  }
});

canvas.addEventListener("pointerup", (e) => {
  const at = pointer(e);
  if (state.band) {
    finishBand();
    return;
  }
  if (!state.drag) return;
  const moved = state.drag.moved;
  state.drag = null;
  canvas.classList.remove("panning");
  if (moved) return;

  const row = nearest(...at);
  if (e.ctrlKey && row) {
    if (state.picked.has(row.id)) state.picked.delete(row.id); else state.picked.add(row.id);
    renderTable(); draw();
    return;
  }
  select(row && row !== state.selected ? row : null);
});

canvas.addEventListener("dblclick", (e) => {
  const row = nearest(...pointer(e));
  if (row) window.open(row.url, "_blank", "noopener");
});

canvas.addEventListener("pointerleave", () => {
  if (state.drag || state.band) return;
  state.hovered = null;
  peek(null);
  draw();
});

function finishBand() {
  const b = bandRect(), add = state.band.add;
  state.band = null;
  if (b.w < 4 && b.h < 4) { draw(); return; }
  const inside = state.placed.filter((q) => q.x >= b.x && q.x <= b.x + b.w && q.y >= b.y && q.y <= b.y + b.h);
  if (!add) state.picked = new Set();
  for (const q of inside) state.picked.add(q.row.id);
  state.selected = null;
  card.hidden = true;
  renderTable();
  draw();
}

canvas.addEventListener("wheel", (e) => {
  e.preventDefault();
  if (!state.view) return;
  const requested = e.deltaY < 0 ? 0.85 : 1 / 0.85;

  // Сколько из запрошенного разрешают пределы. На пределе — ничего не
  // делать вовсе, иначе центр всё равно ползёт к курсору.
  const e0 = state.extent;
  const current = (state.want.x1 - state.want.x0) / (e0.x1 - e0.x0);
  const target = Math.min(Math.max(current * requested, 1 / MAX_ZOOM_IN), MAX_ZOOM_OUT);
  const factor = target / current;
  if (Math.abs(factor - 1) < 1e-9) return;

  // Вокруг курсора, и от цели, а не от показанного: щелчки идут быстрее,
  // чем картинка их догоняет.
  const p = plotRect();
  const [px, py] = pointer(e);
  const [ax, ay] = fromScreen(p, px, py, state.want);
  const w = state.want;
  state.want = clampView({
    x0: ax - (ax - w.x0) * factor, x1: ax + (w.x1 - ax) * factor,
    y0: ay - (ay - w.y0) * factor, y1: ay + (w.y1 - ay) * factor,
  });
  card.hidden = !state.selected;
  chase();
}, { passive: false });

window.addEventListener("keydown", (e) => {
  if (e.target.matches("input, select")) return;
  if (e.key === "0") resetView();
  if (e.key === "Escape") { select(null); state.picked = new Set(); renderTable(); draw(); }
});

$("reset").addEventListener("click", () => resetView());
$("clear-pick").addEventListener("click", () => { state.picked = new Set(); select(null); });

// ----------------------------------------------------------- управление ---

for (const id of ["metric", "zone"]) $(id).addEventListener("change", () => { prepare(); updateLegend(); renderTable(); renderStats(); draw(); });
for (const id of ["x-mode", "max-age", "log-x", "log-y", "hide-bumped", "private-only", "hide-promoted", "show-rejected"]) {
  $(id).addEventListener("change", () => {
    prepare();
    state.view = null;
    resetView(false);
    renderTable();
    renderStats();
    savePrefs();
  });
}
$("metric").addEventListener("change", savePrefs);
$("zone").addEventListener("change", savePrefs);

const PREF_IDS = ["x-mode", "metric", "max-age", "log-x", "log-y", "hide-bumped", "private-only", "hide-promoted", "show-rejected", "zone"];
function savePrefs() {
  try {
    const prefs = Object.fromEntries(PREF_IDS.map((id) => [id, $(id).type === "checkbox" ? $(id).checked : $(id).value]));
    prefs.searchId = state.searchId;
    localStorage.setItem("avito-map", JSON.stringify(prefs));
  } catch { /* приватное окно — не беда */ }
}
function loadPrefs() {
  try {
    const prefs = JSON.parse(localStorage.getItem("avito-map") || "{}");
    for (const id of PREF_IDS) {
      if (!(id in prefs)) continue;
      if ($(id).type === "checkbox") $(id).checked = prefs[id]; else $(id).value = prefs[id];
    }
    return prefs;
  } catch { return {}; }
}

function renderStats() {
  const rows = state.rows;
  if (!rows.length) { $("stats").innerHTML = ""; return; }
  const prices = rows.filter((r) => !r.rejected).map((r) => r.price).sort((a, b) => a - b);
  const day = rows.filter((r) => r.age <= 1 && !r.bumped).length;
  const bumped = rows.filter((r) => r.bumped).length;
  const zone = state.median ? rows.filter(inZone).length : 0;
  $("stats").innerHTML = [
    `<b>${rows.length}</b> на карте`,
    prices.length && `медиана <b>${money(state.median)}</b>, половина цен в ${money(quantile(prices, 0.25))} – ${money(quantile(prices, 0.75))}`,
    `новых за сутки <b>${day}</b>`,
    bumped && `поднятых <b>${Math.round((bumped / rows.length) * 100)}%</b>`,
    zone && `в зоне выгоды <b>${zone}</b> — моложе суток, не поднятые и на ${Math.round((1 - ZONE_RATIO) * 100)}%+ дешевле медианы`,
    "размер точки — отзывов у продавца, кольцо — поднятое",
  ].filter(Boolean).join("<br>");
}

// --------------------------------------------------------------- сервер ---

async function api(path, body) {
  const res = await fetch(path, body ? { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) } : {});
  const json = await res.json();
  if (!res.ok) throw new Error(json.error || res.statusText);
  return json;
}

async function loadSearches() {
  state.searches = await api("/api/searches");
  renderSearches();
}

// Поиски — плитками, как ниши в «Конструкторе ниш».
function renderSearches() {
  const needle = $("search-filter").value.trim().toLowerCase();
  const busy = state.status?.scanning;
  const tiles = state.searches
    .filter((s) => !needle || s.spec.name.toLowerCase().includes(needle) || (s.spec.query || "").toLowerCase().includes(needle))
    .map((s) => {
      const sum = s.summary || {}, last = s.lastScan;
      const where = s.spec.url ? "ссылка" : s.spec.region;
      const price = s.spec.min_price || s.spec.max_price
        ? `${s.spec.min_price ? shortMoney(s.spec.min_price) : "0"} – ${s.spec.max_price ? shortMoney(s.spec.max_price) : "∞"}` : "";
      const foot = last?.error
        ? `<span class="err">Авито не пустил</span>`
        : sum.fresh ? `<span class="fresh">+${sum.fresh} новых за сутки</span>` : "";
      return `<div class="tile${s.id === state.searchId ? " active" : ""}${busy === s.spec.name ? " busy" : ""}" data-id="${s.id}">
        <div class="tile-tools">
          <button data-act="delete" title="Удалить поиск">✕</button>
          <span class="tag" title="регион">${esc(where)}</span>
          <span class="grow"></span>
          <button data-act="scan" title="Собрать сейчас">↻</button>
          <button data-act="open" title="Открыть выдачу на Авито">↗</button>
        </div>
        <div class="tile-title">${esc(s.spec.name)}</div>
        ${price ? `<div class="tile-foot"><span>${esc(price)}</span></div>` : ""}
        <div class="tile-foot"><span>${sum.accepted ?? 0} ${plural(sum.accepted ?? 0, "объявление", "объявления", "объявлений")}</span></div>
        ${foot ? `<div class="tile-foot">${foot}</div>` : ""}
      </div>`;
    });
  $("searches").innerHTML = `<div class="tile new" data-act="new"><b>+</b>новый поиск —<br>строка над картой</div>` + tiles.join("");
}

function plural(n, one, few, many) {
  const m10 = n % 10, m100 = n % 100;
  return m10 === 1 && m100 !== 11 ? one : m10 >= 2 && m10 <= 4 && (m100 < 12 || m100 > 14) ? few : many;
}

$("search-filter").addEventListener("input", renderSearches);

$("searches").addEventListener("click", async (e) => {
  const act = e.target.closest("[data-act]")?.dataset.act;
  if (act === "new") { $("q").focus(); return; }
  const tile = e.target.closest(".tile[data-id]");
  if (!tile) return;
  const id = +tile.dataset.id;
  if (act === "scan") { await api(`/api/searches/${id}/scan`, {}); setTimeout(pollStatus, 300); return; }
  if (act === "open") {
    const s = state.searches.find((x) => x.id === id);
    if (s) window.open(s.link, "_blank", "noopener");
    return;
  }
  if (act === "delete") {
    if (!armDelete(tile)) return;
    await api(`/api/searches/${id}/delete`, {});
    if (state.searchId === id) { state.searchId = null; state.data = null; prepare(); resetView(false); renderTable(); renderStats(); }
    loadSearches();
    return;
  }
  openSearch(id);
});

// Удаление — вторым нажатием на тот же ✕, без модальных окон: первое
// только просит подтвердить и само остывает через пару секунд.
function armDelete(tile) {
  const button = tile.querySelector('[data-act="delete"]');
  if (button.dataset.armed) return true;
  button.dataset.armed = "1";
  button.textContent = "удалить?";
  button.style.color = "var(--zone)";
  setTimeout(() => { delete button.dataset.armed; button.textContent = "✕"; button.style.color = ""; }, 2500);
  return false;
}

async function openSearch(id) {
  state.searchId = id;
  state.knownIds = null;
  state.selected = null;
  state.picked = new Set();
  card.hidden = true;
  savePrefs();
  await loadAds(true);
  loadSearches();
}

async function loadAds(fresh = false) {
  if (!state.searchId) return;
  const data = await api(`/api/ads?search=${state.searchId}`);

  // Проявлять только то, чего не было: открытый поиск — готовая вещь и
  // должен быть на экране сразу, а пополнение во время сбора — растущее облако.
  const now = performance.now();
  if (!fresh && state.knownIds) {
    for (const ad of data.ads) if (!state.knownIds.has(ad.id)) state.born.set(ad.id, now);
  }
  state.knownIds = new Set(data.ads.map((a) => a.id));
  state.data = data;
  prepare();
  if (fresh || !state.view) { state.view = null; resetView(false); } else {
    // Не дёргать вид под читателем, только расширить границы данных.
    state.extent = fitExtent() || state.extent;
    state.view = clampView(state.view);
    settle();
  }
  if (state.selected) state.selected = state.rows.find((r) => r.id === state.selected.id) || null;
  renderTable();
  renderStats();
  draw();
}

let statusTimer = 0;
async function pollStatus() {
  clearTimeout(statusTimer);
  try {
    const s = await api("/api/status");
    const was = state.status?.scanning;
    state.status = s;
    const el = $("status");
    el.className = "status" + (s.scanning ? " busy" : s.error ? " error" : "");
    if (s.scanning) el.textContent = `собираю «${s.scanning}»`;
    else if (s.error) el.textContent = "Авито не пускает — подождите или включите прокси";
    else if (s.nextRoundAt) el.textContent = `следующий проход через ${Math.max(0, Math.round((s.nextRoundAt * 1000 - Date.now()) / 60000))} мин`;
    else el.textContent = "";
    if (was !== s.scanning) renderSearches();
    if (was && !s.scanning) { await loadAds(); loadSearches(); }
    statusTimer = setTimeout(pollStatus, s.scanning ? 2000 : 15000);
  } catch {
    statusTimer = setTimeout(pollStatus, 15000);
  }
}

$("search-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  try {
    const { id } = await api("/api/searches", {
      query: $("q").value, region: $("region").value,
      min_price: $("pmin").value, max_price: $("pmax").value,
      include: $("include").value, exclude: $("exclude").value,
    });
    $("search-more").hidden = true;
    await openSearch(id);
    setTimeout(pollStatus, 500);
  } catch (err) {
    $("status").className = "status error";
    $("status").textContent = err.message;
  }
});

document.querySelectorAll(".rail-btn[data-pane]").forEach((btn) => btn.addEventListener("click", () => {
  document.querySelectorAll(".rail-btn[data-pane]").forEach((b) => b.classList.toggle("active", b === btn));
  for (const view of document.querySelectorAll(".pane-view")) view.hidden = view.id !== `pane-${btn.dataset.pane}`;
}));
$("theme").addEventListener("click", () => setTheme(document.documentElement.dataset.theme === "light" ? "dark" : "light"));

// Регион, цена и слова прячутся под воронкой; точка на ней — «что-то задано».
const MORE_IDS = ["pmin", "pmax", "include", "exclude"];
function markMore() {
  $("more-dot").hidden = !(MORE_IDS.some((id) => $(id).value.trim()) || $("region").value.trim() !== "rossiya");
}
$("more").addEventListener("click", () => { $("search-more").hidden = !$("search-more").hidden; });
for (const id of [...MORE_IDS, "region"]) $(id).addEventListener("input", markMore);
document.addEventListener("pointerdown", (e) => {
  if (!e.target.closest(".search-card")) $("search-more").hidden = true;
});
$("rescan-all").addEventListener("click", async () => { await api("/api/scan-all", {}); setTimeout(pollStatus, 300); });

// Пока идёт сбор, облако растёт пачками — подтягивать их чаще.
setInterval(() => { if (state.status?.scanning) loadAds(); }, 4000);
setInterval(() => { if (!state.status?.scanning) loadAds(); }, 60000);

new ResizeObserver(resize).observe(wrap);

(async () => {
  const prefs = loadPrefs();
  updateLegend();
  await loadSearches();
  const id = state.searches.find((s) => s.id === prefs.searchId)?.id ?? state.searches[0]?.id;
  if (id) await openSearch(id);
  else draw();
  pollStatus();
})();
