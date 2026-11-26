using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AvitoMap.Core.Model;

namespace AvitoMap.Core.Monitoring;

/// <summary>Сообщения в Telegram через Bot API.</summary>
public sealed class Telegram(HttpClient http, string token, string chatId)
{
    public bool Enabled => !string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(chatId);

    public static string Money(long? value) => value is { } v ? v.ToString("N0").Replace(' ', ' ') + " ₽" : "без цены";

    public static string Ago(long ms, long nowMs)
    {
        var minutes = (nowMs - ms) / 60000.0;
        return minutes switch
        {
            < 1 => "только что",
            < 60 => $"{(int)minutes} мин назад",
            < 48 * 60 => $"{(int)(minutes / 60)} ч назад",
            _ => $"{(int)(minutes / 1440)} дн назад",
        };
    }

    public static string Format(Ad ad, string searchName, double? median, long? was, long nowMs)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var text = new StringBuilder();
        text.AppendLine($"<b>{E(ad.Title)}</b>");

        var price = Money(ad.Price);
        if (was is { } w) price = $"<s>{Money(w)}</s> → {price}  📉";
        if (median is { } m && ad.Price is { } p && m > 0) price += $"  ({(p / m - 1) * 100:+0;-0}% к медиане)";
        text.AppendLine("💰 " + price);

        var seller = new List<string>();
        if (ad.SellerRating is { } rating) seller.Add($"⭐ {rating:0.#}");
        if (ad.SellerReviews is { } reviews) seller.Add($"{reviews} отз.");
        if (ad.SellerName.Length > 0) seller.Add(E(ad.SellerName) + (ad.IsCompany ? " (компания)" : ""));
        if (seller.Count > 0) text.AppendLine(string.Join(" · ", seller));

        var place = string.Join(", ", new[] { ad.Location, ad.Metro }.Where(s => s.Length > 0));
        if (place.Length > 0) text.AppendLine("📍 " + E(place));
        if (ad.Condition.Length > 0) text.AppendLine("🔧 " + E(ad.Condition));
        text.AppendLine($"🕒 {Ago(ad.SortTs, nowMs)} · {E(searchName)}");
        text.Append($"<a href=\"{E(ad.Url)}\">Открыть на Авито</a>");
        return text.ToString();
    }

    private async Task<bool> CallAsync(string method, object payload, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            HttpResponseMessage response;
            try
            {
                response = await http.PostAsJsonAsync($"https://api.telegram.org/bot{token}/{method}", payload, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                return false;
            }

            using (response)
            {
                if ((int)response.StatusCode == 429)
                {
                    // Telegram сам говорит, сколько ждать.
                    var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    var retry = 5;
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        retry = Json.JsonWalk.LongAt(doc.RootElement, "parameters", "retry_after") is { } r ? (int)r : 5;
                    }
                    catch (JsonException) { }
                    await Task.Delay(TimeSpan.FromSeconds(retry + 1), ct).ConfigureAwait(false);
                    continue;
                }
                return response.IsSuccessStatusCode;
            }
        }
        return false;
    }

    public async Task<bool> SendAdAsync(string text, string? image, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(image)
            && await CallAsync("sendPhoto", new { chat_id = chatId, photo = image, caption = text, parse_mode = "HTML" }, ct).ConfigureAwait(false))
            return true;
        return await CallAsync("sendMessage", new { chat_id = chatId, text, parse_mode = "HTML", disable_web_page_preview = true }, ct).ConfigureAwait(false);
    }
}
