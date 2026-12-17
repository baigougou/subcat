using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.SubtitleCat.Util
{
    /// <summary>
    /// Prevents automated subtitle tasks from repeatedly downloading subtitles
    /// when a matching external subtitle already exists next to the media file
    /// or was just downloaded in the current server session.
    /// </summary>
    internal static class LocalSubtitleDetector
    {
        private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".sup",
        };

        // Jellyfin/media filename modifiers that appear next to the language code
        // (e.g. "Movie.chi.default.srt", "Movie.zho.0.srt", "Movie.eng.sdh.srt").
        private static readonly HashSet<string> IgnoredTagTokens = new(StringComparer.OrdinalIgnoreCase)
        {
            "default", "sdh", "hi", "cc", "hearingimpaired", "hearing", "impaired", "external",
        };

        /// <summary>
        /// Checks the media file's directory for an existing non-forced external
        /// subtitle whose filename stem matches the video and whose language tag
        /// is equivalent to the requested language.
        /// Returns the full path of the first matching subtitle file, or null.
        /// </summary>
        public static string? FindExistingSubtitle(
            string? mediaPath,
            string? requestedLanguage,
            string? requestedTwoLetter = null)
        {
            if (string.IsNullOrWhiteSpace(mediaPath)
                || (string.IsNullOrWhiteSpace(requestedLanguage) && string.IsNullOrWhiteSpace(requestedTwoLetter)))
            {
                return null;
            }

            string? directory;
            string videoStem;
            try
            {
                directory = Path.GetDirectoryName(mediaPath);
                videoStem = Path.GetFileNameWithoutExtension(mediaPath);
            }
            catch (ArgumentException)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(directory)
                || string.IsNullOrWhiteSpace(videoStem)
                || !Directory.Exists(directory))
            {
                return null;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            var prefix = videoStem + ".";
            foreach (var file in files)
            {
                var ext = Path.GetExtension(file);
                if (!SubtitleExtensions.Contains(ext))
                {
                    continue;
                }

                var fileName = Path.GetFileName(file);
                if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var remainderLength = fileName.Length - prefix.Length - ext.Length;
                if (remainderLength <= 0)
                {
                    continue;
                }

                var tagPart = fileName.Substring(prefix.Length, remainderLength);
                if (TagMatchesRequestedLanguage(tagPart, requestedLanguage, requestedTwoLetter))
                {
                    return file;
                }
            }

            return null;
        }

        /// <summary>
        /// Computes a short stable hash key for a media path so it can be embedded
        /// in a subtitle download token without exposing or bloating the token.
        /// </summary>
        public static string? ComputeMediaKey(string? mediaPath)
        {
            if (string.IsNullOrWhiteSpace(mediaPath))
            {
                return null;
            }

            var normalized = mediaPath.Trim().Replace('\\', '/').ToLowerInvariant();
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
            return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        }

        internal static bool TagMatchesRequestedLanguage(
            string tagPart,
            string? requestedLanguage,
            string? requestedTwoLetter = null)
        {
            if (string.IsNullOrWhiteSpace(tagPart))
            {
                return false;
            }

            var segments = tagPart.Split('.', StringSplitOptions.RemoveEmptyEntries);
            var languageCandidates = new List<string>();

            foreach (var rawSegment in segments)
            {
                var segment = rawSegment.Trim();
                if (segment.Length == 0)
                {
                    continue;
                }

                // Forced-only subtitles only cover foreign-dialogue lines and should
                // not prevent downloading a full subtitle track.
                if (string.Equals(segment, "forced", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (IgnoredTagTokens.Contains(segment) || IsAllDigits(segment))
                {
                    continue;
                }

                languageCandidates.Add(segment);
            }

            foreach (var candidate in languageCandidates)
            {
                if (LanguageMap.Matches(candidate, requestedLanguage, requestedTwoLetter))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsAllDigits(string value)
        {
            foreach (var ch in value)
            {
                if (!char.IsDigit(ch))
                {
                    return false;
                }
            }

            return value.Length > 0;
        }
    }

    /// <summary>
    /// Thread-safe bounded cache of recently downloaded (mediaKey, canonicalLanguage)
    /// pairs. Protects against back-to-back duplicate downloads within a scheduled
    /// scan (for example when Jellyfin is configured with multiple equivalent Chinese
    /// codes or when SaveSubtitlesWithMedia is disabled and Jellyfin stores subtitles
    /// in its internal metadata directory instead of next to the video).
    /// </summary>
    internal sealed class RecentDownloadTracker
    {
        private const int MaxEntries = 4096;

        private readonly ConcurrentDictionary<string, DateTimeOffset> _downloads = new(StringComparer.OrdinalIgnoreCase);
        private readonly TimeSpan _ttl;

        public RecentDownloadTracker(TimeSpan? ttl = null)
        {
            _ttl = ttl ?? TimeSpan.FromHours(12);
        }

        public bool WasRecentlyDownloaded(string? mediaKey, string? language, DateTimeOffset? now = null)
        {
            var key = BuildKey(mediaKey, language);
            if (key is null)
            {
                return false;
            }

            var timestamp = now ?? DateTimeOffset.UtcNow;
            if (_downloads.TryGetValue(key, out var recordedAt))
            {
                if (timestamp - recordedAt <= _ttl)
                {
                    return true;
                }

                _downloads.TryRemove(key, out _);
            }

            return false;
        }

        public void RecordDownload(string? mediaKey, string? language, DateTimeOffset? now = null)
        {
            var key = BuildKey(mediaKey, language);
            if (key is null)
            {
                return;
            }

            var timestamp = now ?? DateTimeOffset.UtcNow;
            _downloads[key] = timestamp;

            if (_downloads.Count > MaxEntries)
            {
                Prune(timestamp);
            }
        }

        private static string? BuildKey(string? mediaKey, string? language)
        {
            if (string.IsNullOrWhiteSpace(mediaKey) || string.IsNullOrWhiteSpace(language))
            {
                return null;
            }

            var canonical = LanguageMap.ToThreeLetter(language) ?? language.Trim().ToLowerInvariant();
            return $"{mediaKey}|{canonical}";
        }

        private void Prune(DateTimeOffset now)
        {
            foreach (var pair in _downloads)
            {
                if (now - pair.Value > _ttl)
                {
                    _downloads.TryRemove(pair.Key, out _);
                }
            }
        }
    }
}
