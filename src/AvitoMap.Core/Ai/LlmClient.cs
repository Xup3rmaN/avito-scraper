using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AvitoMap.Core.Json;


namespace AvitoMap.Core.Ai;

/// <summary>What the user's own key bought, or why it did not.</summary>
public sealed record LlmAnswer(string? Text, string? Error)
{
    public bool Ok => Text is not null;

    public static LlmAnswer From(string text) => new(text, null);

    public static LlmAnswer Failed(string error) => new(null, error);
}

/// <summary>
/// One side of the conversation. Follow-up questions are the point: the first
/// answer is rarely the one the reader wanted, and re-sending the whole brief to
/// ask "and which of those is cheapest to film?" would pay for the analysis
/// twice and lose the thread anyway.
/// </summary>
public sealed record LlmTurn(bool FromUser, string Text)
{
    public static LlmTurn User(string text) => new(true, text);

    public static LlmTurn Model(string text) => new(false, text);
}

/// <summary>
/// One request to whichever model the user connected.
///
/// Raw HTTP against four vendors rather than four SDKs, and deliberately so: the
/// whole surface used here is one POST with a prompt and one string read back
/// out. Four client libraries to do that would be four dependency trees, four
/// release cadences and four sets of breaking changes, for a feature the user
/// can point at any of them.
///
/// The wire shapes sit next to each other on purpose. They differ in every
/// detail that matters — where the key goes, whether the system prompt is a
/// field or a message, and where in the response the text is buried — and having
/// them side by side is what keeps that legible.
/// </summary>
public sealed class LlmClient(HttpClient http)
{
    /// <summary>
    /// Room for the answer. Generous because Claude thinks by default and the
    /// budget covers thinking plus text together — a tight limit there does not
    /// produce a short answer, it produces a truncated one.
    /// </summary>
    private const int MaxTokens = 8000;

    public Task<LlmAnswer> AskAsync(
        LlmProvider provider,
        string apiKey,
        string model,
        string systemPrompt,
        string userPrompt,
        CancellationToken ct = default) =>
        AskAsync(provider, apiKey, model, systemPrompt, [LlmTurn.User(userPrompt)], ct);

    public async Task<LlmAnswer> AskAsync(
        LlmProvider provider,
        string apiKey,
        string model,
        string systemPrompt,
        IReadOnlyList<LlmTurn> turns,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return LlmAnswer.Failed("не задан ключ — откройте настройки и вставьте его");

        if (turns.Count == 0) return LlmAnswer.Failed("нечего спрашивать");

        // Три попытки, и только на тех отказах, которые проходят сами.
        //
        // «Модель перегружена» и «слишком часто» — это не ответ «нет», а
        // «не сейчас»: очередь провайдера полна, и через несколько секунд она
        // обычно расходится. Прежде такой отказ доходил до человека как сбой, и
        // повторял он руками — то есть делал ровно то, что программа может
        // сделать сама.
        //
        // Остальное не повторяется ни разу. Неверный ключ останется неверным,
        // несуществующая модель не появится, отказ фильтра по теме не передумает
        // — повтор там лишь тратит время и деньги: провайдер считает по
        // отправленному.
        //
        // Паузы нарастают — две секунды, потом четыре, — потому что очередь
        // расходится не мгновенно, а повтор в ту же секунду попадает в ту же
        // толчею.
        LlmAnswer last = LlmAnswer.Failed("");

        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(RetryPause * attempt, ct).ConfigureAwait(false);

            last = await AskOnceAsync(provider, apiKey, model, systemPrompt, turns, ct)
                .ConfigureAwait(false);

            if (last.Ok || !WorthRetrying(last.Error)) return last;
        }

        return last;
    }

    /// <summary>
    /// Сколько ждать перед повтором — умножается на номер попытки.
    ///
    /// Настраивается ради тестов: они проверяют, что отказ переведён в понятную
    /// фразу, и ждать ради этого по шесть секунд незачем. В работе значение
    /// остаётся своим.
    /// </summary>
    public static TimeSpan RetryPause { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Стоит ли повторять этот отказ.
    ///
    /// По словам ответа, а не по коду: код мы к этому месту уже потеряли, а
    /// провайдеры и так пишут об этом по-разному. Список короткий и составлен по
    /// тому, что отвечают на деле: Google говорит «high demand», остальные —
    /// «overloaded» или «rate limit».
    /// </summary>
    public static bool WorthRetrying(string? error)
    {
        if (error is not { Length: > 0 }) return false;

        var lower = error.ToLowerInvariant();

        return lower.Contains("high demand", StringComparison.Ordinal)
            || lower.Contains("overload", StringComparison.Ordinal)
            || lower.Contains("unavailable", StringComparison.Ordinal)
            || lower.Contains("rate limit", StringComparison.Ordinal)
            || lower.Contains("try again", StringComparison.Ordinal)
            || lower.Contains("503", StringComparison.Ordinal)
            || lower.Contains("529", StringComparison.Ordinal)
            || lower.Contains("подождать", StringComparison.Ordinal)
            || lower.Contains("сбой на его стороне", StringComparison.Ordinal);
    }

    private async Task<LlmAnswer> AskOnceAsync(
        LlmProvider provider,
        string apiKey,
        string model,
        string systemPrompt,
        IReadOnlyList<LlmTurn> turns,
        CancellationToken ct)
    {
        try
        {
            using var request = Build(provider, apiKey, model, systemPrompt, turns);
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);

            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return LlmAnswer.Failed(Explain(response.StatusCode, body));

            using var document = JsonDocument.Parse(body);
            return Read(provider.Vendor, document.RootElement);
        }
        catch (TaskCanceledException) when (ct.IsCancellationRequested)
        {
            // Остановили руками — это не сбой, и подменять его сообщением о
            // сбое нельзя: человек нажал «стоп» и прочёл бы, что модель не
            // ответила, будто дело в ней.
            //
            // Бросаем дальше: наверху отмену ждут и скажут о ней своими
            // словами.
            throw;
        }
        catch (TaskCanceledException)
        {
            return LlmAnswer.Failed("модель не ответила за отведённое время");
        }
        catch (Exception ex)
        {
            return LlmAnswer.Failed(ex.Message);
        }
    }

    // ---- requests ---------------------------------------------------------

    private static HttpRequestMessage Build(
        LlmProvider provider, string apiKey, string model, string system,
        IReadOnlyList<LlmTurn> turns) =>
        provider.Vendor switch
        {
            LlmVendor.Anthropic => Anthropic(apiKey, model, system, turns),
            LlmVendor.OpenAi => OpenAiShaped(
                "https://api.openai.com/v1/chat/completions", apiKey, model, system, turns),
            LlmVendor.DeepSeek => OpenAiShaped(
                "https://api.deepseek.com/chat/completions", apiKey, model, system, turns),
            LlmVendor.Google => Google(apiKey, model, system, turns),
            _ => throw new NotSupportedException(provider.Name)
        };

    /// <summary>
    /// Anthropic's Messages API. The system prompt is its own top-level field
    /// rather than a message, the key rides <c>x-api-key</c> rather than a bearer
    /// token, and the API version is a required header.
    /// </summary>
    private static HttpRequestMessage Anthropic(
        string apiKey, string model, string system, IReadOnlyList<LlmTurn> turns)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
        {
            Content = JsonContent.Create(new
            {
                model,
                max_tokens = MaxTokens,
                system,
                messages = turns
                    .Select(t => new { role = t.FromUser ? "user" : "assistant", content = t.Text })
                    .ToArray()
            })
        };

        request.Headers.Add("x-api-key", apiKey);
        request.Headers.Add("anthropic-version", "2023-06-01");
        return request;
    }

    /// <summary>
    /// The OpenAI chat-completions shape, which DeepSeek also serves — same body,
    /// same bearer token, different host. No token cap is sent: several current
    /// models reject the older <c>max_tokens</c> field outright, and an answer
    /// this size needs no ceiling anyway.
    /// </summary>
    private static HttpRequestMessage OpenAiShaped(
        string url, string apiKey, string model, string system, IReadOnlyList<LlmTurn> turns)
    {
        // Here the system prompt is the first message rather than a field — the
        // opposite of Anthropic, and the reason these two builders stay apart.
        var messages = new List<object> { new { role = "system", content = system } };
        messages.AddRange(turns.Select(t =>
            (object)new { role = t.FromUser ? "user" : "assistant", content = t.Text }));

        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(new { model, messages })
        };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return request;
    }

    /// <summary>
    /// Gemini. The model name is part of the path, the prompt is nested in
    /// parts, the assistant's role is spelled "model" rather than "assistant",
    /// and the key goes in a header rather than the query string — the documented
    /// alternative puts it in the URL, where it ends up in logs.
    /// </summary>
    private static HttpRequestMessage Google(
        string apiKey, string model, string system, IReadOnlyList<LlmTurn> turns)
    {
        var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent")
        {
            Content = JsonContent.Create(new
            {
                systemInstruction = new { parts = new[] { new { text = system } } },
                contents = turns.Select(t => new
                {
                    role = t.FromUser ? "user" : "model",
                    parts = new[] { new { text = t.Text } }
                }).ToArray()
            })
        };

        request.Headers.Add("x-goog-api-key", apiKey);
        return request;
    }

    // ---- responses --------------------------------------------------------

    private static LlmAnswer Read(LlmVendor vendor, JsonElement root) => vendor switch
    {
        LlmVendor.Anthropic => AnthropicText(root),
        LlmVendor.Google => GoogleText(root),
        _ => OpenAiText(root)
    };

    /// <summary>
    /// Anthropic answers with a list of content blocks, and only the text ones
    /// are the answer. A safety refusal arrives as a perfectly successful
    /// response with an empty list, so the empty case is reported rather than
    /// shown as a blank panel.
    /// </summary>
    private static LlmAnswer AnthropicText(JsonElement root)
    {
        if (JsonWalk.StringAt(root, "stop_reason") == "refusal")
            return LlmAnswer.Failed("модель отказалась отвечать на этот запрос");

        if (JsonWalk.At(root, "content") is not { ValueKind: JsonValueKind.Array } content)
            return LlmAnswer.Failed("в ответе нет текста");

        var text = string.Concat(content.EnumerateArray()
            .Where(block => JsonWalk.StringAt(block, "type") == "text")
            .Select(block => JsonWalk.StringAt(block, "text")));

        return string.IsNullOrWhiteSpace(text)
            ? LlmAnswer.Failed("модель вернула пустой ответ")
            : LlmAnswer.From(text);
    }

    private static LlmAnswer OpenAiText(JsonElement root)
    {
        if (JsonWalk.At(root, "choices") is not { ValueKind: JsonValueKind.Array } choices
            || choices.GetArrayLength() == 0)
            return LlmAnswer.Failed("в ответе нет текста");

        var text = JsonWalk.StringAt(choices[0], "message", "content");

        return string.IsNullOrWhiteSpace(text)
            ? LlmAnswer.Failed("модель вернула пустой ответ")
            : LlmAnswer.From(text);
    }

    private static LlmAnswer GoogleText(JsonElement root)
    {
        if (JsonWalk.At(root, "candidates") is not { ValueKind: JsonValueKind.Array } candidates
            || candidates.GetArrayLength() == 0)
            return LlmAnswer.Failed("в ответе нет текста");

        if (JsonWalk.At(candidates[0], "content", "parts")
            is not { ValueKind: JsonValueKind.Array } parts)
            return LlmAnswer.Failed("в ответе нет текста");

        var text = string.Concat(parts.EnumerateArray()
            .Select(part => JsonWalk.StringAt(part, "text")));

        return string.IsNullOrWhiteSpace(text)
            ? LlmAnswer.Failed("модель вернула пустой ответ")
            : LlmAnswer.From(text);
    }

    // ---- failures --------------------------------------------------------

    /// <summary>
    /// Turns a provider's rejection into something a non-programmer can act on.
    ///
    /// The provider's own message is kept on the end whatever the status: a
    /// wrong model name comes back as a 400 whose body names the field, and
    /// throwing that away in favour of a tidy sentence of our own would leave
    /// the user guessing at exactly the moment they can see the answer.
    /// </summary>
    private static string Explain(System.Net.HttpStatusCode status, string body)
    {
        var detail = ProviderMessage(body);

        // Отказ фильтра содержимого — не ошибка настройки, и говорить о нём
        // надо иначе.
        //
        // Провайдер отвечает тем же 400, что и на кривой запрос, но причина
        // совсем другая: ключ верен, модель на месте, а тема разговора
        // показалась провайдеру рискованной. Человеку, разбирающему выдачу
        // про ножи или лекарства, важно понять, что дело в теме и в
        // провайдере, а не в его ключе и не в поломке программы.
        if (Refused(detail))
            return "провайдер отказался разбирать эту тему"
                   + (detail is null ? "" : $" — {detail}");

        var head = (int)status switch
        {
            401 or 403 => "ключ не принят",
            404 => "такой модели у провайдера нет",
            429 => "провайдер попросил подождать: слишком часто или закончилась квота",
            >= 500 => "у провайдера сбой на его стороне",
            400 => "провайдер не принял запрос",
            _ => $"ошибка {(int)status}"
        };

        return detail is null ? head : $"{head} — {detail}";
    }

    /// <summary>
    /// Похоже ли на отказ фильтра содержимого.
    ///
    /// По словам в ответе, а не по коду: провайдеры отвечают одинаковым 400 и
    /// на кривой JSON, и на неугодную тему, а различаются только текстом.
    /// Список короткий и составлен по тому, что отвечают на деле — DeepSeek
    /// говорит «Content Exists Risk», остальные пишут про policy или safety.
    /// </summary>
    public static bool Refused(string? detail)
    {
        if (detail is null) return false;

        string[] marks =
        [
            "content exists risk",
            "content filter",
            "content_filter",
            "content policy",
            "safety",
            "prohibited_content",
            "blocked",

            // Наша же формулировка из Explain.
            //
            // Отказ проходит через Explain дважды: один раз — когда ответ
            // превращается в текст ошибки, второй — когда этот текст проверяют
            // выше по стеку. После первого прохода английских слов в строке
            // уже нет, остаётся русская фраза, и проверка на ней срывалась:
            // досбор молча считал отказ за «ничего не подошло».
            "отказался разбирать"
        ];

        return marks.Any(m => detail.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// All four bury the human-readable reason in a different place, and one of
    /// them (Google) sometimes wraps the object in an array.
    /// </summary>
    private static string? ProviderMessage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);

            var root = document.RootElement is { ValueKind: JsonValueKind.Array } array
                       && array.GetArrayLength() > 0
                ? array[0]
                : document.RootElement;

            var message = JsonWalk.StringAt(root, "error", "message")
                          ?? JsonWalk.StringAt(root, "error")
                          ?? JsonWalk.StringAt(root, "message");

            return string.IsNullOrWhiteSpace(message) ? null : message.Trim();
        }
        catch (Exception)
        {
            // Not JSON at all — a proxy or gateway page. Its first line is
            // still more use than nothing.
            var line = body.Split('\n').FirstOrDefault()?.Trim();
            return string.IsNullOrWhiteSpace(line) ? null : line[..Math.Min(200, line.Length)];
        }
    }
}
