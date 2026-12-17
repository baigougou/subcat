using Jellyfin.Plugin.SubtitleCat.Configuration;
using Jellyfin.Plugin.SubtitleCat.Util;
using Xunit;

namespace Jellyfin.Plugin.SubtitleCat.Tests
{
    public class LanguageMapTests
    {
        [Theory]
        [InlineData("zh-CN", "chi", true)]
        [InlineData("zh-TW", "chi", true)]
        [InlineData("zh-CN", "zho", true)]
        [InlineData("zh-CN", "zh", true)]
        [InlineData("zh-CN", "zh-cn", true)]
        [InlineData("zh-TW", "zh-cn", false)]
        [InlineData("zh-TW", "zh-tw", true)]
        [InlineData("zh-CN", "zh-tw", false)]
        [InlineData("de", "ger", true)]
        [InlineData("fr", "fre", true)]
        [InlineData("nl", "dut", true)]
        [InlineData("cs", "cze", true)]
        [InlineData("en", "chi", false)]
        public void Matches_HandlesIso6392BAndChineseScripts(string subtitleCatCode, string requested, bool expected)
        {
            Assert.Equal(expected, LanguageMap.Matches(subtitleCatCode, requested));
        }

        [Theory]
        [InlineData("Chinese", "chi", true)]
        [InlineData("Chinese", "zho", true)]
        [InlineData("Chinese", "zh", true)]
        [InlineData("Chinese (Simplified)", "chi", true)]
        [InlineData("Chinese Traditional", "chi", true)]
        [InlineData("German", "ger", true)]
        [InlineData("French", "fre", true)]
        [InlineData("English", "chi", false)]
        public void EnglishNameMatches_RecognizesIso6392B(string englishName, string requested, bool expected)
        {
            Assert.Equal(expected, LanguageMap.EnglishNameMatches(englishName, requested));
        }

        [Fact]
        public void ResolveOutputLanguage_PreservesRequestedIso6392BCode()
        {
            // Returning "chi" when Jellyfin asked for "chi" prevents the .zho.0/.1/.2 duplicate loop.
            Assert.Equal("chi", LanguageMap.ResolveOutputLanguage("zh-CN", "chi"));
            Assert.Equal("zho", LanguageMap.ResolveOutputLanguage("zh-CN", "zho"));
            Assert.Equal("ger", LanguageMap.ResolveOutputLanguage("de", "ger"));
            Assert.Equal("zho", LanguageMap.ResolveOutputLanguage("zh-CN", null));
        }

        [Fact]
        public void ChineseVariantPreference_OrdersAndFiltersSimplifiedVsTraditional()
        {
            Assert.True(LanguageMap.AllowedByChinesePreference("zh-CN", "chi", ChineseVariant.SimplifiedOnly));
            Assert.False(LanguageMap.AllowedByChinesePreference("zh-TW", "chi", ChineseVariant.SimplifiedOnly));
            Assert.True(LanguageMap.AllowedByChinesePreference("zh-TW", "chi", ChineseVariant.TraditionalOnly));
            Assert.False(LanguageMap.AllowedByChinesePreference("zh-CN", "chi", ChineseVariant.TraditionalOnly));

            // Explicit zh-tw request overrides SimplifiedOnly preference.
            Assert.True(LanguageMap.AllowedByChinesePreference("zh-TW", "zh-tw", ChineseVariant.SimplifiedOnly));

            var simplifiedOrder = LanguageMap.ChinesePreferenceOrder("zh-CN", "chi", ChineseVariant.PreferSimplified);
            var traditionalOrder = LanguageMap.ChinesePreferenceOrder("zh-TW", "chi", ChineseVariant.PreferSimplified);
            Assert.True(simplifiedOrder < traditionalOrder);
        }
    }
}
