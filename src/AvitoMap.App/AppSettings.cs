using System.Text.Json;
using System.Text.Json.Serialization;
using AvitoMap.Core.Ai;

namespace AvitoMap.App;

/// <summary>
/// Настройки программы — JSON в папке пользователя. Ключи нейросети и
/// Telegram запечатаны DPAPI (см. <see cref="SecretStore"/>): на диске они
/// бесполезны для другой учётной записи и другой машины.
/// </summary>
public sealed class AppSettings
{
    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AvitoMap");

    private static string FilePath => Path.Combine(Folder, "settings.json");

    public string Theme { get; set; } = "dark";

    public LlmVendor Vendor { get; set; } = LlmVendor.DeepSeek;

    public string Model { get; set; } = "";

    public string LlmKeySealed { get; set; } = "";

    public string TelegramTokenSealed { get; set; } = "";

    public string TelegramChat { get; set; } = "";

    public bool NotifyFirstScan { get; set; }

    public string Proxy { get; set; } = "";

    public string ProxyChangeUrl { get; set; } = "";

    public double IntervalMinutes { get; set; } = 10;

    public double DelaySeconds { get; set; } = 8;

    public bool Monitor { get; set; } = true;

    /// <summary>Собирать выдачу невидимым браузером — реже 439, чем запросом из кода.</summary>
    public bool BrowserScan { get; set; } = true;

    public long LastSearch { get; set; }

    // Вид карты — запоминается между запусками.
    public string Metric { get; set; } = "deal";

    public bool ByCreation { get; set; }

    public bool LogX { get; set; } = true;

    public bool LogY { get; set; } = true;

    public bool ShowZone { get; set; } = true;

    // Окно: размер, место и «развёрнуто». Место проверяется при запуске —
    // монитор могли отключить, и окно не должно открыться там, где его нет.
    public double WindowWidth { get; set; }

    public double WindowHeight { get; set; }

    public int? WindowX { get; set; }

    public int? WindowY { get; set; }

    public bool Maximized { get; set; }

    /// <summary>
    /// Не писать на диск. Для снимков окна: проверочный запуск не должен
    /// менять тему и выбранный поиск у человека, который пользуется программой.
    /// </summary>
    [JsonIgnore]
    public bool ReadOnly { get; set; }

    // Открытые значения ключей — только в памяти. В файл идут запечатанные:
    // без JsonIgnore ключ лёг бы в JSON открытым текстом, а при чтении пустое
    // открытое поле затирало бы запечатанное.
    [JsonIgnore]
    public string LlmKey
    {
        get => SecretStore.Unprotect(LlmKeySealed);
        set => LlmKeySealed = SecretStore.Protect(value);
    }

    [JsonIgnore]
    public string TelegramToken
    {
        get => SecretStore.Unprotect(TelegramTokenSealed);
        set => TelegramTokenSealed = SecretStore.Protect(value);
    }

    [JsonIgnore]
    public LlmProvider Provider => LlmProviders.ByVendor(Vendor);

    [JsonIgnore]
    public string ModelOrDefault => string.IsNullOrWhiteSpace(Model) ? Provider.DefaultModel : Model;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new AppSettings()
                : new AppSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new AppSettings();
        }
    }

    public void Save()
    {
        if (ReadOnly) return;
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (IOException)
        {
        }
    }
}
