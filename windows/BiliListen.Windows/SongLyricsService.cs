using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BiliListen.Windows;

internal sealed class SongLyricsService
{
    private static readonly HttpClient Client = CreateClient();
    private readonly BiliVideoService _biliVideoService;

    internal SongLyricsService(BiliVideoService? biliVideoService = null)
    {
        _biliVideoService = biliVideoService ?? new BiliVideoService();
    }

    private static readonly Regex TimeTag = new(
        @"\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TitleSuffix = new(
        @"(?:[_\-\s]*哔哩哔哩[_\-\s]*bilibili|[_\-\s]*bilibili)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TitleSeparator = new(
        @"\s+-\s+|[—–|丨_]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex BracketContent = new(
        @"[【\[(（]([^】\])）]+)[】\])）]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex VersionSuffix = new(
        @"\s*[（(](?:live|现场|伴奏|instrumental|karaoke|cover|翻唱|remix|版|ver\.?)[^）)]*[）)]\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly string[] NoiseTags =
    [
        "4k", "8k", "1080p", "720p", "60fps", "官方", "官方版", "高清", "超清", "无损",
        "歌词", "歌词版", "动态歌词", "中字", "字幕", "修复", "完整版", "mv", "lyrics",
        "live", "现场", "伴奏", "instrumental", "karaoke", "cover", "翻唱", "remix"
    ];
    private static readonly string[] GenericArtistWords =
    [
        "合集", "歌单", "精选", "经典", "华语", "欧美", "粤语", "老歌", "热歌", "热门", "歌曲", "音乐"
    ];
    private static readonly string[][] ArtistAliases =
    [
        ["周杰伦", "Jay Chou"],
        ["邓紫棋", "G.E.M.", "GEM Tang", "Gloria Tang"],
        ["陈奕迅", "Eason Chan"],
        ["林俊杰", "JJ Lin"],
        ["蔡依林", "Jolin Tsai"],
        ["薛之谦", "Joker Xue"],
        ["张学友", "Jacky Cheung"],
        ["王菲", "Faye Wong"],
        ["张惠妹", "A-Mei"],
        ["邓丽君", "Teresa Teng"],
        ["李荣浩", "Li Ronghao"],
        ["张韶涵", "Angela Chang"],
        ["周深", "Zhou Shen"],
        ["毛不易", "Mao Buyi"],
        ["五月天", "Mayday"],
        ["许嵩", "Vae"],
        ["王力宏", "Leehom Wang", "Lee-Hom Wang", "Wang Lee-Hom", "Wang Li-Hong", "Wang Leehom", "Li-Hong Wang"],
        ["陶喆", "David Tao"],
        ["莫文蔚", "Karen Mok", "Mavis Fan"],
        ["苏打绿", "Sodagreen"]
    ];

    public async Task<LyricSearchResult> FindLyricsAsync(
        string pageTitle, double videoDuration, CancellationToken cancellationToken, string? videoUrl = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var searchToken = timeout.Token;
        var query = ParseTrackQuery(pageTitle);
        string? warning = null;
        string? matchedBvid = null;
        long matchedCid = 0;
        IReadOnlyList<TimedLyric> subtitleReference = [];
        var bvidMatch = Regex.Match(videoUrl ?? "", @"BV[0-9A-Za-z]{10}", RegexOptions.IgnoreCase);
        if (bvidMatch.Success)
        {
            using var biliTimeout = CancellationTokenSource.CreateLinkedTokenSource(searchToken);
            biliTimeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                var bvid = bvidMatch.Value;
                var pageNumber = BiliVideoService.ParsePageNumber(videoUrl!);
                var videoInfo = await _biliVideoService.GetVideoInfoAsync(bvid, biliTimeout.Token);
                var page = videoInfo.FindPage(pageNumber);
                if (page is not null)
                {
                    matchedBvid = bvid;
                    matchedCid = page.Cid;
                    query = MergeTrackQueries(
                        ParseTrackQuery(page.Part),
                        ParseTrackQuery(videoInfo.Title),
                        query);
                    if (page.Duration > 0)
                        videoDuration = page.Duration;
                    if (page.Cid > 0)
                    {
                        subtitleReference = await _biliVideoService.GetChineseSubtitleReferenceAsync(
                            bvid, page.Cid, videoDuration, biliTimeout.Token);
                    }
                }
            }
            catch (HttpRequestException)
            {
                warning = "B站视频信息或字幕参考暂不可用，已继续搜索歌词库";
            }
            catch (JsonException)
            {
                warning = "B站视频信息或字幕参考读取失败，已继续搜索歌词库";
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                warning = "B站信息或字幕参考读取超时，已继续搜索歌词库";
            }
        }

        if (query.SearchTerms.Count == 0)
            return new LyricSearchResult(
                null, [], warning, matchedBvid, matchedCid,
                HasCompleteSubtitleReference: subtitleReference.Count > 0);

        var matches = new List<LyricMatch>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var searchTerm in query.SearchTerms)
            {
                var encodedQuery = Uri.EscapeDataString(searchTerm);
                using var response = await Client.GetAsync(
                    $"https://lrclib.net/api/search?q={encodedQuery}",
                    HttpCompletionOption.ResponseHeadersRead,
                    searchToken);
                response.EnsureSuccessStatusCode();

                await using var stream = await response.Content.ReadAsStreamAsync(searchToken);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: searchToken);
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var item in document.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;

                    var candidateTitle = GetString(item, "trackName");
                    var artist = GetString(item, "artistName");
                    var syncedLyrics = GetString(item, "syncedLyrics");
                    if (string.IsNullOrWhiteSpace(candidateTitle) || string.IsNullOrWhiteSpace(syncedLyrics))
                        continue;

                    var candidateDuration = GetDouble(item, "duration");
                    var album = GetString(item, "albumName");
                    var lines = ParseLrc(syncedLyrics);
                    if (lines.Count == 0)
                        continue;
                    var score = ScoreCandidate(
                        candidateTitle, artist, candidateDuration, query, videoDuration,
                        lines, subtitleReference);
                    if (score.TitleScore == 0 || score.DurationDelta > 90)
                        continue;

                    var key = $"{Normalize(candidateTitle)}:{Normalize(artist)}:{candidateDuration}:{syncedLyrics}";
                    if (seen.Add(key))
                        matches.Add(new LyricMatch(
                            candidateTitle, artist, album, candidateDuration, score.Total, lines));
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("歌词搜索超过 25 秒，已停止本次匹配。");
        }

        var ranked = CollapseEquivalentCandidates(matches, videoDuration)
            .Take(8)
            .ToArray();
        if (ranked.Length == 0)
            return new LyricSearchResult(
                null, [], warning, matchedBvid, matchedCid,
                HasCompleteSubtitleReference: subtitleReference.Count > 0);

        var automaticMatch = ChooseAutomaticMatch(ranked, query, videoDuration);
        return automaticMatch is not null
            ? new LyricSearchResult(
                automaticMatch, ranked, warning, matchedBvid, matchedCid,
                HasCompleteSubtitleReference: subtitleReference.Count > 0)
            : new LyricSearchResult(
                null, ranked, warning, matchedBvid, matchedCid,
                HasCompleteSubtitleReference: subtitleReference.Count > 0);
    }

    internal static bool ShouldStartAutomaticTranscription(
        bool hasSubtitleTrack,
        bool hasCompleteSubtitleReference) =>
        !hasSubtitleTrack && !hasCompleteSubtitleReference;

    internal static TrackQuery MergeTrackQueries(params TrackQuery[] queries)
    {
        var variants = new List<TrackVariant>();
        var terms = new List<string>();
        foreach (var query in queries)
        {
            foreach (var variant in query.Variants)
                AddVariant(variants, variant.Title, variant.Artist);
            foreach (var term in query.SearchTerms)
                AddDistinct(terms, term);
        }

        var displayVariant = variants.FirstOrDefault(variant => variant.Artist.Length > 0) ??
            variants.FirstOrDefault();
        var displayName = displayVariant is null
            ? ""
            : string.Join(" - ", new[] { displayVariant.Title, displayVariant.Artist }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
        return new TrackQuery(variants, terms.Take(6).ToArray(), displayName);
    }

    internal static TrackQuery ParseTrackQuery(string pageTitle)
    {
        var raw = TitleSuffix.Replace(pageTitle, "").Trim();
        if (raw.Length is < 2 or > 160)
            return TrackQuery.Empty;

        var artistHints = new List<string>();
        var titleText = BracketContent.Replace(raw, match =>
        {
            var value = match.Groups[1].Value.Trim();
            if (IsLikelyArtist(value))
                artistHints.Add(value);
            return " ";
        });
        titleText = Regex.Replace(titleText, @"\s+", " ").Trim();
        var parts = TitleSeparator.Split(titleText)
            .Select(part => part.Trim())
            .Where(part => Normalize(part).Length >= 2)
            .ToArray();

        var variants = new List<TrackVariant>();
        if (parts.Length >= 2)
        {
            // Video titles use both "artist - song" and "song - artist" conventions.
            AddVariant(variants, StripVersionSuffix(parts[1]), parts[0]);
            AddVariant(variants, StripVersionSuffix(parts[0]), parts[1]);
        }
        else
        {
            var title = StripVersionSuffix(titleText);
            if (artistHints.Count > 0)
            {
                foreach (var artist in artistHints)
                    AddVariant(variants, title, artist);
            }
            else
                AddVariant(variants, title, "");
        }

        var terms = new List<string>();
        foreach (var variant in variants.Take(4))
        {
            if (variant.Artist.Length > 0)
                AddDistinct(terms, $"{variant.Artist} {variant.Title}");
            AddDistinct(terms, variant.Title);
        }
        AddDistinct(terms, raw);

        var displayName = variants.Count == 0 ? "" :
            string.Join(" - ", new[] { variants[0].Title, variants[0].Artist }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
        var searchTerms = terms
            .SelectMany(term => new[] { term, ToSimplifiedChinese(term) })
            .Distinct(StringComparer.Ordinal)
            .Take(6)
            .ToArray();
        return new TrackQuery(variants, searchTerms, displayName);
    }

    internal static CandidateScore ScoreCandidate(
        string title,
        string artist,
        double candidateDuration,
        TrackQuery query,
        double videoDuration,
        IReadOnlyList<TimedLyric>? candidateLyrics = null,
        IReadOnlyList<TimedLyric>? subtitleReference = null)
    {
        var normalizedTitle = Normalize(title);
        var normalizedArtist = Normalize(artist);
        var best = new CandidateScore(0, 0, 0, 0, 0);
        foreach (var variant in query.Variants)
        {
            var expectedTitle = Normalize(variant.Title);
            var titleScore = expectedTitle.Length == 0 ? 0 :
                normalizedTitle == expectedTitle ? 1d :
                normalizedTitle.Contains(expectedTitle, StringComparison.Ordinal) ||
                expectedTitle.Contains(normalizedTitle, StringComparison.Ordinal) ? 0.7d : 0d;
            if (titleScore == 0)
                continue;

            var artistScore = ArtistSimilarity(variant.Artist, artist);

            var delta = DurationDelta(candidateDuration, videoDuration);
            var durationScore = candidateDuration <= 0 || videoDuration <= 0 ? 0.5d :
                delta <= 5 ? 1d :
                delta <= 20 ? 1d - (delta - 5) / 15d * 0.4d :
                delta <= 45 ? 0.6d - (delta - 20) / 25d * 0.4d :
                delta <= 90 ? 0.2d - (delta - 45) / 45d * 0.2d : 0d;
            var languageBonus = candidateLyrics is null
                ? 0
                : LanguageMatchBonus(variant, candidateLyrics);
            var subtitleMatchBonus = candidateLyrics is not null &&
                subtitleReference is { Count: > 0 } &&
                HasMatchingLyricsAndTiming(subtitleReference, candidateLyrics)
                    ? 0.25
                    : 0;
            var total = 0.45 * durationScore + 0.35 * titleScore + 0.2 * artistScore +
                languageBonus + subtitleMatchBonus;
            if (total > best.Total)
                best = new CandidateScore(total, titleScore, artistScore, durationScore, delta);
        }
        return best;
    }

    private static double LanguageMatchBonus(
        TrackVariant query, IReadOnlyList<TimedLyric> candidateLyrics)
    {
        if (Normalize(query.Artist).Length > 0)
            return 0;

        var titleHasHan = query.Title.Any(character => character is >= '\u3400' and <= '\u9fff');
        var titleHasKana = query.Title.Any(IsKana);
        if (!titleHasHan || titleHasKana)
            return 0;

        var hanCount = 0;
        var kanaCount = 0;
        foreach (var character in candidateLyrics.SelectMany(line => line.Text))
        {
            if (character is >= '\u3400' and <= '\u9fff')
                hanCount++;
            else if (IsKana(character))
                kanaCount++;
        }

        if (hanCount < 3)
            return kanaCount >= 3 ? -0.05 : 0;
        return kanaCount == 0 ? 0.05 : 0;
    }

    private static bool IsKana(char character) =>
        character is >= '\u3040' and <= '\u30ff' or >= '\u31f0' and <= '\u31ff';

    internal static LyricMatch? ChooseAutomaticMatch(
        IReadOnlyList<LyricMatch> ranked, TrackQuery query, double videoDuration)
    {
        if (ranked.Count == 0)
            return null;

        return ranked[0];
    }

    internal static IReadOnlyList<LyricMatch> CollapseEquivalentCandidates(
        IEnumerable<LyricMatch> candidates, double videoDuration)
    {
        var ranked = candidates
            .OrderByDescending(match => match.Score)
            .ThenBy(match => DurationDelta(match.Duration, videoDuration))
            .ToList();
        var distinct = new List<LyricMatch>();
        foreach (var candidate in ranked)
        {
            if (distinct.Any(existing => SameRecording(existing, candidate)))
                continue;
            distinct.Add(candidate);
        }
        return distinct;
    }

    internal static double ArtistSimilarity(string expectedArtist, string candidateArtist)
    {
        var expected = NormalizeArtist(expectedArtist);
        var candidate = NormalizeArtist(candidateArtist);
        if (expected.Length == 0)
            return 0.6;
        if (candidate.Length == 0)
            return 0.4;
        if (expected == candidate)
            return 1;
        if (ShareKnownAlias(expected, candidate))
            return 1;
        if (candidate.Contains(expected, StringComparison.Ordinal) ||
            expected.Contains(candidate, StringComparison.Ordinal))
            return 0.8;
        return 0.4;
    }

    private static double DurationDelta(double candidateDuration, double videoDuration) =>
        candidateDuration > 0 && videoDuration > 0
            ? Math.Abs(candidateDuration - videoDuration)
            : 0;

    private static string StripVersionSuffix(string value) =>
        VersionSuffix.Replace(value, "").Trim();

    private static bool IsLikelyArtist(string value)
    {
        var normalized = Normalize(value);
        return normalized.Length is >= 2 and <= 24 &&
            !NoiseTags.Any(tag => normalized.Contains(Normalize(tag), StringComparison.Ordinal)) &&
            !GenericArtistWords.Any(word => value.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsNoiseOnly(string value)
    {
        var normalized = Normalize(value);
        return normalized.Length == 0 ||
            NoiseTags.Any(tag => normalized == Normalize(tag));
    }

    private static void AddDistinct(List<string> values, string value)
    {
        var normalized = Normalize(value);
        if (normalized.Length > 0 && values.All(existing => Normalize(existing) != normalized))
            values.Add(value.Trim());
    }

    private static void AddVariant(List<TrackVariant> variants, string title, string artist)
    {
        title = title.Trim();
        artist = artist.Trim();
        if (Normalize(title).Length < 2 || IsNoiseOnly(title) ||
            (artist.Length > 0 && !IsLikelyArtist(artist)))
            return;
        if (variants.All(existing =>
            Normalize(existing.Title) != Normalize(title) ||
            Normalize(existing.Artist) != Normalize(artist)))
            variants.Add(new TrackVariant(title, artist));
    }

    internal static IReadOnlyList<TimedLyric> ParseLrc(string text)
    {
        var entries = new List<(double Time, string Text)>();
        foreach (var rawLine in text.TrimStart('\uFEFF').Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var tags = TimeTag.Matches(line);
            if (tags.Count == 0)
                continue;

            var lyricText = TimeTag.Replace(line, "").Trim();
            foreach (Match tag in tags)
            {
                var minutes = int.Parse(tag.Groups[1].Value, CultureInfo.InvariantCulture);
                var seconds = int.Parse(tag.Groups[2].Value, CultureInfo.InvariantCulture);
                var fractionText = tag.Groups[3].Value;
                var fraction = fractionText.Length switch
                {
                    1 => int.Parse(fractionText, CultureInfo.InvariantCulture) / 10d,
                    2 => int.Parse(fractionText, CultureInfo.InvariantCulture) / 100d,
                    3 => int.Parse(fractionText, CultureInfo.InvariantCulture) / 1000d,
                    _ => 0d
                };
                entries.Add((minutes * 60 + seconds + fraction, lyricText));
            }
        }

        return entries
            .OrderBy(entry => entry.Time)
            .Select(entry => new TimedLyric(entry.Time, entry.Text))
            .ToArray();
    }

    internal static string Normalize(string value) =>
        string.Concat(ToSimplifiedChinese(value.Normalize(NormalizationForm.FormKC))
            .Where(char.IsLetterOrDigit)).ToLowerInvariant();

    private static bool ShareKnownAlias(string left, string right) =>
        ArtistAliases.Any(group =>
        {
            var aliases = group.Select(Normalize).ToArray();
            return aliases.Contains(left, StringComparer.Ordinal) &&
                aliases.Contains(right, StringComparer.Ordinal);
        });

    private static bool SameRecording(LyricMatch left, LyricMatch right)
    {
        var leftArtist = NormalizeRecordingArtist(left.Artist, left.Title);
        var rightArtist = NormalizeRecordingArtist(right.Artist, right.Title);
        if (NormalizeRecordingTitle(left.Title, leftArtist) !=
            NormalizeRecordingTitle(right.Title, rightArtist))
            return false;

        var closeDuration = left.Duration > 0 && right.Duration > 0 &&
            Math.Abs(left.Duration - right.Duration) <= 10;
        if (!closeDuration)
            return leftArtist == rightArtist && (left.Duration <= 0 || right.Duration <= 0);

        if (leftArtist == rightArtist || ShareKnownAlias(leftArtist, rightArtist))
            return true;
        return HasMatchingLyricsAndTiming(left.Lines, right.Lines);
    }

    private static string NormalizeRecordingArtist(string artist, string title)
    {
        var suffix = Regex.Match(artist, @"\s*[\(（]([^()（）]+)[\)）]\s*$");
        if (suffix.Success &&
            Normalize(title).Contains(Normalize(suffix.Groups[1].Value), StringComparison.Ordinal))
            artist = artist[..suffix.Index];

        return NormalizeArtist(artist);
    }

    private static string NormalizeRecordingTitle(string title, string artist)
    {
        var normalizedTitle = Normalize(title);
        return artist.Length > 0 && normalizedTitle.Length > artist.Length &&
            normalizedTitle.StartsWith(artist, StringComparison.Ordinal)
                ? normalizedTitle[artist.Length..]
                : normalizedTitle;
    }

    internal static bool HasMatchingLyricsAndTiming(
        IReadOnlyList<TimedLyric> left, IReadOnlyList<TimedLyric> right)
    {
        var a = left.Select(line => (Time: line.Start, Text: Normalize(line.Text)))
            .Where(line => line.Text.Length >= 2).ToArray();
        var b = right.Select(line => (Time: line.Start, Text: Normalize(line.Text)))
            .Where(line => line.Text.Length >= 2).ToArray();
        if (Math.Min(a.Length, b.Length) < 5)
            return false;

        var scores = new double[a.Length + 1, b.Length + 1];
        var timingCosts = new double[a.Length + 1, b.Length + 1];
        var directions = new byte[a.Length + 1, b.Length + 1];
        var leftBlockSizes = new byte[a.Length + 1, b.Length + 1];
        var rightBlockSizes = new byte[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++)
        {
            for (var j = 0; j <= b.Length; j++)
            {
                if (i == 0 && j == 0)
                    continue;

                var bestScore = double.NegativeInfinity;
                var bestTimingCost = double.PositiveInfinity;
                byte bestDirection = 0;
                byte bestLeftBlock = 0;
                byte bestRightBlock = 0;

                if (i > 0)
                    Consider(scores[i - 1, j], timingCosts[i - 1, j], 1, 0, 0);
                if (j > 0)
                    Consider(scores[i, j - 1], timingCosts[i, j - 1], 2, 0, 0);

                for (var leftCount = 1; leftCount <= 3 && leftCount <= i; leftCount++)
                {
                    var leftText = string.Concat(a
                        .Skip(i - leftCount)
                        .Take(leftCount)
                        .Select(line => line.Text));
                    for (var rightCount = 1; rightCount <= 3 && rightCount <= j; rightCount++)
                    {
                        var rightText = string.Concat(b
                            .Skip(j - rightCount)
                            .Take(rightCount)
                            .Select(line => line.Text));
                        var similarity = TextSimilarity(leftText, rightText);
                        if (similarity < 0.56)
                            continue;

                        var leftStart = a[i - leftCount].Time;
                        var rightStart = b[j - rightCount].Time;
                        var characterCoverage = similarity * Math.Min(leftText.Length, rightText.Length);
                        var timingCost = timingCosts[i - leftCount, j - rightCount] +
                            Math.Abs(leftStart - rightStart);
                        Consider(
                            scores[i - leftCount, j - rightCount] + characterCoverage,
                            timingCost,
                            3,
                            (byte)leftCount,
                            (byte)rightCount);
                    }
                }

                scores[i, j] = bestScore;
                timingCosts[i, j] = bestTimingCost;
                directions[i, j] = bestDirection;
                leftBlockSizes[i, j] = bestLeftBlock;
                rightBlockSizes[i, j] = bestRightBlock;

                void Consider(
                    double score, double timingCost, byte direction,
                    byte leftBlock, byte rightBlock)
                {
                    if (score > bestScore + 0.000001 ||
                        (Math.Abs(score - bestScore) <= 0.000001 && timingCost < bestTimingCost))
                    {
                        bestScore = score;
                        bestTimingCost = timingCost;
                        bestDirection = direction;
                        bestLeftBlock = leftBlock;
                        bestRightBlock = rightBlock;
                    }
                }
            }
        }

        var aligned = new List<(double LeftTime, double RightTime, int LeftCount, int RightCount)>();
        var row = a.Length;
        var column = b.Length;
        while (row > 0 || column > 0)
        {
            switch (directions[row, column])
            {
                case 3:
                    var leftCount = leftBlockSizes[row, column];
                    var rightCount = rightBlockSizes[row, column];
                    aligned.Add((
                        a[row - leftCount].Time,
                        b[column - rightCount].Time,
                        leftCount,
                        rightCount));
                    row -= leftCount;
                    column -= rightCount;
                    break;
                case 1:
                    row--;
                    break;
                case 2:
                    column--;
                    break;
                default:
                    return false;
            }
        }

        var leftLineCoverage = aligned.Sum(pair => pair.LeftCount) / (double)a.Length;
        var rightLineCoverage = aligned.Sum(pair => pair.RightCount) / (double)b.Length;
        if (Math.Min(leftLineCoverage, rightLineCoverage) < 0.65 ||
            scores[a.Length, b.Length] /
                Math.Max(a.Sum(line => line.Text.Length), b.Sum(line => line.Text.Length)) < 0.70)
            return false;

        var offsets = aligned.Select(pair => pair.RightTime - pair.LeftTime).Order().ToArray();
        var medianOffset = Median(offsets);
        if (Math.Abs(medianOffset) > 20)
            return false;

        var closeTimings = offsets.Count(offset => Math.Abs(offset - medianOffset) <= 8);
        return closeTimings >= Math.Ceiling(aligned.Count * 0.65);
    }

    private static string NormalizeArtist(string value)
    {
        var parts = value.Split(',', 2, StringSplitOptions.TrimEntries);
        return parts.Length == 2
            ? Normalize(parts[1] + parts[0])
            : Normalize(value);
    }

    private static double TextSimilarity(string left, string right)
    {
        if (left == right)
            return 1;
        if (left.Length == 0 || right.Length == 0)
            return 0;

        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var j = 0; j <= right.Length; j++)
            previous[j] = j;

        for (var i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= right.Length; j++)
            {
                var substitution = left[i - 1] == right[j - 1] ? 0 : 1;
                current[j] = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + substitution);
            }
            (previous, current) = (current, previous);
        }

        return 1d - (double)previous[right.Length] / Math.Max(left.Length, right.Length);
    }

    private static double Median(IReadOnlyList<double> sortedValues) =>
        sortedValues.Count % 2 == 0
            ? (sortedValues[sortedValues.Count / 2 - 1] + sortedValues[sortedValues.Count / 2]) / 2
            : sortedValues[sortedValues.Count / 2];

    private static string ToSimplifiedChinese(string value) => MapChinese(value, 0x02000000, "zh-CN");

    private static string MapChinese(string value, uint flags, string localeName)
    {
        if (!OperatingSystem.IsWindows() || value.Length == 0)
            return value;

        var destination = new StringBuilder(value.Length * 2);
        var length = LCMapStringEx(
            localeName, flags, value, value.Length, destination, destination.Capacity,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        return length > 0 ? destination.ToString(0, length) : value;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int LCMapStringEx(
        string localeName,
        uint mapFlags,
        string source,
        int sourceLength,
        StringBuilder destination,
        int destinationLength,
        IntPtr versionInformation,
        IntPtr reserved,
        IntPtr sortHandle);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BiliListen-Windows/0.1");
        return client;
    }

    private static string GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static double GetDouble(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetDouble(out var number)
            ? number
            : 0;
}

internal sealed record TimedLyric(double Start, string Text);
internal sealed record TrackQuery(
    IReadOnlyList<TrackVariant> Variants,
    IReadOnlyList<string> SearchTerms,
    string DisplayName)
{
    public static TrackQuery Empty { get; } = new([], [], "");
}

internal sealed record TrackVariant(string Title, string Artist);

internal sealed record CandidateScore(
    double Total, double TitleScore, double ArtistScore, double DurationScore, double DurationDelta);

internal sealed record LyricMatch(
    string Title,
    string Artist,
    string Album,
    double Duration,
    double Score,
    IReadOnlyList<TimedLyric> Lines,
    string Source = "LRCLIB")
{
    public string DisplayName =>
        string.Join(" - ", new[] { Title, Artist }.Where(value => !string.IsNullOrWhiteSpace(value))) +
        (string.IsNullOrWhiteSpace(Album) ? "" : $"  ({Album})") +
        (Duration <= 0 ? "" : $"  [{TimeSpan.FromSeconds(Duration):m\\:ss}]");
}

internal sealed record LyricSearchResult(
    LyricMatch? AutomaticMatch,
    IReadOnlyList<LyricMatch> Candidates,
    string? Warning = null,
    string? Bvid = null,
    long Cid = 0,
    bool HasCompleteSubtitleReference = false)
{
    public static LyricSearchResult Empty { get; } = new(null, []);
}
