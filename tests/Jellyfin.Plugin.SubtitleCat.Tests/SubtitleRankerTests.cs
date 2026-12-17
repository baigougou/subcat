using Jellyfin.Plugin.SubtitleCat.Configuration;
using Jellyfin.Plugin.SubtitleCat.Providers;
using Jellyfin.Plugin.SubtitleCat.Util;
using Xunit;

namespace Jellyfin.Plugin.SubtitleCat.Tests
{
    public class SubtitleRankerTests
    {
        [Fact]
        public void Rank_EpisodeSearch_RejectsWrongEpisodeAndUnrelatedShow()
        {
            var config = new PluginConfiguration();
            var local = ReleaseMetadataParser.Parse("/tv/Breaking.Bad.S01E01.1080p.BluRay.x265-RARBG.mkv");
            var candidates = new[]
            {
                // Wrong episode, even though it's Chinese original and rated good
                new TitleSearchResult("https://www.subtitlecat.com/subs/1/a.html", "Breaking.Bad.S01E02.1080p.BluRay.x265-RARBG", UserRating.Good, 500, 45000, 10, "Chinese"),
                // Unrelated show sharing "Bad" and "S01E01"
                new TitleSearchResult("https://www.subtitlecat.com/subs/2/b.html", "Bad Dinosaurs s01e01 Point Break.eng", UserRating.None, 3, 20000, 3, "English"),
                // Matching episode, DVDRip
                new TitleSearchResult("https://www.subtitlecat.com/subs/3/c.html", "Breaking.bad.S01E01.DVDRip.ORPHEUS", UserRating.None, 14, 43000, 14, "English"),
                // Matching episode, exact BluRay + RARBG release group + rated good
                new TitleSearchResult("https://www.subtitlecat.com/subs/4/d.html", "Breaking.Bad.S01E01.1080p.BluRay.x265-RARBG", UserRating.Good, 40, 39000, 40, "English"),
            };

            var ranked = SubtitleRanker.Rank(
                candidates,
                new SubtitleRankingContext
                {
                    Query = "Breaking Bad S01E01",
                    Season = 1,
                    Episode = 1,
                    RequestedLanguage = "chi",
                    RequestedTwoLetter = "zh",
                    LocalMedia = local,
                },
                config);

            Assert.Equal(2, ranked.Count);
            Assert.Equal("Breaking.Bad.S01E01.1080p.BluRay.x265-RARBG", ranked[0].Title);
            Assert.DoesNotContain(ranked, r => r.Title.Contains("S01E02"));
            Assert.DoesNotContain(ranked, r => r.Title.Contains("Bad Dinosaurs"));
        }

        [Fact]
        public void Rank_MediaCodeSearch_PrefersChineseOriginalForChiRequestAndRejectsOtherCode()
        {
            var config = new PluginConfiguration();
            var candidates = new[]
            {
                new TitleSearchResult("https://www.subtitlecat.com/subs/1/a.html", "ABP-123-4k", UserRating.Good, 999, 70000, 20, "Chinese"),
                new TitleSearchResult("https://www.subtitlecat.com/subs/2/b.html", "ABP-984-en", UserRating.None, 40, 129000, 40, "English"),
                new TitleSearchResult("https://www.subtitlecat.com/subs/3/c.html", "abp-984-4k", UserRating.None, 30, 70000, 30, "Chinese"),
            };

            var ranked = SubtitleRanker.Rank(
                candidates,
                new SubtitleRankingContext
                {
                    Query = "ABP-984",
                    IsCodeQuery = true,
                    MediaCode = "ABP-984",
                    RequestedLanguage = "chi",
                    RequestedTwoLetter = "zh",
                },
                config);

            Assert.Equal(2, ranked.Count);
            Assert.Equal("abp-984-4k", ranked[0].Title);
            Assert.DoesNotContain(ranked, r => r.Title.Contains("ABP-123"));
        }

        [Fact]
        public void Rank_MovieSearch_RejectsStopWordOnlyMatchesAndTvEpisodes()
        {
            var config = new PluginConfiguration();
            var candidates = new[]
            {
                new TitleSearchResult("https://www.subtitlecat.com/subs/1/a.html", "The Matrix 1999", UserRating.Good, 500, 80000, 30, "Chinese"),
                new TitleSearchResult("https://www.subtitlecat.com/subs/2/b.html", "Dark Shadows 2012", UserRating.Good, 200, 80000, 20, "Chinese"),
                new TitleSearchResult("https://www.subtitlecat.com/subs/3/c.html", "The Dark Knight Rises S01E01", UserRating.Good, 100, 40000, 10, "Chinese"),
                new TitleSearchResult("https://www.subtitlecat.com/subs/4/d.html", "The.Dark.Knight.Rises.2012.1080p.BluRay.x264-SPARKS", UserRating.Good, 100, 110000, 20, "English"),
            };

            var ranked = SubtitleRanker.Rank(
                candidates,
                new SubtitleRankingContext
                {
                    Query = "The Dark Knight Rises 2012",
                    Year = 2012,
                    RequestedLanguage = "chi",
                    RequestedTwoLetter = "zh",
                },
                config);

            Assert.Single(ranked);
            Assert.Equal("The.Dark.Knight.Rises.2012.1080p.BluRay.x264-SPARKS", ranked[0].Title);
        }
    }
}
