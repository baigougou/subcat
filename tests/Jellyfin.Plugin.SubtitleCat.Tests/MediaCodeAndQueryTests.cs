using Jellyfin.Plugin.SubtitleCat.Util;
using Xunit;

namespace Jellyfin.Plugin.SubtitleCat.Tests
{
    public class MediaCodeAndQueryTests
    {
        [Theory]
        [InlineData("ABP-984.mp4", "ABP-984")]
        [InlineData("/media/ABW-276-C.mkv", "ABW-276")]
        [InlineData("ssis001.1080p.mp4", "SSIS-001")]
        [InlineData("FC2-PPV-1234567.mp4", "FC2-PPV-1234567")]
        [InlineData("T28-123.mp4", "T28-123")]
        [InlineData("heyzo-1234.mkv", "HEYZO-1234")]
        public void MediaCodeExtractor_ExtractsGenuineCodes(string input, string expected)
        {
            Assert.Equal(expected, MediaCodeExtractor.Extract(input));
        }

        [Theory]
        [InlineData("Avatar 2009")]
        [InlineData("Dune.2021.1080p.BluRay.x265-RARBG.mkv")]
        [InlineData("Iron Man 2008")]
        [InlineData("Breaking.Bad.S01E01.1080p.WEB-DL.DDP5.1.H264-NTb.mkv")]
        [InlineData("Movie.2024.2160p.HDR10.AAC20.mkv")]
        [InlineData("Show.Season 01.Episode 02.mkv")]
        [InlineData("The.Matrix.1999.BD1080.x264.mkv")]
        public void MediaCodeExtractor_IgnoresRegularMoviesAndCodecs(string input)
        {
            Assert.Null(MediaCodeExtractor.Extract(input));
        }

        [Fact]
        public void MediaCodeExtractor_ContainsMatchingCode_HandlesLeadingZerosAndRejectsWrongCode()
        {
            Assert.True(MediaCodeExtractor.ContainsMatchingCode("ABP-984", "abp-984-4k"));
            Assert.True(MediaCodeExtractor.ContainsMatchingCode("ABP-984", "ABP0984.ch.srt"));
            Assert.False(MediaCodeExtractor.ContainsMatchingCode("ABP-984", "ABP-123-4k"));
        }

        [Fact]
        public void SearchQueryBuilder_PrefersEnglishFilenameTitleOverChineseMetadata()
        {
            var queries = SearchQueryBuilder.Create(
                name: "盗梦空间",
                mediaPath: "/movies/Inception.2010.1080p.BluRay.x265-RARBG.mkv",
                seriesName: null,
                season: null,
                episode: null,
                year: 2010);

            Assert.NotEmpty(queries);
            Assert.Equal("Inception 2010", queries[0]);
            Assert.Contains("盗梦空间 2010", queries);
        }

        [Fact]
        public void SearchQueryBuilder_PrefersEnglishFilenameSeriesForChineseEpisodeMetadata()
        {
            var queries = SearchQueryBuilder.Create(
                name: "试播集",
                mediaPath: "/tv/Breaking.Bad.S01E01.1080p.BluRay.x265-RARBG.mkv",
                seriesName: "绝命毒师",
                season: 1,
                episode: 1,
                year: 2008);

            Assert.Equal("Breaking Bad S01E01", queries[0]);
            Assert.Contains("绝命毒师 S01E01", queries);
        }
    }
}
