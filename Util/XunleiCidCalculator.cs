using System;
using System.IO;
using System.Security.Cryptography;

namespace Jellyfin.Plugin.SubtitleCat.Util
{
    /// <summary>
    /// Computes Xunlei (Thunder) video CID hashes for exact file-fingerprint
    /// subtitle matching against Xunlei's subtitle oracle API.
    ///
    /// Algorithm:
    /// - Files smaller than 0xF000 (61,440) bytes: SHA-1 of the entire file.
    /// - Larger files: SHA-1 of three 0x5000 (20,480) byte slices taken at
    ///   offset 0, offset (fileSize / 3), and offset (fileSize - 0x5000).
    /// </summary>
    internal static class XunleiCidCalculator
    {
        internal const int BlockSize = 0x5000; // 20 KB
        internal const int SmallFileThreshold = BlockSize * 3; // 0xF000 = 60 KB

        public static string? Calculate(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return null;
            }

            try
            {
                if (!File.Exists(filePath))
                {
                    return null;
                }

                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return Calculate(stream);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                return null;
            }
        }

        public static string? Calculate(Stream stream)
        {
            if (stream is null || !stream.CanRead || !stream.CanSeek)
            {
                return null;
            }

            var length = stream.Length;
            if (length <= 0)
            {
                return null;
            }

            if (length < SmallFileThreshold)
            {
                stream.Position = 0;
                var smallBuffer = new byte[length];
                stream.ReadExactly(smallBuffer, 0, (int)length);
                return Convert.ToHexString(SHA1.HashData(smallBuffer));
            }

            var sample = new byte[SmallFileThreshold];

            stream.Position = 0;
            stream.ReadExactly(sample, 0, BlockSize);

            stream.Position = length / 3;
            stream.ReadExactly(sample, BlockSize, BlockSize);

            stream.Position = length - BlockSize;
            stream.ReadExactly(sample, BlockSize * 2, BlockSize);

            return Convert.ToHexString(SHA1.HashData(sample));
        }
    }
}
