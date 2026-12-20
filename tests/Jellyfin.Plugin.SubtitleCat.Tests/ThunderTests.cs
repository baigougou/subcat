using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.SubtitleCat.Configuration;
using Jellyfin.Plugin.SubtitleCat.Providers;
using Jellyfin.Plugin.SubtitleCat.Util;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.SubtitleCat.Tests
{
    public class ThunderTests
    {
        [Fact]
        public void XunleiCidCalculator_SmallFile_MatchesFullSha1()
        {
            var data = Encoding.UTF8.GetBytes("small video test payload");
            using var ms = new MemoryStream(data);

            var expected = Convert.ToHexString(SHA1.HashData(data));
            Assert.Equal(expected, XunleiCidCalculator.Calculate(ms));
        }

        [Fact]
        public void XunleiCidCalculator_LargeFile_HashesThree20KbSlices()
        {
            var totalSize = 300_000;
            var data = new byte[totalSize];
            for (var i = 0; i < totalSize; i++)
            {
                data[i] = (byte)((i * 31 + 7) & 0xFF);
            }

            var expectedSlice = new byte[XunleiCidCalculator.SmallFileThreshold];
            Buffer.BlockCopy(data, 0, expectedSlice, 0, XunleiCidCalculator.BlockSize);
            Buffer.BlockCopy(data, totalSize / 3, expectedSlice, XunleiCidCalculator.BlockSize, XunleiCidCalculator.BlockSize);
            Buffer.BlockCopy(data, totalSize - XunleiCidCalculator.BlockSize, expectedSlice, XunleiCidCalculator.BlockSize * 2, XunleiCidCalculator.BlockSize);
            var expected = Convert.ToHexString(SHA1.HashData(expectedSlice));

            using var ms = new MemoryStream(data);
            Assert.Equal(expected, XunleiCidCalculator.Calculate(ms));
        }

        [Fact]
        public void ThunderClient_ParseResponseJson_ParsesSupportedFormatsAndSkipsArchives()
        {
            const string json = """
                {
                  "code": 0,
                  "result": "ok",
                  "data": [
                    {
                      "url": "https://subtitle.v.geilijiasu.com/9F/D6/test1.srt",
                      "ext": "srt",
                      "name": "ABW-108.chs.srt",
                      "duration": 6920520,
                      "languages": ["简体"],
                      "score": 8.5,
                      "fingerprintf_score": 95,
                      "extra_name": "（网友上传）"
                    },
                    {
                      "url": "https://subtitle.v.geilijiasu.com/9F/D6/test2.zip",
                      "ext": "zip",
                      "name": "ABW-108.zip",
                      "languages": ["简体"]
                    }
                  ]
                }
                """;

            using var http = new HttpClient();
            var client = new ThunderClient(http, NullLogger.Instance);
            var items = client.ParseResponseJson(json, isCidMatch: true);

            Assert.Single(items);
            Assert.Equal("srt", items[0].Format);
            Assert.Equal("ABW-108.chs.srt", items[0].Name);
            Assert.True(items[0].IsCidMatch);
            Assert.Equal(8.5, items[0].Score);
            Assert.Equal(95, items[0].FingerprintScore);
        }

        [Fact]
        public void ThunderClient_ValidatesSrtAndAss_NormalizesUtf16AndGbk_AndRejectsDanmaku()
        {
            // Ensure ThunderClient static constructor runs to register CodePagesEncodingProvider.
            using var http = new HttpClient();
            _ = new ThunderClient(http, NullLogger.Instance);

            var utf16Srt = Encoding.Unicode.GetPreamble();
            var body = Encoding.Unicode.GetBytes("1\r\n00:00:01,000 --> 00:00:03,000\r\n你好世界\r\n");
            var combined = new byte[utf16Srt.Length + body.Length];
            Buffer.BlockCopy(utf16Srt, 0, combined, 0, utf16Srt.Length);
            Buffer.BlockCopy(body, 0, combined, utf16Srt.Length, body.Length);

            var normalized = ThunderClient.NormalizeTextEncodingToUtf8(combined);
            Assert.Contains("你好世界", Encoding.UTF8.GetString(normalized));
            Assert.True(ThunderClient.LooksLikeValidSubtitle(normalized, "srt"));

            // GBK (code page 936) legacy Chinese subtitle -> must convert cleanly to UTF-8.
            var gbkBytes = Encoding.GetEncoding(936).GetBytes("1\r\n00:00:01,000 --> 00:00:03,000\r\n大侦探波洛字幕组\r\n");
            var gbkNormalized = ThunderClient.NormalizeTextEncodingToUtf8(gbkBytes);
            Assert.Contains("大侦探波洛字幕组", Encoding.UTF8.GetString(gbkNormalized));
            Assert.True(ThunderClient.LooksLikeValidSubtitle(gbkNormalized, "srt"));

            var assBytes = Encoding.UTF8.GetBytes("[Script Info]\nTitle: Test\n[Events]\nDialogue: 0,0:00:01.00,0:00:03.00,Default,,0,0,0,,你好\n");
            Assert.True(ThunderClient.LooksLikeValidSubtitle(assBytes, "ass"));

            // AcPlay / Bilibili danmaku .ass must be rejected.
            var danmakuAss = Encoding.UTF8.GetBytes("[Script Info]\nScriptType: v4.00+\n[V4+ Styles]\nStyle: AcplayDefault, Microsoft YaHei, 64\n[Events]\nDialogue: 3,0:00:00.00,0:00:08.33,AcplayDefault,,0000,0000,0000,,{\\move(1984, 64, -64, 64)}借卡\n");
            Assert.False(ThunderClient.LooksLikeValidSubtitle(danmakuAss, "ass"));

            var htmlBytes = Encoding.UTF8.GetBytes("<!DOCTYPE html><html><body>Not found</body></html>");
            Assert.False(ThunderClient.LooksLikeValidSubtitle(htmlBytes, "srt"));
            Assert.False(ThunderClient.LooksLikeValidSubtitle(htmlBytes, "ass"));
        }

        [Fact]
        public void ThunderProvider_RankAndFilter_PrefersCidAndSimplifiedAndRejectsWrongCodeOrLanguage()
        {
            var config = new PluginConfiguration
            {
                ChineseVariantPreference = ChineseVariant.PreferSimplified,
            };

            var items = new[]
            {
                // English-only subtitle when asking for Chinese -> rejected
                new ThunderSubtitleItem
                {
                    Url = "https://example.com/en.srt",
                    Format = "srt",
                    Name = "ABW-108.eng.srt",
                    Languages = new[] { "英语" },
                    Score = 10,
                    FingerprintScore = 80,
                    IsCidMatch = true,
                },
                // Traditional CID match
                new ThunderSubtitleItem
                {
                    Url = "https://example.com/cht.srt",
                    Format = "srt",
                    Name = "ABW-108.cht.srt",
                    Languages = new[] { "繁体" },
                    Score = 9,
                    FingerprintScore = 80,
                    IsCidMatch = true,
                },
                // Simplified CID match -> should rank #1
                new ThunderSubtitleItem
                {
                    Url = "https://example.com/chs.srt",
                    Format = "srt",
                    Name = "ABW-108.chs.srt",
                    Languages = new[] { "简体" },
                    Score = 8,
                    FingerprintScore = 80,
                    IsCidMatch = true,
                },
                // Wrong code on name-only search -> rejected
                new ThunderSubtitleItem
                {
                    Url = "https://example.com/wrong.srt",
                    Format = "srt",
                    Name = "ABW-999.chs.srt",
                    Languages = new[] { "简体" },
                    Score = 10,
                    IsCidMatch = false,
                },
            };

            var ranked = ThunderSubtitleProvider.RankAndFilterThunderItems(
                items,
                query: "ABW-108",
                isCodeQuery: true,
                mediaCode: "ABW-108",
                season: null,
                episode: null,
                year: null,
                requestedLanguage: "chi",
                requestedTwoLetter: "zh",
                localMeta: null,
                config: config);

            Assert.Equal(2, ranked.Count);
            Assert.Equal("https://example.com/chs.srt", ranked[0].Url);
            Assert.Equal("https://example.com/cht.srt", ranked[1].Url);
        }

        [Fact]
        public void ThunderProvider_RankAndFilter_Fsdss437Scenario_PrefersDurationMatchedSrtOverDriftedAss()
        {
            var config = new PluginConfiguration();
            const long localVideoMs = 7_497_623; // 124.96 min

            var items = new[]
            {
                new ThunderSubtitleItem
                {
                    Url = "https://example.com/revised.srt",
                    Format = "srt",
                    Name = "FSDSS-437 版主重新打調修正檔.srt",
                    Languages = new[] { "简体" },
                    DurationMs = 7_405_770, // -92s
                },
                new ThunderSubtitleItem
                {
                    Url = "https://example.com/exact_intro.srt",
                    Format = "srt",
                    Name = "FSDSS-437.srt",
                    Languages = new[] { "简体" },
                    DurationMs = 7_532_000, // +34s (closest match!)
                },
                new ThunderSubtitleItem
                {
                    Url = "https://example.com/drifted_edit.ass",
                    Format = "ass",
                    Name = "FSDSS-437改.ass",
                    Languages = new[] { "简体" },
                    DurationMs = 0, // Unknown duration + private "改.ass"
                },
                new ThunderSubtitleItem
                {
                    Url = "https://example.com/truncated_half.srt",
                    Format = "srt",
                    Name = "FSDSS-437.srt",
                    Languages = new[] { "简体" },
                    DurationMs = 3_569_000, // 59m truncated fragment -> must be rejected
                },
            };

            var ranked = ThunderSubtitleProvider.RankAndFilterThunderItems(
                items,
                query: "FSDSS-437",
                isCodeQuery: true,
                allowedMediaCodes: new[] { "FSDSS-437" },
                season: null,
                episode: null,
                year: 2022,
                requestedLanguage: "zho",
                requestedTwoLetter: "zh",
                localMeta: null,
                localVideoDurationMs: localVideoMs,
                config: config);

            Assert.Equal(3, ranked.Count);
            Assert.Equal("https://example.com/exact_intro.srt", ranked[0].Url);
            Assert.Equal("https://example.com/revised.srt", ranked[1].Url);
            Assert.Equal("https://example.com/drifted_edit.ass", ranked[2].Url);
            Assert.DoesNotContain(ranked, x => x.Url.Contains("truncated_half"));
        }

        [Fact]
        public void ThunderProvider_RankAndFilter_RejectsFalseCidCrossMatches()
        {
            var config = new PluginConfiguration();

            // 1. Movie year conflict on CID (Memories of Murder 2003 vs Inglourious Basterds 2009).
            var movieCidItems = new[]
            {
                new ThunderSubtitleItem
                {
                    Url = "https://example.com/basterds2009.srt",
                    Format = "srt",
                    Name = "Inglourious Basterds 2009.srt",
                    Languages = new[] { "简体&英语" },
                    Score = 15779,
                    FingerprintScore = 43.7,
                    DurationMs = 8_973_088,
                    IsCidMatch = true,
                },
            };

            var movieRanked = ThunderSubtitleProvider.RankAndFilterThunderItems(
                movieCidItems,
                query: "杀人回忆",
                isCodeQuery: false,
                allowedMediaCodes: Array.Empty<string>(),
                season: null,
                episode: null,
                year: 2003,
                requestedLanguage: "zho",
                requestedTwoLetter: "zh",
                localMeta: null,
                localVideoDurationMs: 7_900_000,
                config: config);
            Assert.Empty(movieRanked);

            // 2. Coded AV file receiving wrong-code or low-fingerprint codeless CID guesses.
            var avCidItems = new[]
            {
                new ThunderSubtitleItem
                {
                    Url = "https://example.com/snis986.srt",
                    Format = "srt",
                    Name = "SNIS-986三上悠亜.srt",
                    Languages = new[] { "简体" },
                    FingerprintScore = 8.63,
                    IsCidMatch = true,
                },
                new ThunderSubtitleItem
                {
                    Url = "https://example.com/livestream.srt",
                    Format = "srt",
                    Name = "高颜值大奶妹.srt",
                    Languages = new[] { "简体" },
                    FingerprintScore = 11.82,
                    IsCidMatch = true,
                },
            };

            var avRanked = ThunderSubtitleProvider.RankAndFilterThunderItems(
                avCidItems,
                query: "CW3D2BD-04",
                isCodeQuery: false,
                allowedMediaCodes: new[] { "CW3D2BD-04" },
                season: null,
                episode: null,
                year: 2011,
                requestedLanguage: "zho",
                requestedTwoLetter: "zh",
                localMeta: null,
                localVideoDurationMs: 2_400_000,
                config: config);
            Assert.Empty(avRanked);
        }

        [Fact]
        public void VideoDurationProbe_ReadsMp4Mvhd_AndDetectsPromotionalSpamVideos()
        {
            // Build a synthetic MP4 with ftyp (16B) + moov (44B) -> mvhd v0 (36B: timescale=1000, duration=7497623).
            var mp4 = new byte[16 + 44];
            BinaryPrimitives.WriteUInt32BigEndian(mp4.AsSpan(0, 4), 16);
            Encoding.ASCII.GetBytes("ftyp").CopyTo(mp4.AsSpan(4, 4));

            BinaryPrimitives.WriteUInt32BigEndian(mp4.AsSpan(16, 4), 44);
            Encoding.ASCII.GetBytes("moov").CopyTo(mp4.AsSpan(20, 4));

            BinaryPrimitives.WriteUInt32BigEndian(mp4.AsSpan(24, 4), 36);
            Encoding.ASCII.GetBytes("mvhd").CopyTo(mp4.AsSpan(28, 4));
            mp4[32] = 0; // version 0
            BinaryPrimitives.WriteUInt32BigEndian(mp4.AsSpan(32 + 12, 4), 1000);      // timescale
            BinaryPrimitives.WriteUInt32BigEndian(mp4.AsSpan(32 + 16, 4), 7_497_623); // duration

            using var ms = new MemoryStream(mp4);
            Assert.Equal(7_497_623L, VideoDurationProbe.ProbeMp4DurationMs(ms));

            Assert.True(VideoDurationProbe.IsPromotionalSpamVideo("/tmovie/av/FSDSS-437-UC/台湾uu美少女直播 20年信誉保证服务全球.mp4"));
            Assert.True(VideoDurationProbe.IsPromotionalSpamVideo("/tmovie/av/FSDSS-437-UC/社 區 最 新 情 報.mp4"));
            Assert.False(VideoDurationProbe.IsPromotionalSpamVideo("/tmovie/av/FSDSS-437-UC/489155.com@FSDSS-437-UC.mp4"));
        }

        [Fact]
        public void SubtitleContentAnalyzer_RejectsOverflowAndHallucinations_AndStripsCasinoAdCues()
        {
            // 1. Timeline overflow (2:07:37 vs 2:04:57 video = +160s overflow).
            var overflowAss = Encoding.UTF8.GetBytes(
                "[Script Info]\n[Events]\n" +
                string.Join("\n", System.Linq.Enumerable.Range(1, 30).Select(i =>
                    $"Dialogue: 0,0:{i:D2}:00.00,0:{i:D2}:03.00,Default,,0,0,0,,正常中文台词第{i}句")) +
                "\nDialogue: 0,2:07:35.70,2:07:37.07,Default,,0,0,0,,超出片尾的台词\n");

            var overflowAnalysis = SubtitleContentAnalyzer.Analyze(overflowAss, "ass");
            Assert.False(SubtitleContentAnalyzer.IsAcceptableContent(
                overflowAnalysis, "ass", localVideoDurationMs: 7_497_623, requestedLanguage: "zho", out _));

            // 2. Kana-dominant Japanese file when Chinese is requested -> rejected.
            var jpnSrt = Encoding.UTF8.GetBytes(
                string.Join("\n\n", System.Linq.Enumerable.Range(1, 20).Select(i =>
                    $"{i}\n00:0{i / 10}:{i % 10}1,000 --> 00:0{i / 10}:{i % 10}3,000\nおはようございます、今日もよろしくお願いします")));
            var jpnAnalysis = SubtitleContentAnalyzer.Analyze(jpnSrt, "srt");
            Assert.False(SubtitleContentAnalyzer.IsAcceptableContent(
                jpnAnalysis, "srt", localVideoDurationMs: 3_600_000, requestedLanguage: "zho", out _));

            // 3. Leading casino banner cue stripped cleanly while dialogue remains.
            var spamSrt = Encoding.UTF8.GetBytes(
                "1\n00:00:00,000 --> 00:00:15,000\n本片推荐 成人18禁游戏 8G18.COM\n\n2\n00:00:16,000 --> 00:00:18,000\n微微一笑 看这里\n");
            var cleaned = Encoding.UTF8.GetString(SubtitleContentAnalyzer.StripLeadingSpamCues(spamSrt, "srt"));
            Assert.DoesNotContain("8G18.COM", cleaned);
            Assert.Contains("微微一笑 看这里", cleaned);
        }
    }
}
