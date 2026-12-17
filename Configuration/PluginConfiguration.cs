using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.SubtitleCat.Configuration
{
    /// <summary>
    /// Preference for Simplified vs. Traditional Chinese when Jellyfin requests
    /// generic Chinese ("chi", "zho", "zh").
    /// </summary>
    public enum ChineseVariant
    {
        /// <summary>Accept both Simplified and Traditional in site order.</summary>
        Any = 0,

        /// <summary>Prefer Simplified (zh-CN), falling back to Traditional (zh-TW).</summary>
        PreferSimplified = 1,

        /// <summary>Only accept Simplified Chinese (zh-CN).</summary>
        SimplifiedOnly = 2,

        /// <summary>Prefer Traditional (zh-TW), falling back to Simplified (zh-CN).</summary>
        PreferTraditional = 3,

        /// <summary>Only accept Traditional Chinese (zh-TW).</summary>
        TraditionalOnly = 4,
    }

    /// <summary>
    /// Configuration for the SubtitleCat plugin.
    /// SubtitleCat needs no account/API key, so this is intentionally small.
    /// </summary>
    public class PluginConfiguration : BasePluginConfiguration
    {
        /// <summary>
        /// Gets or sets the maximum number of candidate titles (search result rows)
        /// to open and inspect on subtitlecat.com per search. Keep this low to avoid
        /// hammering the upstream site; raise it only if you're missing matches for
        /// titles with ambiguous names.
        /// </summary>
        public int MaxCandidates { get; set; } = 5;

        /// <summary>
        /// Gets or sets the per-request timeout, in seconds, for calls to subtitlecat.com.
        /// </summary>
        public int RequestTimeoutSeconds { get; set; } = 15;

        /// <summary>
        /// Gets or sets how many subtitle rows may be offered per language during
        /// manual searches. Automated subtitle downloads always return at most one
        /// best-ranked match per language so Jellyfin does not accumulate
        /// .0/.1/.2 duplicates next to the video.
        /// </summary>
        public int MaxPerLanguage { get; set; } = 1;

        /// <summary>
        /// Gets or sets a value indicating whether rows the site's users have
        /// rated down ("Rated bad by users") are discarded before ranking.
        /// </summary>
        public bool ExcludeBadlyRated { get; set; } = true;

        /// <summary>
        /// Gets or sets a value indicating whether a result whose *source*
        /// language is the language being requested is preferred over one that
        /// was machine-translated into it.
        ///
        /// subtitlecat labels every search row with the language it was
        /// translated from. A row sourced from the requested language is the
        /// human-made original; a row sourced from any other language has been
        /// run through a translator, which is what leaves the &lt;b&gt; markup
        /// and half-translated lines behind. Rows with no label are unaffected,
        /// and a title that has no original in the requested language still
        /// falls back to its best translation.
        /// </summary>
        public bool PreferRequestedLanguageAsSource { get; set; } = true;

        /// <summary>
        /// Gets or sets a value indicating whether a result row must match the
        /// searched title's distinctive words (and exact media code / episode
        /// number when applicable) in order to be considered.
        /// </summary>
        public bool RequireTitleTokenMatch { get; set; } = true;

        /// <summary>
        /// Gets or sets a value indicating whether automated subtitle searches
        /// should skip items that already have an equivalent-language external
        /// subtitle next to the video (or were just downloaded in this session).
        /// Manual searches from Jellyfin's "Edit subtitles" UI are never skipped.
        /// </summary>
        public bool SkipIfSubtitleExists { get; set; } = true;

        /// <summary>
        /// Gets or sets which Chinese script variant to prefer when Jellyfin
        /// requests generic Chinese ("chi" / "zho" / "zh"). Explicit script
        /// requests (such as "zh-TW" or "zh-CN") always honor the request.
        /// </summary>
        public ChineseVariant ChineseVariantPreference { get; set; } = ChineseVariant.PreferSimplified;

        /// <summary>
        /// Gets or sets a value indicating whether the Thunder (Xunlei) subtitle
        /// source (CID hash + name search) is enabled.
        /// </summary>
        public bool EnableThunder { get; set; } = true;

        /// <summary>
        /// Gets or sets a value indicating whether the SubtitleCat subtitle
        /// source is enabled.
        /// </summary>
        public bool EnableSubtitleCat { get; set; } = true;

        /// <summary>
        /// Gets or sets a value indicating whether media-code extraction may
        /// fall back to the immediate parent folder name when the video filename
        /// itself does not contain a code (e.g. "ABW-108-UC/1.mp4").
        /// </summary>
        public bool AllowParentFolderCodeFallback { get; set; } = true;

        /// <summary>
        /// Gets or sets a value indicating whether automated Chinese subtitle
        /// downloads should skip files carrying hardcoded-Chinese filename markers
        /// such as "-C", "-UC", or "-CH". Manual UI searches are never skipped.
        /// </summary>
        public bool SkipHardcodedChineseSuffixes { get; set; } = false;
    }
}
