using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SubtitleCat.Util
{
    /// <summary>
    /// Fast, zero-dependency container header probe for local MP4/MOV/M4V and
    /// MKV/WebM files, plus detection of small bundled promotional/spam ad clips.
    /// </summary>
    internal static class VideoDurationProbe
    {
        private const long MinMainFeatureBytes = 150L * 1024 * 1024; // 150 MiB
        private const long MaxSpamClipBytes = 85L * 1024 * 1024;     // 85 MiB

        private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".m4v", ".ts", ".m2ts", ".mts", ".webm", ".flv", ".rmvb", ".mpg", ".mpeg",
        };

        // Matches common bundled promotional ad videos distributed inside JAV/FC2 torrents
        // (e.g. "台湾uu美少女直播 20年信誉保证服务全球.mp4", "社 區 最 新 情 報.mp4").
        private static readonly Regex CompactPromotionalSpamName = new(
            @"(?:美少女直播|美女直播|免费探花|探花直播|信誉保证|信譽保證|服务全球|服務全球|社区最新情报|社區最新情報|最新位址|最新地址获取|收藏不迷路|聚合全网|聚合全網|鲍鱼直播|成人直播)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>
        /// Returns true if <paramref name="mediaPath"/> looks like a bundled
        /// promotional/ad video clip rather than actual library content.
        /// </summary>
        public static bool IsPromotionalSpamVideo(string? mediaPath)
        {
            if (string.IsNullOrWhiteSpace(mediaPath))
            {
                return false;
            }

            string fileName;
            try
            {
                fileName = Path.GetFileNameWithoutExtension(mediaPath.Trim());
            }
            catch (ArgumentException)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(fileName))
            {
                return false;
            }

            var compact = Regex.Replace(fileName, @"\s+", string.Empty);
            if (CompactPromotionalSpamName.IsMatch(compact))
            {
                return true;
            }

            // If the file exists on disk, check whether it is a tiny non-coded clip
            // sitting alongside a much larger main feature video in the same folder.
            try
            {
                if (!File.Exists(mediaPath))
                {
                    return false;
                }

                var info = new FileInfo(mediaPath);
                if (info.Length <= 0 || info.Length > MaxSpamClipBytes)
                {
                    return false;
                }

                // Never treat a file that carries its own genuine catalog/episode tag as spam.
                if (MediaCodeExtractor.Extract(fileName) is not null)
                {
                    return false;
                }

                var meta = ReleaseMetadataParser.Parse(fileName);
                if (meta.HasSeasonEpisode || meta.Episode.HasValue)
                {
                    return false;
                }

                var dir = info.DirectoryName;
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                {
                    return false;
                }

                foreach (var sibling in Directory.EnumerateFiles(dir))
                {
                    if (string.Equals(sibling, mediaPath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!VideoExtensions.Contains(Path.GetExtension(sibling)))
                    {
                        continue;
                    }

                    var sibInfo = new FileInfo(sibling);
                    if (sibInfo.Length >= MinMainFeatureBytes)
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }

            return false;
        }

        /// <summary>
        /// Reads the exact container duration in milliseconds from a local MP4/M4V/MOV
        /// or MKV/WebM file header without external tools. Returns null if unavailable.
        /// </summary>
        public static long? ProbeDurationMs(string? mediaPath)
        {
            if (string.IsNullOrWhiteSpace(mediaPath))
            {
                return null;
            }

            try
            {
                if (!File.Exists(mediaPath))
                {
                    return null;
                }

                var ext = Path.GetExtension(mediaPath).ToLowerInvariant();
                using var stream = new FileStream(mediaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return ext switch
                {
                    ".mp4" or ".m4v" or ".mov" => ProbeMp4DurationMs(stream),
                    ".mkv" or ".webm" => ProbeMkvDurationMs(stream),
                    _ => ProbeMp4DurationMs(stream) ?? ProbeMkvDurationMs(stream),
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                return null;
            }
        }

        internal static long? ProbeMp4DurationMs(Stream stream)
        {
            if (stream is null || !stream.CanRead || !stream.CanSeek || stream.Length < 16)
            {
                return null;
            }

            stream.Position = 0;
            return ScanMp4Boxes(stream, 0, stream.Length, depth: 0);
        }

        private static long? ScanMp4Boxes(Stream stream, long start, long end, int depth)
        {
            if (depth > 3)
            {
                return null;
            }

            Span<byte> header = stackalloc byte[16];
            var pos = start;

            while (pos + 8 <= end)
            {
                stream.Position = pos;
                if (stream.Read(header.Slice(0, 8)) < 8)
                {
                    return null;
                }

                long boxSize = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(0, 4));
                var type0 = header[4];
                var type1 = header[5];
                var type2 = header[6];
                var type3 = header[7];
                long headerSize = 8;

                if (boxSize == 1)
                {
                    if (pos + 16 > end || stream.Read(header.Slice(8, 8)) < 8)
                    {
                        return null;
                    }

                    var large = BinaryPrimitives.ReadUInt64BigEndian(header.Slice(8, 8));
                    if (large > long.MaxValue)
                    {
                        return null;
                    }

                    boxSize = (long)large;
                    headerSize = 16;
                }
                else if (boxSize == 0)
                {
                    boxSize = end - pos;
                }

                if (boxSize < headerSize || pos + boxSize > end)
                {
                    return null;
                }

                // "moov"
                if (type0 == (byte)'m' && type1 == (byte)'o' && type2 == (byte)'o' && type3 == (byte)'v')
                {
                    return ScanMp4Boxes(stream, pos + headerSize, pos + boxSize, depth + 1);
                }

                // "mvhd"
                if (type0 == (byte)'m' && type1 == (byte)'v' && type2 == (byte)'h' && type3 == (byte)'d')
                {
                    return ReadMvhdDurationMs(stream, pos + headerSize, pos + boxSize);
                }

                pos += boxSize;
            }

            return null;
        }

        private static long? ReadMvhdDurationMs(Stream stream, long payloadStart, long boxEnd)
        {
            var available = boxEnd - payloadStart;
            if (available < 20)
            {
                return null;
            }

            Span<byte> buf = stackalloc byte[32];
            var toRead = (int)Math.Min(32, available);
            stream.Position = payloadStart;
            if (stream.Read(buf.Slice(0, toRead)) < toRead)
            {
                return null;
            }

            var version = buf[0];
            uint timescale;
            ulong duration;

            if (version == 1)
            {
                if (toRead < 32)
                {
                    return null;
                }

                timescale = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(20, 4));
                duration = BinaryPrimitives.ReadUInt64BigEndian(buf.Slice(24, 8));
            }
            else if (version == 0)
            {
                timescale = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(12, 4));
                duration = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(16, 4));
            }
            else
            {
                return null;
            }

            if (timescale == 0 || duration == 0 || duration == uint.MaxValue || duration == ulong.MaxValue)
            {
                return null;
            }

            var ms = (long)Math.Round(duration * 1000.0 / timescale);
            return ms > 0 ? ms : null;
        }

        internal static long? ProbeMkvDurationMs(Stream stream)
        {
            if (stream is null || !stream.CanRead || !stream.CanSeek || stream.Length < 32)
            {
                return null;
            }

            stream.Position = 0;

            // Verify EBML header ID (0x1A45DFA3).
            if (!TryReadEbmlId(stream, out var ebmlId) || ebmlId != 0x1A45DFA3)
            {
                return null;
            }

            if (!TryReadEbmlSize(stream, out var ebmlHeaderSize))
            {
                return null;
            }

            var segmentSearchStart = stream.Position + ebmlHeaderSize;
            if (segmentSearchStart >= stream.Length)
            {
                return null;
            }

            stream.Position = segmentSearchStart;

            // Locate Matroska Segment (0x18538067).
            while (stream.Position < stream.Length && stream.Position - segmentSearchStart < 1024 * 1024)
            {
                if (!TryReadEbmlId(stream, out var id) || !TryReadEbmlSize(stream, out var size))
                {
                    return null;
                }

                if (id == 0x18538067)
                {
                    return ScanMkvSegmentForInfo(stream, stream.Position, Math.Min(stream.Length, stream.Position + Math.Min(size, 16L * 1024 * 1024)));
                }

                if (size < 0 || stream.Position + size > stream.Length)
                {
                    return null;
                }

                stream.Position += size;
            }

            return null;
        }

        private static long? ScanMkvSegmentForInfo(Stream stream, long start, long scanLimit)
        {
            stream.Position = start;
            while (stream.Position < scanLimit)
            {
                if (!TryReadEbmlId(stream, out var id) || !TryReadEbmlSize(stream, out var size))
                {
                    return null;
                }

                var elemStart = stream.Position;

                // Info element (0x1549A966)
                if (id == 0x1549A966)
                {
                    var infoEnd = Math.Min(stream.Length, elemStart + size);
                    return ParseMkvInfoDurationMs(stream, elemStart, infoEnd);
                }

                // Stop once we hit Cluster (0x1F43B675) - Info is normally before media clusters.
                if (id == 0x1F43B675 || size < 0 || elemStart + size > stream.Length)
                {
                    return null;
                }

                stream.Position = elemStart + size;
            }

            return null;
        }

        private static long? ParseMkvInfoDurationMs(Stream stream, long start, long end)
        {
            long timestampScaleNs = 1_000_000; // Matroska default: 1ms per tick
            double? rawDuration = null;

            stream.Position = start;
            Span<byte> buf = stackalloc byte[8];

            while (stream.Position < end)
            {
                if (!TryReadEbmlId(stream, out var id) || !TryReadEbmlSize(stream, out var size))
                {
                    break;
                }

                var payloadPos = stream.Position;
                if (size < 0 || payloadPos + size > end)
                {
                    break;
                }

                // TimestampScale (0x2AD7B1) - unsigned int
                if (id == 0x2AD7B1 && size is >= 1 and <= 8)
                {
                    var len = (int)size;
                    if (stream.Read(buf.Slice(0, len)) == len)
                    {
                        long val = 0;
                        for (var i = 0; i < len; i++)
                        {
                            val = (val << 8) | buf[i];
                        }

                        if (val > 0)
                        {
                            timestampScaleNs = val;
                        }
                    }
                }
                else if (id == 0x4489 && (size == 4 || size == 8))
                {
                    // Duration (0x4489) - float32 or float64
                    var len = (int)size;
                    if (stream.Read(buf.Slice(0, len)) == len)
                    {
                        rawDuration = len == 4
                            ? BinaryPrimitives.ReadSingleBigEndian(buf.Slice(0, 4))
                            : BinaryPrimitives.ReadDoubleBigEndian(buf.Slice(0, 8));
                    }
                }

                stream.Position = payloadPos + size;
            }

            if (!rawDuration.HasValue || rawDuration.Value <= 0 || double.IsNaN(rawDuration.Value) || double.IsInfinity(rawDuration.Value))
            {
                return null;
            }

            var durationMs = (long)Math.Round(rawDuration.Value * timestampScaleNs / 1_000_000.0);
            return durationMs > 0 ? durationMs : null;
        }

        private static bool TryReadEbmlId(Stream stream, out uint id)
        {
            id = 0;
            var first = stream.ReadByte();
            if (first <= 0)
            {
                return false;
            }

            var length = 0;
            var mask = 0x80;
            for (var i = 1; i <= 4; i++)
            {
                if ((first & mask) != 0)
                {
                    length = i;
                    break;
                }

                mask >>= 1;
            }

            if (length == 0)
            {
                return false;
            }

            uint value = (uint)first;
            for (var i = 1; i < length; i++)
            {
                var next = stream.ReadByte();
                if (next < 0)
                {
                    return false;
                }

                value = (value << 8) | (uint)next;
            }

            id = value;
            return true;
        }

        private static bool TryReadEbmlSize(Stream stream, out long size)
        {
            size = 0;
            var first = stream.ReadByte();
            if (first <= 0)
            {
                return false;
            }

            var length = 0;
            var mask = 0x80;
            for (var i = 1; i <= 8; i++)
            {
                if ((first & mask) != 0)
                {
                    length = i;
                    break;
                }

                mask >>= 1;
            }

            if (length == 0)
            {
                return false;
            }

            long value = first & (mask - 1);
            var allOnes = value == (mask - 1);

            for (var i = 1; i < length; i++)
            {
                var next = stream.ReadByte();
                if (next < 0)
                {
                    return false;
                }

                if (next != 0xFF)
                {
                    allOnes = false;
                }

                value = (value << 8) | (uint)next;
            }

            // Unknown/indefinite Matroska Segment size (all 1s) -> bound to remaining stream length.
            if (allOnes)
            {
                size = Math.Max(0, stream.Length - stream.Position);
                return true;
            }

            size = value;
            return true;
        }
    }
}
