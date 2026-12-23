using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DailyWallpaper;

public sealed record Wallpaper(
    [property: JsonPropertyName("file_name")] string FileName,
    [property: JsonPropertyName("url")] Uri Url,
    [property: JsonPropertyName("date")] string Date,
    [property: JsonPropertyName("region")] string Region,
    [property: JsonPropertyName("desc")] string Description);

public sealed record CachedWallpaper(Wallpaper Wallpaper, string OriginalName, string DarkName,
    DateTimeOffset RefreshedAt)
{
    public string ImagePath(string directory, bool dark) =>
        Path.Combine(directory, dark ? DarkName : OriginalName);
}

public interface IImageRenderer
{
    byte[] CreateDarkJpeg(byte[] original);
    bool IsValid(string path);
}

public sealed class WallpaperNotUpdatedException(string message) : Exception(message);

public static class Schedule
{
    public static bool IsDue(DateTimeOffset? last, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (last is null) return true;
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var scheduled = local.Date.AddHours(9);
        return local.DateTime >= scheduled &&
            TimeZoneInfo.ConvertTime(last.Value, zone).DateTime < scheduled;
    }
}

public static class DarkTone
{
    public static double ToLinear(byte value)
    {
        var c = value / 255.0;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    public static byte ToSrgb(double value)
    {
        var c = value <= 0.0031308 ? 12.92 * value : 1.055 * Math.Pow(value, 1 / 2.4) - 0.055;
        return (byte)Math.Clamp((int)Math.Round(c * 255), 0, 255);
    }

    public static (byte R, byte G, byte B) Apply(byte r, byte g, byte b)
    {
        var lr = ToLinear(r);
        var lg = ToLinear(g);
        var lb = ToLinear(b);
        var luminance = 0.2126 * lr + 0.7152 * lg + 0.0722 * lb;
        // 在线性光空间降低曝光；按亮度压制高光，避免各通道分别处理造成偏色。
        var highlight = Math.Clamp((luminance - 0.25) / 0.75, 0, 1);
        var gain = Math.Pow(2, -0.65) * (1 - 0.35 * highlight * highlight);
        return (ToSrgb(lr * gain), ToSrgb(lg * gain), ToSrgb(lb * gain));
    }
}

public sealed class WallpaperStore(string directory, IImageRenderer renderer, HttpClient client)
{
    public const int MaxCachedWallpapers = 30;
    public const long MaxCacheBytes = 200L * 1024 * 1024;
    public static readonly Uri BingOrigin = new("https://www.bing.com");
    public static readonly Uri BingArchiveUri = new(
        "https://www.bing.com/HPImageArchive.aspx?format=js&idx=0&n=1&uhd=1&uhdwidth=3840&uhdheight=2160&mkt=en-WW");
    public static readonly TimeZoneInfo BingMarketTimeZone = ResolveBingTimeZone();

    private static TimeZoneInfo ResolveBingTimeZone()
    {
        if (TimeZoneInfo.TryFindSystemTimeZoneById("America/Los_Angeles", out var iana)) return iana;
        if (TimeZoneInfo.TryFindSystemTimeZoneById("Pacific Standard Time", out var windows)) return windows;
        return TimeZoneInfo.CreateCustomTimeZone("BingMarket", TimeSpan.FromHours(-8), "BingMarket", "BingMarket");
    }
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public string DirectoryPath => directory;
    private string Manifest => Path.Combine(directory, "current.json");

    private sealed record BingArchiveResponse(
        [property: JsonPropertyName("images")] BingArchiveImage[]? Images);

    private sealed record BingArchiveImage(
        [property: JsonPropertyName("enddate")] string? EndDate,
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("urlbase")] string? UrlBase,
        [property: JsonPropertyName("copyright")] string? Copyright,
        [property: JsonPropertyName("title")] string? Title);

    public static Wallpaper ParseBingArchive(byte[] payload)
    {
        var archive = JsonSerializer.Deserialize<BingArchiveResponse>(payload);
        var image = archive?.Images?.FirstOrDefault() ?? throw new InvalidDataException("壁纸信息为空");
        string rawPath;
        if (!string.IsNullOrWhiteSpace(image.Url))
        {
            var trimmed = image.Url.Trim();
            var amp = trimmed.IndexOf('&');
            rawPath = amp >= 0 ? trimmed[..amp] : trimmed;
        }
        else if (!string.IsNullOrWhiteSpace(image.UrlBase))
        {
            rawPath = image.UrlBase.Trim() + "_UHD.jpg";
        }
        else
        {
            throw new InvalidDataException("壁纸地址为空");
        }
        Uri? uri = rawPath.StartsWith('/')
            ? (Uri.TryCreate(BingOrigin, rawPath, out var relative) ? relative : null)
            : (Uri.TryCreate(rawPath, UriKind.Absolute, out var absolute) ? absolute : null);
        if (uri is null || !uri.IsAbsoluteUri || !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(uri.Host))
            throw new InvalidDataException("壁纸地址必须使用 HTTPS");
        if (!DateOnly.TryParseExact(image.EndDate?.Trim(), "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var published))
            throw new InvalidDataException("壁纸日期无效");
        var fileName = ExtractFileName(uri);
        var description = !string.IsNullOrWhiteSpace(image.Copyright)
            ? image.Copyright.Trim()
            : image.Title?.Trim() ?? string.Empty;
        return new Wallpaper(fileName, uri, published.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "global", description);
    }

    private static string ExtractFileName(Uri uri)
    {
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            if (equals <= 0) continue;
            if (!pair[..equals].Equals("id", StringComparison.OrdinalIgnoreCase)) continue;
            var value = Uri.UnescapeDataString(pair[(equals + 1)..]).Trim();
            if (!string.IsNullOrEmpty(value)) return value;
        }
        return Path.GetFileName(uri.AbsolutePath);
    }

    public CachedWallpaper? Load()
    {
        try
        {
            var cached = JsonSerializer.Deserialize<CachedWallpaper>(File.ReadAllBytes(Manifest), Json);
            if (cached?.Wallpaper?.Url is null || !SafeName(cached.OriginalName) || !SafeName(cached.DarkName))
                return null;
            if (!renderer.IsValid(cached.ImagePath(directory, false)) ||
                !renderer.IsValid(cached.ImagePath(directory, true))) return null;
            Cleanup(cached);
            return cached;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static bool SafeName(string? name) => !string.IsNullOrWhiteSpace(name) &&
        name.IndexOfAny(['/', '\\', ':']) < 0 && name != "." && name != ".." &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    public async Task<CachedWallpaper> FetchAsync(DateTimeOffset now, CancellationToken cancellation)
    {
        var metadata = await DownloadAsync(BingArchiveUri, cancellation);
        var wallpaper = ParseBingArchive(metadata);
        var published = DateOnly.ParseExact(wallpaper.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, BingMarketTimeZone).DateTime);
        // Bing 可能提前上线图片，允许服务端日期晚于市场当天。
        if (published < today)
            throw new WallpaperNotUpdatedException($"服务端尚未提供今日壁纸：{wallpaper.Date}");
        var current = Load();
        if (current is not null && DateOnly.TryParseExact(current.Wallpaper.Date, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var previous))
        {
            if (published < previous)
                throw new WallpaperNotUpdatedException("服务端壁纸日期早于本地缓存");
            if (published == previous &&
                string.Equals(current.Wallpaper.Region, wallpaper.Region, StringComparison.OrdinalIgnoreCase))
                return current;
        }
        var original = await DownloadAsync(wallpaper.Url, cancellation);
        if (current is not null)
        {
            var previousImage = await File.ReadAllBytesAsync(current.ImagePath(directory, false), cancellation);
            if (SHA256.HashData(original).AsSpan().SequenceEqual(SHA256.HashData(previousImage)))
                throw new WallpaperNotUpdatedException("壁纸日期已更新，但图片内容尚未变化");
        }
        return await Task.Run(() => Prepare(wallpaper, original, now, cancellation), cancellation);
    }

    private async Task<byte[]> DownloadAsync(Uri url, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await client.SendAsync(request, cancellation);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(cancellation);
    }

    public CachedWallpaper Prepare(Wallpaper wallpaper, byte[] original, DateTimeOffset now,
        CancellationToken cancellation = default)
    {
        var dark = renderer.CreateDarkJpeg(original);
        cancellation.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        var id = Guid.NewGuid().ToString("N");
        var extension = (wallpaper.Url.AbsolutePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
            wallpaper.FileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) ? ".png" : ".jpg";
        var cached = new CachedWallpaper(wallpaper, id + "-original" + extension, id + "-dark.jpg", now);
        try
        {
            // 唯一文件名避免桌面沿用旧图片缓存；最后提交清单才能保留失败前的有效壁纸。
            File.WriteAllBytes(cached.ImagePath(directory, false), original);
            File.WriteAllBytes(cached.ImagePath(directory, true), dark);
            cancellation.ThrowIfCancellationRequested();
            var temporary = Manifest + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(cached, Json));
                File.Move(temporary, Manifest, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        catch
        {
            foreach (var path in new[] { cached.ImagePath(directory, false), cached.ImagePath(directory, true) })
                try { File.Delete(path); } catch (IOException) { }
            throw;
        }
        Cleanup(cached);
        return cached;
    }

    private void Cleanup(CachedWallpaper current)
    {
        try
        {
            // 只处理本应用生成的图片；按组清理，保留当前清单引用的原图和深色图。
            var groups = new DirectoryInfo(directory).EnumerateFiles()
                .Where(file => IsCacheImage(file.Name))
                .GroupBy(file => file.Name[..32], StringComparer.OrdinalIgnoreCase)
                .Select(group => new
                {
                    Files = group.ToArray(),
                    Bytes = group.Sum(file => file.Length),
                    Updated = group.Max(file => file.LastWriteTimeUtc),
                    Protected = group.Any(file =>
                        file.Name.Equals(current.OriginalName, StringComparison.OrdinalIgnoreCase) ||
                        file.Name.Equals(current.DarkName, StringComparison.OrdinalIgnoreCase))
                })
                .OrderBy(group => group.Updated).ToArray();
            var count = groups.Length;
            var bytes = groups.Sum(group => group.Bytes);
            foreach (var group in groups)
            {
                if (count <= MaxCachedWallpapers && bytes <= MaxCacheBytes) break;
                if (group.Protected) continue;
                var deleted = true;
                foreach (var file in group.Files)
                {
                    try
                    {
                        var length = file.Length;
                        file.Delete();
                        bytes -= length;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { deleted = false; }
                }
                if (deleted) count--;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 文件被占用或暂时无权限时，下次加载或保存缓存再尝试。
        }
    }

    private static bool IsCacheImage(string name) => name.Length > 32 &&
        Guid.TryParseExact(name[..32], "N", out _) &&
        (name[32..].Equals("-original.jpg", StringComparison.OrdinalIgnoreCase) ||
         name[32..].Equals("-original.png", StringComparison.OrdinalIgnoreCase) ||
         name[32..].Equals("-dark.jpg", StringComparison.OrdinalIgnoreCase));
}
