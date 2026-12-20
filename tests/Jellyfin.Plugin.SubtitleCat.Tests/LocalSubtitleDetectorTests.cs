using System;
using System.IO;
using Jellyfin.Plugin.SubtitleCat.Util;
using Xunit;

namespace Jellyfin.Plugin.SubtitleCat.Tests
{
    public class LocalSubtitleDetectorTests : IDisposable
    {
        private readonly string _tempDir;

        public LocalSubtitleDetectorTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "subcat-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }

        [Theory]
        [InlineData("Movie.chi.srt", "chi", true)]
        [InlineData("Movie.zho.srt", "chi", true)]
        [InlineData("Movie.zho.0.srt", "chi", true)]
        [InlineData("Movie.zh-CN.default.ass", "chi", true)]
        [InlineData("Movie.chs.srt", "chi", true)]
        [InlineData("Movie.chi.forced.srt", "chi", false)]
        [InlineData("Movie.eng.srt", "chi", false)]
        [InlineData("Movie.zh-CN.srt", "zh-tw", false)]
        [InlineData("Movie.zh-TW.srt", "zh-tw", true)]
        public void FindExistingSubtitle_DetectsEquivalentLocalSubtitles(string existingSubName, string requestedLang, bool shouldMatch)
        {
            var videoPath = Path.Combine(_tempDir, "Movie.mkv");
            File.WriteAllText(videoPath, string.Empty);

            var subPath = Path.Combine(_tempDir, existingSubName);
            File.WriteAllText(subPath, "1\n00:00:01,000 --> 00:00:02,000\nHello\n");

            var found = LocalSubtitleDetector.FindExistingSubtitle(videoPath, requestedLang);
            if (shouldMatch)
            {
                Assert.Equal(subPath, found);
            }
            else
            {
                Assert.Null(found);
            }
        }

        [Fact]
        public void RecentDownloadTracker_TreatsChiAndZhoAsSameLanguageAndExpires()
        {
            var tracker = new RecentDownloadTracker(TimeSpan.FromHours(1));
            var mediaKey = LocalSubtitleDetector.ComputeMediaKey("/movies/Inception.mkv");
            var start = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

            Assert.False(tracker.WasRecentlyDownloaded(mediaKey, "chi", start));

            tracker.RecordDownload(mediaKey, "chi", start);

            Assert.True(tracker.WasRecentlyDownloaded(mediaKey, "chi", start.AddMinutes(10)));
            Assert.True(tracker.WasRecentlyDownloaded(mediaKey, "zho", start.AddMinutes(10)));
            Assert.True(tracker.WasRecentlyDownloaded(mediaKey, "zh", start.AddMinutes(10)));
            Assert.False(tracker.WasRecentlyDownloaded(mediaKey, "eng", start.AddMinutes(10)));
            Assert.False(tracker.WasRecentlyDownloaded(mediaKey, "chi", start.AddHours(2)));
        }
    }
}
