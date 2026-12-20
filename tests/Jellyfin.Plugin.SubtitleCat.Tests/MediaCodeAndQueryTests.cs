using Jellyfin.Plugin.SubtitleCat.Util;
using Xunit;

namespace Jellyfin.Plugin.SubtitleCat.Tests
{
    public class MediaCodeAndQueryTests
    {
        [Theory]
        [InlineData("ABP-984.mp4", "ABP-984")]
        [InlineData("/media/ABW-276-C.mkv", "ABW-276")]
        [InlineData("ABW-108-UC.mp4", "ABW-108")]
        [InlineData("ABF-125-UC.mp4", "ABF-125")]
        [InlineData("WAAA-694-U.mp4", "WAAA-694")]
        [InlineData("ABF-403-LTX.mp4", "ABF-403")]
        [InlineData("ABW-108UC.mp4", "ABW-108")]
        [InlineData("ABW-108C.mp4", "ABW-108")]
        [InlineData("abw108uc.mp4", "ABW-108")]
        [InlineData("ssis001.1080p.mp4", "SSIS-001")]
        [InlineData("hhd800.com@ABW-108.mp4", "ABW-108")]
        [InlineData("www.kcf9.cc@SSIS-088-UC.rmvb", "SSIS-088")]
        [InlineData("[Thz.la]ABW-108-UC.mp4", "ABW-108")]
        [InlineData("[FHD]STAR-467.mp4", "STAR-467")]
        [InlineData("IPX-347-nyap2p.com.mp4", "IPX-347")]
        [InlineData("[CW3D2BD-04] 3D Catwalk Poison 04 (2011.06.27)", "CW3D2BD-04")]
        [InlineData("[SM3D2DBD-17] S Model 17", "SM3D2DBD-17")]
        [InlineData("[LAFBD-56] LaForet Girl 56", "LAFBD-56")]
        [InlineData("[MKBD-S94] KIRARI 94", "MKBD-S94")]
        [InlineData("FC2-PPV-1234567.mp4", "FC2-PPV-1234567")]
        [InlineData("fc2-ppv-834923.mp4", "FC2-PPV-834923")]
        [InlineData("FC2 PPV 1925457 Weekend limited.mp4", "FC2-PPV-1925457")]
        [InlineData("FC2-4889513.mp4", "FC2-PPV-4889513")]
        [InlineData("FC2_4889513.mp4", "FC2-PPV-4889513")]
        [InlineData("FC2 4889513.mp4", "FC2-PPV-4889513")]
        [InlineData("FC24889513.mp4", "FC2-PPV-4889513")]
        [InlineData("4k688.com@FC2-PPV-5022782-UC.mp4", "FC2-PPV-5022782")]
        [InlineData("FC2-PPV-1234567C.mp4", "FC2-PPV-1234567")]
        [InlineData("300MIUM-123-UC.mp4", "300MIUM-123")]
        [InlineData("259LUXU-1234-C.mp4", "259LUXU-1234")]
        [InlineData("200GANA-2500.mp4", "200GANA-2500")]
        [InlineData("546EROFV-123.mp4", "546EROFV-123")]
        [InlineData("T28-123.mp4", "T28-123")]
        [InlineData("heyzo-1234.mkv", "HEYZO-1234")]
        [InlineData("010120-001.mp4", "010120-001")]
        [InlineData("010120_001.mp4", "010120-001")]
        [InlineData("1PON-010120-001.mp4", "010120-001")]
        [InlineData("CARIB-010120-001.mp4", "010120-001")]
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
        public void MediaCodeExtractor_ExtractFromPath_FallsBackToParentFolderWhenFilenameHasNoCode()
        {
            Assert.Equal("ABW-108", MediaCodeExtractor.ExtractFromPath("/media/ABW-108-UC/1.mp4", allowParentFolderFallback: true));
            Assert.Null(MediaCodeExtractor.ExtractFromPath("/media/ABW-108-UC/1.mp4", allowParentFolderFallback: false));
        }

        [Fact]
        public void MediaCodeExtractor_ExtractCodesFromPath_CollectsBothFileAndParentFolderCodes()
        {
            var codes = MediaCodeExtractor.ExtractCodesFromPath(
                "/media/wuma/波多野结衣【無碼超清】合集/[CWPBD-138] Catwalk Poison 138 ~ Nasty Sex (2015.11.07)/CWPDB-138_4-fm.sex.mkv",
                allowParentFolderFallback: true);

            Assert.Equal(2, codes.Count);
            Assert.Equal("CWPDB-138", codes[0]);
            Assert.Equal("CWPBD-138", codes[1]);
        }

        [Fact]
        public void MediaCodeExtractor_ExtractTrustedCodes_IgnoresHallucinatedScraperCodeOnDescriptiveNonCodedFile()
        {
            var codes = MediaCodeExtractor.ExtractTrustedCodes(
                mediaPath: "/media/usa/Sybil.The.Supermodel.SERIES.MegaPACK/Sybil - [SensualHeat.com] - [2022] - Wife swapping.mp4",
                metadataName: "MDBM-2503 【Marc Dorcel】STARS～ドーセルガールズ美女ヘブン～");

            Assert.Empty(codes);
        }

        [Theory]
        [InlineData("ABW-108-UC.mp4", true)]
        [InlineData("ABW-108-C.mp4", true)]
        [InlineData("ABW-108UC.mp4", true)]
        [InlineData("ABW-108-CH.mp4", true)]
        [InlineData("WAAA-694-U.mp4", false)]
        [InlineData("ABF-403-LTX.mp4", false)]
        [InlineData("ABW-108.mp4", false)]
        public void MediaCodeExtractor_DetectsHardcodedChineseSuffixes(string fileName, bool expected)
        {
            Assert.Equal(expected, MediaCodeExtractor.HasHardcodedChineseSuffix(fileName));
        }

        [Fact]
        public void MediaCodeExtractor_ContainsMatchingCode_HandlesFc2AndLeadingZeros()
        {
            Assert.True(MediaCodeExtractor.ContainsMatchingCode("ABP-984", "abp-984-4k"));
            Assert.True(MediaCodeExtractor.ContainsMatchingCode("ABP-984", "ABP0984.ch.srt"));
            Assert.False(MediaCodeExtractor.ContainsMatchingCode("ABP-984", "ABP-123-4k"));

            Assert.True(MediaCodeExtractor.ContainsMatchingCode("FC2-PPV-4889513", "4k688.com@FC2-PPV-4889513"));
            Assert.True(MediaCodeExtractor.ContainsMatchingCode("FC2-PPV-4889513", "FC2 PPV 4889513 title"));
            Assert.True(MediaCodeExtractor.ContainsMatchingCode("FC2-PPV-4889513", "FC2-4889513"));
            Assert.False(MediaCodeExtractor.ContainsMatchingCode("FC2-PPV-4889513", "FC2-PPV-9999999"));
        }

        [Fact]
        public void ReleaseMetadataParser_StripsVariantSuffixAndParsesChineseEpisodes()
        {
            var meta = ReleaseMetadataParser.Parse("123abp-uc.mp4");
            Assert.Equal("123abp", meta.CleanTitle);

            var cn1 = ReleaseMetadataParser.Parse("大侦探波罗第9季第1集.ass");
            Assert.Equal(9, cn1.Season);
            Assert.Equal(1, cn1.Episode);

            var cn2 = ReleaseMetadataParser.Parse("大侦探波洛 第三季 第十一集.ass");
            Assert.Equal(3, cn2.Season);
            Assert.Equal(11, cn2.Episode);
        }

        [Fact]
        public void SearchQueryBuilder_AddsFc2NumericFallbackQuery()
        {
            var queries = SearchQueryBuilder.Create(
                name: "FC2-4889513",
                mediaPath: "/media/4k688.com@FC2-PPV-4889513-UC.mp4",
                seriesName: null,
                season: null,
                episode: null,
                year: null);

            Assert.True(queries.Count >= 2);
            Assert.Equal("FC2-PPV-4889513", queries[0]);
            Assert.Equal("4889513", queries[1]);
        }

        [Fact]
        public void SearchQueryBuilder_UsesParentFolderCodeAndDescriptiveFolderTitle()
        {
            var queries = SearchQueryBuilder.Create(
                name: "CWPDB-138_4-fm.sex",
                mediaPath: "/media/wuma/波多野结衣【無碼超清】合集/[CWPBD-138] Catwalk Poison 138 ~ Nasty Sex (2015.11.07)/CWPDB-138_4-fm.sex.mkv",
                seriesName: null,
                season: null,
                episode: null,
                year: 2015);

            Assert.Equal("CWPDB-138", queries[0]);
            Assert.Equal("CWPBD-138", queries[1]);
            Assert.Contains("Catwalk Poison 138 Nasty Sex", queries);
            Assert.DoesNotContain(queries, q => q.Contains("波多野结衣"));
        }

        [Fact]
        public void SearchQueryBuilder_UsesGrandparentDescriptiveTitle_ButIgnoresShortActressFolder()
        {
            var descriptiveQueries = SearchQueryBuilder.Create(
                name: "300MAAN-639-C",
                mediaPath: "/tmovie/tmoive/JAV_output/あやか20歳トイレでヌいてホテルでハメる女子大生/300MAAN-639/300MAAN-639-C.mp4",
                seriesName: null,
                season: null,
                episode: null,
                year: null);

            Assert.Equal("300MAAN-639", descriptiveQueries[0]);
            Assert.Contains("あやか20歳トイレでヌいてホテルでハメる女子大生", descriptiveQueries);

            var actressQueries = SearchQueryBuilder.Create(
                name: "RBD-712-C",
                mediaPath: "/tmovie/tmoive/JAV_output/三原ほのか/RBD-712/RBD-712-C.mp4",
                seriesName: null,
                season: null,
                episode: null,
                year: null);

            Assert.Equal("RBD-712", actressQueries[0]);
            Assert.DoesNotContain("三原ほのか", actressQueries);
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
