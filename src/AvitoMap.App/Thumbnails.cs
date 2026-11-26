using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;

namespace AvitoMap.App;

/// <summary>
/// Фото объявлений: из памяти, с диска или из сети — в таком порядке.
/// Дисковый кэш нужен, чтобы список и карточка не перекачивали одно и то же
/// при каждом открытии поиска.
/// </summary>
public static class Thumbnails
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> Memory = new();
    private static readonly string Folder = Path.Combine(AppSettings.Folder, "thumbs");

    static Thumbnails()
    {
        Http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:133.0) Gecko/20100101 Firefox/133.0");
    }

    public static Task<Bitmap?> GetAsync(string url, int width)
    {
        if (string.IsNullOrEmpty(url)) return Task.FromResult<Bitmap?>(null);
        return Memory.GetOrAdd($"{width}:{url}", _ => LoadAsync(url, width));
    }

    private static async Task<Bitmap?> LoadAsync(string url, int width)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var name = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(url)))[..20] + ".jpg";
            var path = Path.Combine(Folder, name);

            if (!File.Exists(path))
            {
                var bytes = await Http.GetByteArrayAsync(url).ConfigureAwait(false);
                await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
            }

            await using var stream = File.OpenRead(path);
            return Bitmap.DecodeToWidth(stream, width);
        }
        catch (Exception)
        {
            // Нет фото — карточка без фото, а не ошибка.
            return null;
        }
    }
}
