namespace AvitoMap.Core.Ai;

public enum LlmVendor
{
    Anthropic = 0,
    OpenAi = 1,
    Google = 2,
    DeepSeek = 3
}

/// <summary>
/// One model vendor the user can plug their own key into.
///
/// Bring-your-own-key, and that is the whole business case: the analysis costs
/// us nothing, the user pays their provider directly at cost, and no request
/// ever passes through a server of ours. It also means the key is theirs to
/// revoke and the spend is theirs to see — which is easier to trust than a
/// subscription that bundles tokens.
///
/// <see cref="DefaultModel"/> is a starting point, not a constraint. Model names
/// churn faster than this program ships, so the field stays editable and a wrong
/// name comes back as the provider's own error message rather than as ours.
/// </summary>
public sealed record LlmProvider(
    LlmVendor Vendor,
    string Name,
    string DefaultModel,
    string KeysUrl,
    string Hint)
{
    public override string ToString() => Name;
}

public static class LlmProviders
{
    public static IReadOnlyList<LlmProvider> All { get; } =
    [
        new(LlmVendor.Anthropic, "Anthropic · Claude", "claude-sonnet-5-5",
            "https://console.anthropic.com/settings/keys",
            "Самые сильные ответы на длинных разборах. Платится за токены, "
            + "разбор одной выдачи — несколько центов."),

        new(LlmVendor.OpenAi, "OpenAI · ChatGPT", "gpt-5.6-luna",
            "https://platform.openai.com/api-keys",
            "Ключ от API, а не подписка ChatGPT Plus — это разные вещи, "
            + "и подписка здесь не подойдёт."),

        new(LlmVendor.Google, "Google · Gemini", "gemini-3.6-flash",
            "https://aistudio.google.com/apikey",
            "У Google есть бесплатный лимит в AI Studio — дешёвый способ "
            + "попробовать, как это вообще работает."),

        new(LlmVendor.DeepSeek, "DeepSeek", "deepseek-chat",
            "https://platform.deepseek.com/api_keys",
            "Дешевле остальных в разы. Отвечает по-русски нормально, "
            + "но разбор выходит суше.")
    ];

    public static LlmProvider ByVendor(LlmVendor vendor) =>
        All.FirstOrDefault(p => p.Vendor == vendor) ?? All[0];
}
