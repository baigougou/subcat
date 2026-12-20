using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SubtitleCat.Util
{
    /// <summary>
    /// Parsed structural metrics of a downloaded subtitle file used to reject
    /// danmaku (.ass bullet comments), Whisper repetition hallucinations,
    /// wrong-language uploads, and severely out-of-sync timelines.
    /// </summary>
    internal sealed class SubtitleContentAnalysis
    {
        public int CueCount { get; init; }

        public long FirstStartMs { get; init; }

        public long MaxEndMs { get; init; }

        public bool IsDanmaku { get; init; }

        public double RepetitionRatio { get; init; }

        public int ChineseHanCount { get; init; }

        public int JapaneseKanaCount { get; init; }

        public int LatinLetterCount { get; init; }
    }

    /// <summary>
    /// Inspects and cleans UTF-8 normalized subtitle payloads before returning
    /// them to Jellyfin.
    /// </summary>
    internal static class SubtitleContentAnalyzer
    {
        private static readonly Regex SrtCueTimestamp = new(
            @"(?<sh>\d{1,2}):(?<sm>\d{2}):(?<ss>\d{2})[,.](?<sms>\d{1,3})\s*-->\s*(?<eh>\d{1,2}):(?<em>\d{2}):(?<es>\d{2})[,.](?<ems>\d{1,3})",
            RegexOptions.Compiled);

        private static readonly Regex AssDialogueLine = new(
            @"^Dialogue:\s*\d+,(?<sh>\d+):(?<sm>\d{2}):(?<ss>\d{2})\.(?<scs>\d{1,3}),(?<eh>\d+):(?<em>\d{2}):(?<es>\d{2})\.(?<ecs>\d{1,3}),(?<rest>.*)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex AssOverrideTag = new(
            @"\{[^}]*\}",
            RegexOptions.Compiled);

        private static readonly Regex HtmlMarkupTag = new(
            @"<[^>]+>",
            RegexOptions.Compiled);

        private static readonly Regex LeadingSpamCueText = new(
            @"(?:18禁游戏|成人18禁|8G18\.COM|澳门皇冠|澳門皇冠|澳门新葡京|威尼斯人|太阳城集团|博彩平台|性感荷官在线发牌)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static SubtitleContentAnalysis Analyze(byte[] utf8Bytes, string format)
        {
            if (utf8Bytes is null || utf8Bytes.Length == 0)
            {
                return new SubtitleContentAnalysis();
            }

            var text = Encoding.UTF8.GetString(utf8Bytes);
            var lowerFormat = (format ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();

            if (lowerFormat is "ass" or "ssa")
            {
                return AnalyzeAss(text);
            }

            if (lowerFormat is "srt" or "vtt")
            {
                return AnalyzeSrtOrVtt(text);
            }

            // Generic format (.sub): count scripts only.
            CountScripts(text, out var han, out var kana, out var latin);
            return new SubtitleContentAnalysis
            {
                CueCount = text.Length >= 32 ? 20 : 1,
                ChineseHanCount = han,
                JapaneseKanaCount = kana,
                LatinLetterCount = latin,
            };
        }

        /// <summary>
        /// Evaluates whether a downloaded subtitle passes content, language,
        /// anti-danmaku, anti-hallucination, and video-duration sanity checks.
        /// </summary>
        public static bool IsAcceptableContent(
            SubtitleContentAnalysis analysis,
            string format,
            long? localVideoDurationMs,
            string? requestedLanguage,
            out string rejectionReason)
        {
            rejectionReason = string.Empty;
            var lowerFormat = (format ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();

            if (analysis.IsDanmaku)
            {
                rejectionReason = "danmaku bullet-comment file";
                return false;
            }

            if (lowerFormat is "srt" or "vtt" or "ass" or "ssa")
            {
                if (analysis.CueCount <= 0)
                {
                    rejectionReason = "no dialogue cues found";
                    return false;
                }

                // A feature-length video (>= 20 min) should never accept a 1-10 line broken Whisper stub
                // (e.g. ABF-348-U with 1 single repeated "ごめん..." cue across 122 minutes).
                if (localVideoDurationMs.HasValue && localVideoDurationMs.Value >= 20 * 60_000L && analysis.CueCount < 12)
                {
                    rejectionReason = $"too few cues ({analysis.CueCount}) for {localVideoDurationMs.Value / 60_000}m video";
                    return false;
                }

                if (analysis.CueCount >= 10 && analysis.RepetitionRatio > 0.72)
                {
                    rejectionReason = $"repetitive hallucination ({analysis.RepetitionRatio:P0} identical cues)";
                    return false;
                }

                if (localVideoDurationMs.HasValue && localVideoDurationMs.Value >= 10 * 60_000L && analysis.MaxEndMs > 0)
                {
                    var videoMs = localVideoDurationMs.Value;
                    var maxAllowedOverflow = Math.Clamp((long)(videoMs * 0.015), 45_000L, 110_000L);

                    // Reject subtitles whose dialogue extends well past the end of the video file
                    // (e.g. FSDSS-437改.ass ending at 2:07:37 for a 2:04:57 video = +160s overflow).
                    if (analysis.MaxEndMs > videoMs + maxAllowedOverflow)
                    {
                        rejectionReason = $"timeline overflow (last cue {analysis.MaxEndMs / 1000}s > video {videoMs / 1000}s)";
                        return false;
                    }

                    // Reject severely truncated / CD1 half-subtitles covering less than 42% of a feature video.
                    if (videoMs >= 45 * 60_000L && analysis.MaxEndMs < (long)(videoMs * 0.42))
                    {
                        rejectionReason = $"truncated timeline (last cue {analysis.MaxEndMs / 1000}s << video {videoMs / 1000}s)";
                        return false;
                    }
                }
            }

            // When Chinese is requested, ensure the file actually contains Chinese characters
            // rather than being a mislabeled pure-English or pure-Japanese file.
            if (!string.IsNullOrWhiteSpace(requestedLanguage) && LanguageMap.IsChineseCode(requestedLanguage))
            {
                var totalLetters = analysis.ChineseHanCount + analysis.JapaneseKanaCount + analysis.LatinLetterCount;
                if (totalLetters >= 40 && analysis.ChineseHanCount < 6)
                {
                    rejectionReason = "requested Chinese but payload contains almost no Han characters";
                    return false;
                }

                // Pure Japanese subtitles contain abundant Hiragana/Katakana + Kanji; if Kana
                // exceeds Han by > 1.3x across a substantial script, it is Japanese, not Chinese.
                if (analysis.JapaneseKanaCount >= 60 && analysis.JapaneseKanaCount > analysis.ChineseHanCount * 1.3)
                {
                    rejectionReason = "requested Chinese but payload is Japanese (Kana-dominant)";
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Strips injected 0:00 casino/gambling banner cues at the start of SRT files
        /// (e.g. "本片推荐 成人18禁游戏 8G18.COM") while keeping genuine dialogue intact.
        /// </summary>
        public static byte[] StripLeadingSpamCues(byte[] utf8Bytes, string format)
        {
            if (utf8Bytes is null || utf8Bytes.Length == 0
                || !string.Equals(format, "srt", StringComparison.OrdinalIgnoreCase))
            {
                return utf8Bytes ?? Array.Empty<byte>();
            }

            var text = Encoding.UTF8.GetString(utf8Bytes);
            if (!LeadingSpamCueText.IsMatch(text))
            {
                return utf8Bytes;
            }

            var blocks = Regex.Split(text.TrimStart('\uFEFF'), @"\r?\n\s*\r?\n");
            var kept = new List<string>(blocks.Length);
            var changed = false;

            for (var i = 0; i < blocks.Length; i++)
            {
                var block = blocks[i];
                if (i < 3 && LeadingSpamCueText.IsMatch(block))
                {
                    changed = true;
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(block))
                {
                    kept.Add(block);
                }
            }

            if (!changed || kept.Count == 0)
            {
                return utf8Bytes;
            }

            return Encoding.UTF8.GetBytes(string.Join("\n\n", kept) + "\n");
        }

        private static SubtitleContentAnalysis AnalyzeAss(string text)
        {
            var hasDanmakuHeader = text.Contains("AcplayDefault", StringComparison.OrdinalIgnoreCase)
                                   || text.Contains("DanmakuFactory", StringComparison.OrdinalIgnoreCase)
                                   || text.Contains("Bilibili Danmaku", StringComparison.OrdinalIgnoreCase);

            var cueCount = 0;
            var moveOrPosCount = 0;
            long firstStart = long.MaxValue;
            long maxEnd = 0;
            var lineCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var maxSameLine = 0;
            var dialogueTextBuilder = new StringBuilder();

            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.Trim();
                if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var match = AssDialogueLine.Match(line);
                if (!match.Success)
                {
                    continue;
                }

                cueCount++;
                var startMs = ParseAssTimeMs(match.Groups["sh"].Value, match.Groups["sm"].Value, match.Groups["ss"].Value, match.Groups["scs"].Value);
                var endMs = ParseAssTimeMs(match.Groups["eh"].Value, match.Groups["em"].Value, match.Groups["es"].Value, match.Groups["ecs"].Value);
                if (startMs < firstStart)
                {
                    firstStart = startMs;
                }

                if (endMs > maxEnd)
                {
                    maxEnd = endMs;
                }

                // Extract Text field after the 6th comma in "Style,Name,MarginL,MarginR,MarginV,Effect,Text".
                var rest = match.Groups["rest"].Value;
                var dialogue = ExtractAssTextField(rest);
                if (dialogue.Contains(@"\move(", StringComparison.OrdinalIgnoreCase)
                    || dialogue.Contains(@"\pos(", StringComparison.OrdinalIgnoreCase))
                {
                    moveOrPosCount++;
                }

                var clean = AssOverrideTag.Replace(dialogue, string.Empty)
                    .Replace(@"\N", " ", StringComparison.Ordinal)
                    .Replace(@"\n", " ", StringComparison.Ordinal)
                    .Trim();

                if (clean.Length > 0)
                {
                    dialogueTextBuilder.AppendLine(clean);
                    lineCounts.TryGetValue(clean, out var c);
                    c++;
                    lineCounts[clean] = c;
                    if (c > maxSameLine)
                    {
                        maxSameLine = c;
                    }
                }
            }

            var isDanmaku = hasDanmakuHeader
                            || (cueCount >= 120 && (double)moveOrPosCount / cueCount >= 0.35)
                            || cueCount >= 6000;

            CountScripts(dialogueTextBuilder.ToString(), out var han, out var kana, out var latin);
            return new SubtitleContentAnalysis
            {
                CueCount = cueCount,
                FirstStartMs = firstStart == long.MaxValue ? 0 : firstStart,
                MaxEndMs = maxEnd,
                IsDanmaku = isDanmaku,
                RepetitionRatio = cueCount > 0 ? (double)maxSameLine / cueCount : 0,
                ChineseHanCount = han,
                JapaneseKanaCount = kana,
                LatinLetterCount = latin,
            };
        }

        private static SubtitleContentAnalysis AnalyzeSrtOrVtt(string text)
        {
            var cueCount = 0;
            long firstStart = long.MaxValue;
            long maxEnd = 0;
            var lineCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var maxSameLine = 0;
            var dialogueBuilder = new StringBuilder();

            var lines = text.Split('\n');
            var currentCueText = new StringBuilder();
            var inCue = false;

            void FlushCue()
            {
                if (!inCue)
                {
                    return;
                }

                var clean = HtmlMarkupTag.Replace(currentCueText.ToString(), string.Empty).Trim();
                currentCueText.Clear();
                inCue = false;

                if (clean.Length > 0)
                {
                    dialogueBuilder.AppendLine(clean);
                    lineCounts.TryGetValue(clean, out var c);
                    c++;
                    lineCounts[clean] = c;
                    if (c > maxSameLine)
                    {
                        maxSameLine = c;
                    }
                }
            }

            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (line.Length == 0)
                {
                    FlushCue();
                    continue;
                }

                var tsMatch = SrtCueTimestamp.Match(line);
                if (tsMatch.Success)
                {
                    FlushCue();
                    cueCount++;
                    inCue = true;

                    var startMs = ParseSrtTimeMs(tsMatch.Groups["sh"].Value, tsMatch.Groups["sm"].Value, tsMatch.Groups["ss"].Value, tsMatch.Groups["sms"].Value);
                    var endMs = ParseSrtTimeMs(tsMatch.Groups["eh"].Value, tsMatch.Groups["em"].Value, tsMatch.Groups["es"].Value, tsMatch.Groups["ems"].Value);
                    if (startMs < firstStart)
                    {
                        firstStart = startMs;
                    }

                    if (endMs > maxEnd)
                    {
                        maxEnd = endMs;
                    }

                    continue;
                }

                if (inCue)
                {
                    if (currentCueText.Length > 0)
                    {
                        currentCueText.Append(' ');
                    }

                    currentCueText.Append(line);
                }
            }

            FlushCue();

            CountScripts(dialogueBuilder.ToString(), out var han, out var kana, out var latin);
            return new SubtitleContentAnalysis
            {
                CueCount = cueCount,
                FirstStartMs = firstStart == long.MaxValue ? 0 : firstStart,
                MaxEndMs = maxEnd,
                IsDanmaku = false,
                RepetitionRatio = cueCount > 0 ? (double)maxSameLine / cueCount : 0,
                ChineseHanCount = han,
                JapaneseKanaCount = kana,
                LatinLetterCount = latin,
            };
        }

        private static string ExtractAssTextField(string rest)
        {
            var commas = 0;
            for (var i = 0; i < rest.Length; i++)
            {
                if (rest[i] == ',')
                {
                    commas++;
                    if (commas == 6)
                    {
                        return rest.Substring(i + 1);
                    }
                }
            }

            return rest;
        }

        private static long ParseSrtTimeMs(string h, string m, string s, string ms)
        {
            var hh = int.Parse(h, CultureInfo.InvariantCulture);
            var mm = int.Parse(m, CultureInfo.InvariantCulture);
            var ss = int.Parse(s, CultureInfo.InvariantCulture);
            var millis = int.Parse(ms.PadRight(3, '0').Substring(0, 3), CultureInfo.InvariantCulture);
            return ((hh * 3600L) + (mm * 60L) + ss) * 1000L + millis;
        }

        private static long ParseAssTimeMs(string h, string m, string s, string cs)
        {
            var hh = int.Parse(h, CultureInfo.InvariantCulture);
            var mm = int.Parse(m, CultureInfo.InvariantCulture);
            var ss = int.Parse(s, CultureInfo.InvariantCulture);
            var millis = cs.Length == 3
                ? int.Parse(cs, CultureInfo.InvariantCulture)
                : int.Parse(cs.PadRight(2, '0').Substring(0, 2), CultureInfo.InvariantCulture) * 10;
            return ((hh * 3600L) + (mm * 60L) + ss) * 1000L + millis;
        }

        private static void CountScripts(string text, out int han, out int kana, out int latin)
        {
            han = 0;
            kana = 0;
            latin = 0;

            foreach (var ch in text)
            {
                if ((ch >= '\u4E00' && ch <= '\u9FFF') || (ch >= '\u3400' && ch <= '\u4DBF'))
                {
                    han++;
                }
                else if (ch >= '\u3040' && ch <= '\u30FF')
                {
                    kana++;
                }
                else if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z'))
                {
                    latin++;
                }
            }
        }
    }
}
