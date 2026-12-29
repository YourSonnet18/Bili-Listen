using System.IO;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Net.Http.Headers;

namespace BiliListen.Windows;

internal sealed class BiliVideoService
{
    private static readonly CookieContainer Cookies = new();
    private static readonly HttpClient Client = CreateClient();
    private static readonly SemaphoreSlim CookieLock = new(1, 1);
    private static bool _cookiesInitialized;

    internal static int ParsePageNumber(string videoUrl)
    {
        if (!Uri.TryCreate(videoUrl, UriKind.Absolute, out var uri))
            return 1;
        foreach (var parameter in uri.Query.TrimStart('?').Split('&'))
        {
            var pair = parameter.Split('=', 2);
            if (pair.Length == 2 && pair[0] == "p" &&
                int.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out var page) &&
                page > 0)
                return page;
        }
        return 1;
    }

    internal async Task<BiliVideoInfo> GetVideoInfoAsync(string bvid, CancellationToken cancellationToken)
    {
        var uri = new Uri($"https://api.bilibili.com/x/web-interface/view?bvid={Uri.EscapeDataString(bvid)}");
        using var document = await GetApiDocumentAsync(uri, cancellationToken);
        var data = GetData(document.RootElement);
        var title = GetString(data, "title");
        var pages = ParseVideoPages(data);

        if (pages.Length == 0 || pages.All(page => page.Cid <= 0))
        {
            var pageListUri = new Uri(
                $"https://api.bilibili.com/x/player/pagelist?bvid={Uri.EscapeDataString(bvid)}");
            using var pageList = await GetApiDocumentAsync(pageListUri, cancellationToken);
            pages = ParsePageListResponse(pageList.RootElement).ToArray();
        }

        return new BiliVideoInfo(title, pages);
    }

    internal static BiliVideoPage[] ParseVideoPages(JsonElement data)
    {
        var pages = data.TryGetProperty("pages", out var pagesElement) &&
            pagesElement.ValueKind == JsonValueKind.Array
                ? ParsePages(pagesElement)
                : [];
        if (pages.Any(page => page.Cid > 0))
            return pages;

        var cid = GetLong(data, "cid");
        return cid > 0
            ? [new BiliVideoPage(1, cid, GetString(data, "title"), GetDouble(data, "duration"))]
            : pages;
    }

    internal static IReadOnlyList<BiliVideoPage> ParsePageListResponse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array)
            return [];

        return ParsePages(data);
    }

    private static BiliVideoPage[] ParsePages(JsonElement pages) =>
        pages.EnumerateArray()
            .Where(page => page.ValueKind == JsonValueKind.Object)
            .Select(page => new BiliVideoPage(
                GetInt(page, "page"),
                GetLong(page, "cid"),
                GetString(page, "part"),
                GetDouble(page, "duration")))
            .ToArray();

    internal async Task<string> DownloadAudioAsync(string bvid, long cid, CancellationToken cancellationToken)
    {
        var uri = new Uri(
            $"https://api.bilibili.com/x/player/playurl?bvid={Uri.EscapeDataString(bvid)}&cid={cid}&fnval=16&fnver=0&fourk=0&qn=64&platform=pc&high_quality=1");
        using var document = await GetApiDocumentAsync(uri, cancellationToken);
        var data = GetData(document.RootElement);
        if (!data.TryGetProperty("dash", out var dash) ||
            !dash.TryGetProperty("audio", out var audioTracks) ||
            audioTracks.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("B站没有返回可用于离线识别的音频流。");

        var urls = audioTracks.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object)
            .OrderBy(item => GetDouble(item, "bandwidth") < 60000 ? double.MaxValue :
                GetDouble(item, "bandwidth"))
            .SelectMany(item =>
                GetStringArray(item, "baseUrl")
                    .Concat(GetStringArray(item, "base_url"))
                    .Concat(GetStringArray(item, "backupUrl"))
                    .Concat(GetStringArray(item, "backup_url")))
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (urls.Length == 0)
            throw new InvalidDataException("B站返回的音频流没有可用下载地址。");

        Exception? lastError = null;
        foreach (var value in urls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Uri.TryCreate(value, UriKind.Absolute, out var audioUri) ||
                audioUri.Scheme != Uri.UriSchemeHttps)
                continue;

            var destination = Path.Combine(
                Path.GetTempPath(), $"bililisten-{Guid.NewGuid():N}.m4a");
            var downloaded = false;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, audioUri);
                request.Headers.Referrer = new Uri("https://www.bilibili.com/");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
                using var response = await Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is > 150_000_000)
                    throw new InvalidDataException("B站音频流超出允许的大小。");

                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var output = new FileStream(
                    destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var buffer = new byte[81920];
                long totalBytes = 0;
                while (true)
                {
                    var read = await input.ReadAsync(buffer, cancellationToken);
                    if (read == 0)
                        break;
                    totalBytes += read;
                    if (totalBytes > 150_000_000)
                        throw new InvalidDataException("B站音频流超出允许的大小。");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
                if (totalBytes < 1024)
                    throw new InvalidDataException("B站返回的音频流为空或不完整。");
                downloaded = true;
                return destination;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
            {
                lastError = ex;
            }
            finally
            {
                if (!downloaded)
                    TryDelete(destination);
            }
        }

        throw new HttpRequestException("无法下载 B 站音频供本机识别。", lastError);
    }

    internal async Task<IReadOnlyList<TimedLyric>> GetChineseSubtitleReferenceAsync(
        string bvid, long cid, double duration, CancellationToken cancellationToken)
    {
        var uri = new Uri(
            $"https://api.bilibili.com/x/player/v2?bvid={Uri.EscapeDataString(bvid)}&cid={cid}");
        using var document = await GetApiDocumentAsync(uri, cancellationToken);
        if (!document.RootElement.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("subtitle", out var subtitle) ||
            !subtitle.TryGetProperty("subtitles", out var subtitles) ||
            subtitles.ValueKind != JsonValueKind.Array)
            return [];

        var options = subtitles.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object)
            .Select(item => new BiliSubtitleOption(
                GetString(item, "lan"),
                GetString(item, "subtitle_url")))
            .Where(item => item.Url.Length > 0 &&
                (item.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ||
                 item.Language.StartsWith("ai-zh", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(item => item.Language.StartsWith("ai-zh", StringComparison.OrdinalIgnoreCase))
            .Take(3)
            .ToArray();

        IReadOnlyList<TimedLyric> best = [];
        foreach (var option in options)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var url = option.Url.StartsWith("//", StringComparison.Ordinal)
                ? $"https:{option.Url}"
                : option.Url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var subtitleUri) ||
                subtitleUri.Scheme != Uri.UriSchemeHttps)
                continue;
            using var response = await Client.GetAsync(subtitleUri, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var body = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (body.RootElement.ValueKind != JsonValueKind.Object ||
                !body.RootElement.TryGetProperty("body", out var entries) ||
                entries.ValueKind != JsonValueKind.Array)
                continue;

            var lines = entries.EnumerateArray()
                .Where(entry => entry.ValueKind == JsonValueKind.Object)
                .Select(entry => new TimedLyric(
                    GetDouble(entry, "from"),
                    GetString(entry, "content")))
                .Where(line => line.Text.Length > 0)
                .OrderBy(line => line.Start)
                .ToArray();
            if (IsCompleteSubtitle(lines, duration) && lines.Length > best.Count)
                best = lines;
        }

        return best;
    }

    private static async Task<JsonDocument> GetApiDocumentAsync(Uri uri, CancellationToken cancellationToken)
    {
        await EnsureCookiesAsync(cancellationToken);
        var document = await SendApiRequestAsync(uri, cancellationToken);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw new JsonException("B站视频接口未返回 JSON 对象。");
        }
        if (document.RootElement.TryGetProperty("code", out var code) &&
            code.TryGetInt32(out var value) && value == -412)
        {
            document.Dispose();
            await EnsureCookiesAsync(cancellationToken, force: true);
            document = await SendApiRequestAsync(uri, cancellationToken);
        }

        if (!document.RootElement.TryGetProperty("code", out var resultCode) ||
            !resultCode.TryGetInt32(out var apiCode) || apiCode != 0)
        {
            document.Dispose();
            throw new HttpRequestException("B站视频接口返回了无效响应。");
        }
        return document;
    }

    private static async Task<JsonDocument> SendApiRequestAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Referrer = new Uri("https://www.bilibili.com/");
        using var response = await Client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private static async Task EnsureCookiesAsync(CancellationToken cancellationToken, bool force = false)
    {
        if (_cookiesInitialized && !force)
            return;

        await CookieLock.WaitAsync(cancellationToken);
        try
        {
            if (_cookiesInitialized && !force)
                return;

            using var response = await Client.GetAsync(
                "https://api.bilibili.com/x/frontend/finger/spi", cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (document.RootElement.TryGetProperty("data", out var data))
            {
                AddCookie("buvid3", GetString(data, "b_3"));
                AddCookie("buvid4", GetString(data, "b_4"));
            }
            _cookiesInitialized = true;
        }
        finally
        {
            CookieLock.Release();
        }
    }

    private static void AddCookie(string name, string value)
    {
        if (value.Length == 0)
            return;
        Cookies.Add(new Cookie(name, value, "/", ".bilibili.com")
        {
            Expires = DateTime.UtcNow.AddDays(365)
        });
    }

    private static bool IsCompleteSubtitle(IReadOnlyList<TimedLyric> lines, double duration)
    {
        var meaningful = lines
            .Where(line => line.Text.Count(char.IsLetterOrDigit) >= 2)
            .ToArray();
        if (meaningful.Length < 8)
            return false;
        if (duration <= 0)
            return true;

        var tolerance = Math.Min(35, duration * 0.2);
        if (meaningful[0].Start > tolerance || duration - meaningful[^1].Start > tolerance)
            return false;
        return meaningful.Zip(meaningful.Skip(1))
            .All(pair => pair.Second.Start - pair.First.Start <= 40);
    }

    private static JsonElement GetData(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new JsonException("B站视频信息缺少 data 对象。");
        return data;
    }

    private static string GetString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static IEnumerable<string> GetStringArray(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
            return [];
        return value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString() ?? ""],
            JsonValueKind.Array => value.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString() ?? "")
                .ToArray(),
            _ => []
        };
    }

    private static int GetInt(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.TryGetInt32(out var number)
            ? number
            : 0;

    private static long GetLong(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var value))
            return 0;

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
            return number;
        return 0;
    }

    private static double GetDouble(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.TryGetDouble(out var number)
            ? number
            : element.ValueKind == JsonValueKind.Object &&
              element.TryGetProperty(property, out value) &&
              value.ValueKind == JsonValueKind.String &&
              double.TryParse(value.GetString(), CultureInfo.InvariantCulture, out number)
                ? number
                : 0;

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler { CookieContainer = Cookies, UseCookies = true };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BiliListen-Windows/0.1");
        return client;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed record BiliSubtitleOption(string Language, string Url);
}

internal sealed record BiliVideoInfo(
    string Title,
    IReadOnlyList<BiliVideoPage> Pages)
{
    public BiliVideoPage? FindPage(int page) =>
        Pages.FirstOrDefault(item => item.Page == page) ??
        (Pages.Count >= page && page > 0 ? Pages[page - 1] : null);
}

internal sealed record BiliVideoPage(int Page, long Cid, string Part, double Duration);
