using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;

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
        var pages = data.TryGetProperty("pages", out var pagesElement) &&
            pagesElement.ValueKind == JsonValueKind.Array
                ? pagesElement.EnumerateArray().Select(page => new BiliVideoPage(
                    GetInt(page, "page"),
                    GetInt(page, "cid"),
                    GetString(page, "part"),
                    GetDouble(page, "duration"))).ToArray()
                : [];
        return new BiliVideoInfo(
            GetString(data, "title"),
            GetString(data.TryGetProperty("owner", out var owner) ? owner : default, "name"),
            GetString(data, "desc"),
            pages);
    }

    internal async Task<IReadOnlyList<TimedLyric>> GetChineseSubtitleAsync(
        string bvid, int cid, double duration, CancellationToken cancellationToken)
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

    private static int GetInt(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.TryGetInt32(out var number)
            ? number
            : 0;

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

    private sealed record BiliSubtitleOption(string Language, string Url);
}

internal sealed record BiliVideoInfo(
    string Title,
    string Owner,
    string Description,
    IReadOnlyList<BiliVideoPage> Pages)
{
    public BiliVideoPage? FindPage(int page) =>
        Pages.FirstOrDefault(item => item.Page == page) ??
        (Pages.Count >= page && page > 0 ? Pages[page - 1] : Pages.FirstOrDefault());
}

internal sealed record BiliVideoPage(int Page, int Cid, string Part, double Duration);
