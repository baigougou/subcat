using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.SubtitleCat.Providers
{
    /// <summary>
    /// One subtitle entry returned by Xunlei's subtitle oracle API.
    /// </summary>
    internal sealed class ThunderSubtitleItem
    {
        public required string Url { get; init; }

        public required string Format { get; init; }

        public required string Name { get; init; }

        public IReadOnlyList<string> Languages { get; init; } = Array.Empty<string>();

        public double Score { get; init; }

        public double FingerprintScore { get; init; }

        public string? ExtraName { get; init; }

        public long DurationMs { get; init; }

        /// <summary>Gets a value indicating whether this result came from an exact video CID hash lookup.</summary>
        public bool IsCidMatch { get; init; }
    }
}
