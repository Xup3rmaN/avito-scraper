using Avalonia;

namespace AvitoMap.App;

internal static class Program
{
    private static readonly string CrashLog = Path.Combine(Path.GetTempPath(), "avitomap-crash.txt");

    /// <summary>
    /// У настольной программы нет консоли, и падение выглядит как исчезнувшее
    /// окно. Этот файл — единственный след.
    /// </summary>
    public static void Log(string kind, object? what)
    {
        try
        {
            File.AppendAllText(CrashLog, $"{DateTime.Now} {kind}{Environment.NewLine}{what}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
    }

    [STAThread]
    public static void Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log("UNHANDLED", e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log("UNOBSERVED", e.Exception);
            e.SetObserved();
        };

        // Одна программа на пользователя: два окна над одной базой видят
        // каждое своё и пишут поверх друг друга.
        using var only = new Mutex(true, "AvitoMap.SingleInstance", out var first);
        if (!first && !args.Contains("--snapshot")) return;

        // Встроенному браузеру — своя папка в профиле пользователя: рядом с
        // программой писать можно не всегда, а без папки движок не встаёт.
        try
        {
            var browser = Path.Combine(AppSettings.Folder, "browser");
            Directory.CreateDirectory(browser);
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", browser);
        }
        catch (IOException)
        {
        }

        App.Args = args;
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace().StartWithClassicDesktopLifetime(args);
    }
}
