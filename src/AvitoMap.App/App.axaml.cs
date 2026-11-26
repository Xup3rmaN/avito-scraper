using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace AvitoMap.App;

public partial class App : Application
{
    public static string[] Args { get; set; } = [];

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Случайное исключение в потоке интерфейса не должно закрывать
            // окно: всё, что программа собрала, уже на диске, и худшее, во что
            // обойдётся проглоченная ошибка, — панель, которая не обновилась.
            Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                Program.Log("UI", e.Exception);
                e.Handled = true;
            };

            var settings = AppSettings.Load();
            RequestedThemeVariant = settings.Theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
            desktop.MainWindow = new MainWindow(settings, Args);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
