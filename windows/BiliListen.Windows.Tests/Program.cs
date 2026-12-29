using BiliListen.Windows;

var prioritizedChunks = TranscriptionChunkPlanner.Create(650, 270);
Require(prioritizedChunks[0] == new TranscriptionChunk(2, 200, 300),
    "offline recognition should start with the chunk containing the current playback position");
Require(prioritizedChunks[1] == new TranscriptionChunk(3, 300, 400),
    "offline recognition should continue with the nearest upcoming chunk");
Require(prioritizedChunks.Count == 7 && prioritizedChunks.Any(chunk => chunk.End == 650),
    "chunk planning should cover the full duration, including a short final chunk");

var lyrics = SongLyricsService.ParseLrc(
    "\uFEFF[00:01.2][00:03.45]第一行\r\n[00:04:000]第二行\r\n[ar:歌手]");

Require(lyrics.Count == 3, "multiple timestamps should create individual timed entries");
Require(lyrics[0] == new TimedLyric(1.2, "第一行"), "one-digit fractions should be tenths");
Require(lyrics[1] == new TimedLyric(3.45, "第一行"), "two-digit fractions should be hundredths");
Require(lyrics[2] == new TimedLyric(4, "第二行"), "metadata should be ignored and three-digit fractions supported");
Require(BiliVideoService.ParsePageNumber(
        "https://www.bilibili.com/video/BV1BDk2YCEHF/?spm_id_from=333.1391.0.0&p=64") == 64,
    "the selected Bilibili page number should be extracted from the video URL");
Require(BiliVideoService.ParsePageNumber("https://www.bilibili.com/video/BV1BDk2YCEHF/") == 1,
    "videos without a page query should default to page one");
var videoInfoPages = new BiliVideoInfo("合集", [
    new BiliVideoPage(1, 100, "第一首", 200),
    new BiliVideoPage(64, 6400, "泡沫 - 邓紫棋", 258)
]);
Require(videoInfoPages.FindPage(64)?.Part == "泡沫 - 邓紫棋" &&
        videoInfoPages.FindPage(64)?.Duration == 258,
    "metadata lookup should use the current multipart title and duration");
Require(videoInfoPages.FindPage(65) is null,
    "metadata lookup should not silently substitute the first page when a requested page is missing");
using (var pageListJson = System.Text.Json.JsonDocument.Parse(
           """{"code":0,"data":[{"page":1,"cid":12345,"part":"第一P","duration":200}]}"""))
{
    var parsedPages = BiliVideoService.ParsePageListResponse(pageListJson.RootElement);
    Require(parsedPages.Count == 1 && parsedPages[0].Cid == 12345 &&
            parsedPages[0].Part == "第一P",
        "the player pagelist API response should provide the CID when view metadata omits pages");
}
using (var largePageListJson = System.Text.Json.JsonDocument.Parse(
           """{"code":0,"data":[{"page":1,"cid":3000000000,"part":"大CID单P","duration":200}]}"""))
{
    var parsedPages = BiliVideoService.ParsePageListResponse(largePageListJson.RootElement);
    Require(parsedPages.Count == 1 && parsedPages[0].Cid == 3_000_000_000L,
        "player pagelist CIDs larger than Int32 must be preserved");
}
using (var singleVideoJson = System.Text.Json.JsonDocument.Parse(
           """{"cid":67890,"title":"单P歌曲视频","duration":215}"""))
{
    var parsedPages = BiliVideoService.ParseVideoPages(singleVideoJson.RootElement);
    Require(parsedPages.Length == 1 && parsedPages[0].Page == 1 &&
            parsedPages[0].Cid == 67890 && parsedPages[0].Part == "单P歌曲视频" &&
            parsedPages[0].Duration == 215,
        "single-part video metadata should use the top-level CID when there is no pages array");
}
using (var largeCidJson = System.Text.Json.JsonDocument.Parse(
           """{"cid":3000000000,"title":"CID超过Int32的视频","duration":215}"""))
{
    var parsedPages = BiliVideoService.ParseVideoPages(largeCidJson.RootElement);
    Require(parsedPages.Length == 1 && parsedPages[0].Cid == 3_000_000_000L,
        "single-part CIDs larger than Int32 must not be discarded");
}
using (var stringCidJson = System.Text.Json.JsonDocument.Parse(
           """{"cid":"3000000000","title":"字符串CID视频","duration":215}"""))
{
    var parsedPages = BiliVideoService.ParseVideoPages(stringCidJson.RootElement);
    Require(parsedPages.Length == 1 && parsedPages[0].Cid == 3_000_000_000L,
        "single-part CID values returned as strings should be parsed without truncation");
}
Require(SongLyricsService.Normalize("周杰伦 - 晴天") == SongLyricsService.Normalize("周杰伦晴天"),
    "title normalization should ignore separators");
Require(!SongLyricsService.ShouldStartAutomaticTranscription(
            hasSubtitleTrack: true, hasCompleteSubtitleReference: false) &&
        !SongLyricsService.ShouldStartAutomaticTranscription(
            hasSubtitleTrack: false, hasCompleteSubtitleReference: true) &&
        SongLyricsService.ShouldStartAutomaticTranscription(
            hasSubtitleTrack: false, hasCompleteSubtitleReference: false),
    "automatic Whisper fallback should run only when no Bilibili subtitle source is available");

var bracketedTitle = SongLyricsService.ParseTrackQuery("【周杰伦】晴天_哔哩哔哩_bilibili");
Require(bracketedTitle.Variants.Any(variant =>
        variant.Title == "晴天" && variant.Artist == "周杰伦"),
    "bracketed artist hints should pair with the song title");
Require(bracketedTitle.DisplayName == "晴天 - 周杰伦",
    "song and artist should be available for display before lyric matching completes");

var separatedTitle = SongLyricsService.ParseTrackQuery("周杰伦 - 晴天");
Require(separatedTitle.Variants.Any(variant =>
        variant.Title == "晴天" && variant.Artist == "周杰伦"),
    "artist-title video naming should be parsed");
Require(separatedTitle.Variants.Any(variant =>
        variant.Title == "周杰伦" && variant.Artist == "晴天"),
    "title-artist video naming should remain a candidate interpretation");

var ambiguousQuery = SongLyricsService.ParseTrackQuery("晴天");
var ambiguousCandidates = new[]
{
    new LyricMatch("晴天", "歌手甲", "", 240, 0.875, []),
    new LyricMatch("晴天", "歌手乙", "", 240, 0.875, [])
};
Require(SongLyricsService.ChooseAutomaticMatch(ambiguousCandidates, ambiguousQuery, 240) ==
        ambiguousCandidates[0],
    "ambiguous candidates should default to the highest-ranked match instead of requiring a choice");
var courageCandidates = new[]
{
    new LyricMatch("勇气", "梁静茹 (勇气)", "", 239, 0.9, []),
    new LyricMatch("勇气", "椅子 (勇气)", "", 241, 0.89, []),
    new LyricMatch("梁静茹 - 勇气", "梁静茹 (勇气)", "", 239, 0.88, []),
    new LyricMatch("勇气 (2018春晚纯演唱歌曲)", "派伟俊", "", 240, 0.87, []),
    new LyricMatch("勇气", "梁静茹 (勇气)", "", 256, 0.86, []),
    new LyricMatch("勇气", "Ariel Tsai", "", 261, 0.85, []),
    new LyricMatch("勇气", "椅子 (勇气)", "", 197, 0.84, [])
};
var distinctCourageCandidates =
    SongLyricsService.CollapseEquivalentCandidates(courageCandidates, 239);
Require(distinctCourageCandidates.Count == 6 &&
        ReferenceEquals(distinctCourageCandidates[0], courageCandidates[0]),
    "the two Liang Jingru title variants at 3:59 should collapse while other versions remain available");
var duplicateLyricRecords = new[]
{
    new LyricMatch("晴天", "Jay Chou", "Album A", 240, 0.9, [new TimedLyric(1, "line one")]),
    new LyricMatch("晴天", "周杰伦", "Album B", 242, 0.89, [new TimedLyric(1, "line 1")]),
    new LyricMatch("晴天", "歌手乙", "Album C", 240, 0.88, [new TimedLyric(1, "line two")])
};
var distinctLyricCandidates = SongLyricsService.CollapseEquivalentCandidates(duplicateLyricRecords, 240);
Require(distinctLyricCandidates.Count == 2,
    "different lyric records for the same recording and known artist aliases should collapse to one candidate");
Require(distinctLyricCandidates[0] == duplicateLyricRecords[0],
    "the highest-ranked lyric record should represent the collapsed recording");
var wangLeehomRecords = new[]
{
    new LyricMatch("我们的歌", "Lee-Hom Wang", "大马 Music Man 纪念精选辑", 247, 0.92, []),
    new LyricMatch("我们的歌", "Wang Lee-Hom", "改变自己", 246, 0.92, []),
    new LyricMatch("我们的歌", "Wang Li-Hong", "大马Music Man 纪念精选辑", 248, 0.92, []),
    new LyricMatch("我们的歌", "Wang Li-Hong", "改变自己", 246, 0.92, []),
    new LyricMatch("我们的歌", "王一只", "我们的歌", 193, 0.47, [])
};
var wangLeehomCandidates = SongLyricsService.CollapseEquivalentCandidates(wangLeehomRecords, 246);
Require(wangLeehomCandidates.Count == 2,
    "Lee-Hom Wang romanization variants should collapse while a different singer remains selectable");
Require(SongLyricsService.ChooseAutomaticMatch(
        wangLeehomCandidates, SongLyricsService.ParseTrackQuery("我们的歌"), 246) == wangLeehomCandidates[0],
    "a clear duration match should automatically choose the matching recording in the example");

var artistQuery = SongLyricsService.ParseTrackQuery("【歌手甲】晴天");
var rightArtistScore = SongLyricsService.ScoreCandidate("晴天", "歌手甲", 240, artistQuery, 240);
var wrongArtistScore = SongLyricsService.ScoreCandidate("晴天", "歌手乙", 240, artistQuery, 240);
Require(rightArtistScore.Total > wrongArtistScore.Total,
    "artist evidence should rank the matching performer ahead of a same-title candidate");
var rightArtist = new LyricMatch("晴天", "歌手甲", "", 240, rightArtistScore.Total, []);
var wrongArtist = new LyricMatch("晴天", "歌手乙", "", 240, wrongArtistScore.Total, []);
Require(SongLyricsService.ChooseAutomaticMatch(
        [rightArtist, wrongArtist], artistQuery, 240) == rightArtist,
    "a clearly identified artist should allow a confident automatic match");
var titleOnlyQuery = SongLyricsService.ParseTrackQuery("晴天");
var closeDurationMatch = new LyricMatch("晴天", "歌手甲", "", 240, 0.92, []);
var distantDurationMatch = new LyricMatch("晴天", "歌手乙", "", 280, 0.596, []);
Require(SongLyricsService.ChooseAutomaticMatch(
        [closeDurationMatch, distantDurationMatch], titleOnlyQuery, 240) == closeDurationMatch,
    "a clearly closer duration should automatically resolve same-title candidates without artist hints");
var metadataEnrichedBubbleQuery = SongLyricsService.MergeTrackQueries(
    SongLyricsService.ParseTrackQuery("泡沫 - 邓紫棋"),
    SongLyricsService.ParseTrackQuery("泡沫"));
var gemBubbleScore = SongLyricsService.ScoreCandidate(
    "泡沫", "G.E.M. 邓紫棋（泡沫）", 259, metadataEnrichedBubbleQuery, 258);
var japaneseBubbleScore = SongLyricsService.ScoreCandidate(
    "泡沫", "Batsu（泡沫）", 257, metadataEnrichedBubbleQuery, 258);
Require(gemBubbleScore.Total > japaneseBubbleScore.Total,
    "a Bilibili page-part title with artist metadata should outrank an equally close same-title Japanese track");
var titleOnlyBubbleQuery = SongLyricsService.ParseTrackQuery("泡沫");
var chineseBubbleLyrics = new[]
{
    new TimedLyric(0, "中文歌词样本一"),
    new TimedLyric(30, "中文歌词样本二"),
    new TimedLyric(60, "中文歌词样本三")
};
var japaneseBubbleLyrics = new[]
{
    new TimedLyric(0, "日本語の歌詞サンプル"),
    new TimedLyric(30, "泡沫の夢を見て"),
    new TimedLyric(60, "歌詞の仮サンプル")
};
var chineseLyricScore = SongLyricsService.ScoreCandidate(
    "泡沫", "未知歌手甲", 258, titleOnlyBubbleQuery, 258, chineseBubbleLyrics);
var japaneseLyricScore = SongLyricsService.ScoreCandidate(
    "泡沫", "未知歌手乙", 258, titleOnlyBubbleQuery, 258, japaneseBubbleLyrics);
Require(chineseLyricScore.Total > japaneseLyricScore.Total,
    "when title and duration are ambiguous, lyric script should weakly prefer Chinese lyrics for a Chinese title");
var subtitleReference = Enumerable.Range(0, 8)
    .Select(index => new TimedLyric(index * 20, $"reference line {index}"))
    .ToArray();
var subtitleAlignedLyrics = subtitleReference
    .Select(line => new TimedLyric(line.Start + 2, line.Text))
    .ToArray();
var unrelatedLyrics = Enumerable.Range(0, 8)
    .Select(index => new TimedLyric(index * 20, $"unrelated words {index}"))
    .ToArray();
var subtitleVerifiedScore = SongLyricsService.ScoreCandidate(
    "泡沫", "歌手甲", 258, titleOnlyBubbleQuery, 258, subtitleAlignedLyrics, subtitleReference);
var subtitleRejectedScore = SongLyricsService.ScoreCandidate(
    "泡沫", "歌手乙", 258, titleOnlyBubbleQuery, 258, unrelatedLyrics, subtitleReference);
Require(subtitleVerifiedScore.Total > subtitleRejectedScore.Total,
    "matching Bilibili caption content should boost the corresponding synced lyric candidate without replacing it");
var suffixStrippedQuery = SongLyricsService.ParseTrackQuery("词不达意_哔哩哔哩_bilibili");
Require(suffixStrippedQuery.SearchTerms.Contains("词不达意", StringComparer.Ordinal),
    "Bilibili title suffixes should be stripped before searching LRCLIB");
Require(SongLyricsService.ArtistSimilarity("周杰伦", "Jay Chou") == 1,
    "known Chinese and English artist names should be treated as aliases");
Require(SongLyricsService.ArtistSimilarity("Jay Chou", "Chou, Jay") == 1,
    "comma-reversed artist names should normalize to the same name");
Require(SongLyricsService.ArtistSimilarity("王力宏", "Wang Li-Hong") == 1,
    "alternate romanizations of Wang Leehom should match the Chinese name");
var commonTimedLyrics = Enumerable.Range(0, 8)
    .Select(index => new TimedLyric(index * 20, $"lyric line {index}"))
    .ToArray();
var genericRomanizationRecords = new[]
{
    new LyricMatch("我们的歌", "Unknown Romanization A", "Album One", 247, 0.92, commonTimedLyrics),
    new LyricMatch("我们的歌", "Unknown Romanization B", "Album Two", 246, 0.91,
        commonTimedLyrics.Select((line, index) =>
            new TimedLyric(line.Start + 3, index % 2 == 0
                ? line.Text.Replace("line", "lines", StringComparison.Ordinal)
                : $"{line.Text}!")).ToArray()),
    new LyricMatch("我们的歌", "Different Singer", "Cover", 247, 0.90,
        Enumerable.Range(0, 8).Select(index => new TimedLyric(index * 20, $"different lyric {index}")).ToArray())
};
Require(SongLyricsService.CollapseEquivalentCandidates(genericRomanizationRecords, 246).Count == 2,
    "fuzzy lyric alignment should collapse romanization variants with shifted timestamps but preserve a different cover");
var splitLineLyrics = SongLyricsService.ParseLrc(
    "[00:20.00]兰亭临帖 行书如行云流水\n" +
    "[00:26.00]月下门推 心细如你脚步碎\n" +
    "[00:33.00]忙不迭 千年碑易拓\n" +
    "[00:36.00]却难拓你的美\n" +
    "[00:40.00]真迹绝 真心能给谁\n" +
    "[00:46.00]牧笛横吹 黄酒小菜有几碟\n" +
    "[00:52.00]夕阳余晖 如你的羞怯似醉\n" +
    "[00:59.00]摹本易写\n" +
    "[01:01.00]而墨香不褪 与你都留余味\n" +
    "[01:07.00]一杆朱砂 到底结了谁\n" +
    "[01:12.00]无花风月 我题序等你回\n" +
    "[01:18.00]悬笔一绝 那岸边浪千叠\n" +
    "[01:24.00]情字何解 怎落笔都不对\n" +
    "[01:30.00]而我独缺 你一生的了解\n" +
    "[01:38.00]无花风月 我题序等你回\n" +
    "[01:45.00]悬笔一绝 那岸边浪千叠\n" +
    "[01:48.00]情字何解 怎落笔都不对\n" +
    "[01:52.00]而我独缺 你一生了解\n" +
    "[02:08.00]弹指岁月 倾城顷刻间湮灭\n" +
    "[02:14.00]情诗半解 回眸一笑你婉约\n" +
    "[02:20.00]恨了没\n" +
    "[02:22.00]你摇铜镜叹 谁让你蹙秀眉");
var mergedLineLyrics = SongLyricsService.ParseLrc(
    "[00:20.20]兰亭临帖 行书如行云流水\n" +
    "[00:26.20]月下门推 心细如你脚步碎\n" +
    "[00:33.20]忙不迭 千年碑易拓却难拓你的美\n" +
    "[00:40.20]真迹绝 真心能给谁\n" +
    "[00:46.20]牧笛横吹 黄酒小菜有几碟\n" +
    "[00:52.20]夕阳余晖 如你的羞怯似醉\n" +
    "[00:59.20]摹本易写而墨香不褪与你都留余味\n" +
    "[01:07.20]一杆朱砂 到底结了谁\n" +
    "[01:12.20]无关风月 我题序等你回\n" +
    "[01:18.20]悬笔一绝 那岸边浪千叠\n" +
    "[01:24.20]情字何解 怎落笔都不对\n" +
    "[01:30.20]而我独缺 你一生的了解\n" +
    "[01:38.20]无关风月 我题序等你回\n" +
    "[01:45.20]悬笔一绝 那岸边浪千叠\n" +
    "[01:48.20]情字何解 怎落笔都不对\n" +
    "[01:52.20]而我独缺 你一生了解\n" +
    "[01:56.20]无关风月 我题序等你回\n" +
    "[01:59.20]悬笔一绝 那岸边浪千叠\n" +
    "[02:02.20]情字何解 怎落笔都不对\n" +
    "[02:05.20]而我独缺 你一生了解\n" +
    "[02:08.20]弹指岁月 倾城顷刻间湮灭\n" +
    "[02:14.20]情诗半解 回眸一笑你婉约\n" +
    "[02:20.20]恨了没\n" +
    "[02:22.20]你摇铜镜叹 谁让你蹙秀眉");
Require(SongLyricsService.HasMatchingLyricsAndTiming(splitLineLyrics, mergedLineLyrics),
    "lyrics with split or merged lines and an extra repeated chorus should align by content and timing");
if (OperatingSystem.IsWindows())
{
    Require(SongLyricsService.Normalize("周傑倫") == SongLyricsService.Normalize("周杰伦"),
        "traditional and simplified Chinese should normalize consistently on Windows");
    Require(SongLyricsService.ParseTrackQuery("周傑倫 - 晴天").SearchTerms
            .Contains("周杰伦 晴天", StringComparer.Ordinal),
        "Windows search should include simplified query variants for traditional Chinese titles");
    var traditionalLyrics = new[]
    {
        "風在吹", "雨落在窗前", "我還記得那一天", "你說過的誓言", "街燈慢慢熄滅", "夢回到從前"
    };
    var simplifiedLyrics = new[]
    {
        "风在吹", "雨落在窗前", "我还记得那一天", "你说过的誓言", "街灯慢慢熄灭", "梦回到从前"
    };
    for (var index = 0; index < traditionalLyrics.Length; index++)
    {
        Require(SongLyricsService.Normalize(traditionalLyrics[index]) ==
                SongLyricsService.Normalize(simplifiedLyrics[index]),
            $"traditional and simplified lyric line {index} should normalize identically");
    }
    var scriptVariantCandidates = new[]
    {
        new LyricMatch("我们的歌", "Artist A", "", 247, 0.9,
            traditionalLyrics.Select((text, index) => new TimedLyric(index * 30, text)).ToArray()),
        new LyricMatch("我们的歌", "Artist B", "", 246, 0.9,
            simplifiedLyrics.Select((text, index) => new TimedLyric(index * 30 + 1, text)).ToArray())
    };
    Require(SongLyricsService.HasMatchingLyricsAndTiming(
            scriptVariantCandidates[0].Lines, scriptVariantCandidates[1].Lines),
        "traditional and simplified lyrics with a one-second offset should align");
    Require(SongLyricsService.CollapseEquivalentCandidates(scriptVariantCandidates, 246).Count == 1,
        "traditional and simplified lyric text should identify the same recording without Bilibili captions");
    var actualLantingRecords = new[]
    {
        new LyricMatch("兰亭序", "周杰伦", "魔杰座", 253.96, 0.9,
            SongLyricsService.ParseLrc(
                "[00:26.41]兰亭临帖 行书如行云流水\n" +
                "[00:32.50]月下门推 心细如你脚步碎\n" +
                "[00:39.06]忙不迭 千年碑易拓\n" +
                "[00:42.77]却难拓你的美\n" +
                "[00:46.33]真迹绝 真心能给谁\n" +
                "[00:51.57]牧笛横吹 黄酒小菜有几碟\n" +
                "[00:57.81]夕阳余晖 如你的羞怯似醉\n" +
                "[01:04.26]摹本易写\n" +
                "[01:06.09]而墨香不褪 与你都留余味\n" +
                "[01:11.50]一杆朱砂 到底结了谁\n" +
                "[01:16.77]无花风月 我题序等你回\n" +
                "[01:23.59]悬笔一绝 那岸边浪千叠\n" +
                "[01:29.31]情字何解 怎落笔都不对\n" +
                "[01:35.76]而我独缺 你一生的了解\n" +
                "[01:43.71]无花风月 我题序等你回\n" +
                "[01:46.59]悬笔一绝 那岸边浪千叠\n" +
                "[01:49.75]情字何解 怎落笔都不对\n" +
                "[01:53.28]而我独缺 你一生了解\n" +
                "[02:08.24]弹指岁月 倾城顷刻间湮灭\n" +
                "[02:13.70]情诗半解 回眸一笑你婉约\n" +
                "[02:20.18]恨了没\n" +
                "[02:21.83]你摇铜镜叹 谁让你蹙秀眉\n" +
                "[02:27.74]而生回忆 徒留胭脂味\n" +
                "[02:32.82]人燕南飞 转身一别你噙泪\n" +
                "[02:39.03]菊已八月 收揽回忆怎么睡\n" +
                "[02:45.47]又怎么会\n" +
                "[02:47.30]心事密缝 绣花鞋针针怨怼\n" +
                "[02:52.82]若花怨蝶 你会怨着谁\n" +
                "[02:58.08]无花风月 我题序等你回\n" +
                "[03:04.11]悬笔一绝 那岸边浪千叠\n" +
                "[03:10.40]情字何解 怎落笔都不对\n" +
                "[03:16.80]而我独缺 你一生的了解\n" +
                "[03:23.87]无花风月 我题序等你回\n" +
                "[03:30.79]手书无愧 无惧人间是非\n" +
                "[03:37.12]雨的娇艳 又潇潇了几夜\n" +
                "[03:43.71]我等着泪 来提醒你爱谁")),
        new LyricMatch("兰亭序", "Chou, Jay", "魔杰座", 254, 0.89,
            SongLyricsService.ParseLrc(
                "[00:26.25]蘭亭臨帖 行書如行雲流水\n" +
                "[00:32.55]月下門推 心細如妳腳步碎\n" +
                "[00:39.10]忙不迭 千年碑易拓卻難拓妳的美\n" +
                "[00:46.39]真跡絕 真心能給誰?\n" +
                "[00:51.52]牧笛橫吹 黃酒小菜又幾碟\n" +
                "[00:57.78]夕陽餘暉 如妳的羞怯似醉\n" +
                "[01:04.25]摹本易寫 而墨香不退與妳共留餘味\n" +
                "[01:11.52]一行硃砂 到底圈了誰?\n" +
                "[01:16.71]無關風月 我題序等妳回\n" +
                "[01:23.02]懸筆一絕 那岸邊浪千疊\n" +
                "[01:29.49]情字何解 怎落筆都不對\n" +
                "[01:35.67]而我獨缺 妳一生的了解\n" +
                "[01:43.65]無關風月 我題序等妳回\n" +
                "[01:46.64]懸筆一絕 那岸邊浪千疊\n" +
                "[01:49.91]情字何解 怎落筆都不對\n" +
                "[01:52.95]而我獨缺 妳一生的了解\n" +
                "[01:56.20]無關風月 我題序等妳回\n" +
                "[01:59.30]懸筆一絕 那岸邊浪千疊\n" +
                "[02:02.45]情字何解 怎落筆都不對\n" +
                "[02:05.64]獨缺 妳一生了解\n" +
                "[02:07.45]彈指歲月 傾城頃刻間湮滅\n" +
                "[02:13.57]青石板街 回眸一笑妳婉約\n" +
                "[02:20.17]恨了沒 妳搖頭輕嘆誰讓妳蹙著眉\n" +
                "[02:27.34]而深閨 徒留胭脂味\n" +
                "[02:32.67]人雁南飛 轉身一瞥妳噙淚\n" +
                "[02:38.87]掬一把月 手攬回憶怎麼睡\n" +
                "[02:45.08]又怎麼會 心事密縫繡花鞋針針怨懟\n" +
                "[02:52.63]若花怨蝶 你會怨著誰?\n" +
                "[02:57.93]無關風月 我題序等妳回\n" +
                "[03:04.18]懸筆一絕 那岸邊浪千疊\n" +
                "[03:10.36]情字何解 怎落筆都不對\n" +
                "[03:16.72]而我獨缺 妳一生的了解\n" +
                "[03:23.47]無關風月 我題序等妳回\n" +
                "[03:31.02]手書無愧 無懼人間是非\n" +
                "[03:37.26]雨打蕉葉 又瀟瀟了幾夜\n" +
                "[03:43.40]我等春雷 來提醒妳愛誰"))
    };
    Require(SongLyricsService.HasMatchingLyricsAndTiming(
            actualLantingRecords[0].Lines, actualLantingRecords[1].Lines),
        "the LRCLIB simplified and traditional Lanting Xu lyric records should align");
    Require(SongLyricsService.CollapseEquivalentCandidates(actualLantingRecords, 254).Count == 1,
        "the LRCLIB 周杰伦 and Chou, Jay records should collapse into one candidate");
}

Console.WriteLine("Song lyric parser checks passed.");

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
