using DailyWallpaper;
using System.Net;
using System.Text;
using System.Text.Json;

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
var zone = TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.FromHours(8), "Test", "Test");
DateTimeOffset At(int day, int hour) => new(2026, 9, day, hour, 0, 0, TimeSpan.FromHours(8));
bool Due(DateTimeOffset? last, DateTimeOffset now) => Schedule.IsDue(last, now, zone);
Assert(Due(null, At(21, 8)), "Empty cache must refresh before 9");
Assert(!Due(At(20, 9), At(21, 8)), "Must wait until 9 with a cache");
Assert(Due(At(20, 9), At(21, 9)), "9:00 boundary");
Assert(Due(At(21, 8), At(21, 9)), "Early download must refresh at 9");
Assert(!Due(At(21, 9), At(21, 18)), "No repeated daily download");
Assert(Due(At(19, 9), At(21, 18)), "Missed update after resume");
Assert(Due(At(20, 9).ToUniversalTime(), At(21, 9).ToUniversalTime()), "Time-zone conversion");
for (var value = 1; value <= 255; value++)
{
    var c = (byte)value;
    var dark = DarkTone.Apply(c, c, c);
    Assert(dark.R <= c && dark.R == dark.G && dark.G == dark.B, "Neutral darkening");
    if (value > 20) Assert(dark.R < c && dark.R > 0, "Preserve visible detail");
}
Assert(DarkTone.Apply(0, 0, 0) == ((byte)0, (byte)0, (byte)0), "Preserve black");
var white = DarkTone.Apply(255,255,255).R;
Assert(DarkTone.ToLinear(white) < Math.Pow(2,-0.65), "Highlights need extra suppression");
var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
try
{
    var handler = new FakeHttp();
    using var client = new HttpClient(handler);
    var renderer = new FakeRenderer();
    var store = new WallpaperStore(directory, renderer, client);
    var wallpaper = new Wallpaper("../../outside.png", new Uri("https://example.com/image.png"), "2026-09-21", "global", "Test");
    var original = Encoding.UTF8.GetBytes("valid image");
    var cached = store.Prepare(wallpaper, original, At(21, 9));
    Assert(File.ReadAllBytes(cached.ImagePath(directory, false)).SequenceEqual(original), "Original byte preservation");
    Assert(Path.GetFileName(cached.OriginalName) == cached.OriginalName, "Ignore remote file name");
    Assert(store.Load() == cached, "Cache round trip");
    renderer.Reject = true;
    try { store.Prepare(wallpaper, [], At(22,9)); throw new Exception("Invalid image accepted"); }
    catch (InvalidDataException) { }
    renderer.Reject = false;
    Assert(store.Load() == cached, "Failure preserves previous cache");
    using (var cancelled = new CancellationTokenSource())
    {
        cancelled.Cancel();
        try { store.Prepare(wallpaper, original, At(22,9), cancelled.Token); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { }
    }
    Assert(store.Load() == cached, "Cancellation preserves cache");
    var parsedUrl = WallpaperStore.ParseBingArchive(Encoding.UTF8.GetBytes(
        """{"images":[{"enddate":"20260921","url":"/th?id=OHR.Sample_UHD.jpg&rf=LaDigue_UHD.jpg&pid=hp&w=3840&h=2160&rs=1&c=4","copyright":"Sample Desc (© Author)"}]}"""));
    Assert(parsedUrl.Url.AbsoluteUri == "https://www.bing.com/th?id=OHR.Sample_UHD.jpg", "Bing URL truncation");
    Assert(parsedUrl.FileName == "OHR.Sample_UHD.jpg" && parsedUrl.Date == "2026-09-21" &&
           parsedUrl.Region == "global" && parsedUrl.Description == "Sample Desc (© Author)", "Bing metadata mapping");
    var parsedFallback = WallpaperStore.ParseBingArchive(Encoding.UTF8.GetBytes(
        """{"images":[{"enddate":"20260922","urlbase":"/th?id=OHR.BaseOnly","title":"Fallback Title"}]}"""));
    Assert(parsedFallback.Url.AbsoluteUri == "https://www.bing.com/th?id=OHR.BaseOnly_UHD.jpg", "Bing urlbase fallback");
    Assert(parsedFallback.FileName == "OHR.BaseOnly_UHD.jpg" && parsedFallback.Description == "Fallback Title", "Bing title fallback");
    foreach (var badPayload in new[]
    {
        """{"images":[]}""",
        """{"images":[{"enddate":"20260921"}]}""",
        """{"images":[{"enddate":"20260921","url":"http://www.bing.com/th?id=insecure.jpg"}]}"""
    })
    {
        try { WallpaperStore.ParseBingArchive(Encoding.UTF8.GetBytes(badPayload)); throw new Exception("Invalid Bing metadata accepted"); }
        catch (InvalidDataException) { }
    }

    static byte[] BingPayload(string enddate, string url = "/th?id=OHR.Test_UHD.png&rf=LaDigue_UHD.jpg&pid=hp&w=3840&h=2160",
        string copyright = "Test") => JsonSerializer.SerializeToUtf8Bytes(new
    {
        images = new[] { new { enddate, url, copyright } }
    });

    handler.Metadata = BingPayload("20260921");
    handler.Image = original;
    // 2026-09-22 18:00 +08:00 corresponds to 2026-09-22 03:00 PDT in America/Los_Angeles.
    var marketDay22 = At(22, 18);
    var marketDay23 = At(23, 18);
    async Task ExpectPending(byte[] payload)
    {
        handler.Metadata = payload;
        try { await store.FetchAsync(marketDay22, CancellationToken.None); throw new Exception("Unchanged wallpaper accepted"); }
        catch (WallpaperNotUpdatedException) { }
        Assert(store.Load() == cached, "Pending update preserves cache and refresh timestamp");
        Assert(Directory.GetFiles(directory).Length == 3, "Pending update must not create image files");
    }
    await ExpectPending(BingPayload("20260921"));
    Assert(handler.Count == 1, "Stale date must skip image download");
    foreach (var invalidDate in new[] { "invalid", "20260230", "" })
    {
        var count = handler.Count;
        handler.Metadata = BingPayload(invalidDate);
        try { await store.FetchAsync(marketDay22, CancellationToken.None); throw new Exception("Invalid date accepted"); }
        catch (InvalidDataException) { }
        Assert(handler.Count == count + 1 && store.Load() == cached, "Invalid date skips image and preserves cache");
    }
    await ExpectPending(BingPayload("20260922", "/th?id=OHR.Renamed_UHD.png&rf=LaDigue_UHD.jpg"));
    // A new URL is not proof of new image content; an unchanged URL may serve a new image.
    handler.Metadata = BingPayload("20260922");
    handler.Image = Encoding.UTF8.GetBytes("new image content");
    var beforeFetch = handler.Count;
    var fetched = await store.FetchAsync(marketDay22, CancellationToken.None);
    Assert(handler.Count == beforeFetch + 2 && store.Load() == fetched && fetched != cached, "New date and image accepted even with same URL");
    beforeFetch = handler.Count;
    var repeated = await store.FetchAsync(At(22, 19), CancellationToken.None);
    Assert(handler.Count == beforeFetch + 1 && repeated == fetched, "Same date skips image download and preserves refresh timestamp");
    handler.Metadata = BingPayload("20260924");
    handler.Image = Encoding.UTF8.GetBytes("early release image content");
    beforeFetch = handler.Count;
    fetched = await store.FetchAsync(At(23,22), CancellationToken.None);
    Assert(handler.Count == beforeFetch + 2 && store.Load() == fetched && fetched.Wallpaper.Date == "2026-09-24",
        "Early release is downloaded and cached with its published date");
    Assert(fetched.RefreshedAt == At(23,22), "Early release retains actual refresh time");
    beforeFetch = handler.Count;
    repeated = await store.FetchAsync(At(23,23), CancellationToken.None);
    Assert(handler.Count == beforeFetch + 1 && repeated == fetched, "Repeated future date skips image download");
    handler.Metadata = BingPayload("20260923");
    beforeFetch = handler.Count;
    try { await store.FetchAsync(At(23,23), CancellationToken.None); throw new Exception("Date rollback accepted"); }
    catch (WallpaperNotUpdatedException) { }
    Assert(handler.Count == beforeFetch + 1 && store.Load() == fetched, "Earlier server date preserves early release cache");
    handler.Fail = true;
    try { await store.FetchAsync(marketDay23, CancellationToken.None); throw new Exception("HTTP error accepted"); }
    catch (HttpRequestException) { }
    Assert(store.Load() == fetched, "HTTP failure preserves cache");
    File.Delete(fetched.ImagePath(directory, true));
    Assert(store.Load() is null, "Missing dark image rejects cache");
    File.WriteAllText(Path.Combine(directory,"current.json"), "broken json");
    Assert(store.Load() is null, "Corrupt manifest rejects cache");
    File.WriteAllText(Path.Combine(directory,"current.json"), JsonSerializer.Serialize(cached with { OriginalName = "../outside.jpg" }));
    Assert(store.Load() is null, "Manifest traversal rejected");
    Console.WriteLine("PASS: scheduling, time zones, tone mapping, cache, bing archive parsing, date validation, duplicate images, original preservation, cancellation, HTTP failures, path validation");
}
finally { Directory.Delete(directory, true); }

CacheTests.Run();

sealed class FakeRenderer : IImageRenderer
{
    public bool Reject;
    public byte[] CreateDarkJpeg(byte[] original) => Reject ? throw new InvalidDataException() : [1,2,3];
    public bool IsValid(string path) => File.Exists(path);
}
sealed class FakeHttp : HttpMessageHandler
{
    public byte[] Metadata = [];
    public byte[] Image = [];
    public bool Fail;
    public int Count;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Count++;
        return Task.FromResult(new HttpResponseMessage(Fail ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
        { Content = new ByteArrayContent(request.RequestUri == WallpaperStore.BingArchiveUri ? Metadata : Image) });
    }
}
