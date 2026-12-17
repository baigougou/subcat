using System;
using System.Collections.Generic;
using System.Globalization;
using Jellyfin.Plugin.SubtitleCat.Configuration;

namespace Jellyfin.Plugin.SubtitleCat.Util
{
    /// <summary>
    /// Maps between subtitlecat.com language codes/names, ISO 639-1, ISO 639-2/B
    /// (which Jellyfin uses, e.g. "chi", "ger", "fre"), and ISO 639-2/T (which
    /// .NET's CultureInfo returns, e.g. "zho", "deu", "fra").
    /// </summary>
    public static class LanguageMap
    {
        // ISO 639-2/B (bibliographic, used by Jellyfin) -> ISO 639-2/T (terminologic, used by .NET CultureInfo).
        private static readonly Dictionary<string, string> Iso6392BToT = new(StringComparer.OrdinalIgnoreCase)
        {
            ["alb"] = "sqi",
            ["arm"] = "hye",
            ["baq"] = "eus",
            ["bur"] = "mya",
            ["chi"] = "zho",
            ["cze"] = "ces",
            ["dut"] = "nld",
            ["fre"] = "fra",
            ["geo"] = "kat",
            ["ger"] = "deu",
            ["gre"] = "ell",
            ["ice"] = "isl",
            ["mac"] = "mkd",
            ["mao"] = "mri",
            ["may"] = "msa",
            ["per"] = "fas",
            ["rum"] = "ron",
            ["slo"] = "slk",
            ["tib"] = "bod",
            ["wel"] = "cym",
            // Common subtitle-file tags for Chinese and other languages.
            ["chs"] = "zho",
            ["cht"] = "zho",
            ["sc"] = "zho",
            ["tc"] = "zho",
            ["gb"] = "zho",
            ["big5"] = "zho",
            ["cn"] = "zho",
            ["zh-cn"] = "zho",
            ["zh-sg"] = "zho",
            ["zh-hans"] = "zho",
            ["zh-tw"] = "zho",
            ["zh-hk"] = "zho",
            ["zh-mo"] = "zho",
            ["zh-hant"] = "zho",
            ["jp"] = "jpn",
            ["kr"] = "kor",
            ["pb"] = "por",
            ["pob"] = "por",
        };

        // subtitlecat code -> a .NET-resolvable culture name to try first.
        private static readonly Dictionary<string, string> CultureOverrides = new(StringComparer.OrdinalIgnoreCase)
        {
            ["iw"] = "he",
            ["jw"] = "jv",
            ["zh-CN"] = "zh-Hans",
            ["zh-TW"] = "zh-Hant",
            ["zh-HK"] = "zh-Hant",
            ["zh-SG"] = "zh-Hans",
            ["pt"] = "pt-PT",
            ["pt-BR"] = "pt-BR",
            ["es-419"] = "es-MX",
            ["sr-ME"] = "sr-Latn-ME",
            ["sh"] = "sr-Latn",
            ["ny"] = "ny",
            ["tl"] = "fil",
        };

        // subtitlecat code -> ISO 639-2 code, for languages .NET's culture
        // table typically doesn't include at all.
        private static readonly Dictionary<string, string> ManualIso6392 = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ak"] = "aka",
            ["bem"] = "bem",
            ["bh"] = "bih",
            ["ceb"] = "ceb",
            ["chr"] = "chr",
            ["crs"] = "crp",
            ["ee"] = "ewe",
            ["gaa"] = "gaa",
            ["gn"] = "grn",
            ["ha"] = "hau",
            ["haw"] = "haw",
            ["hmn"] = "hmn",
            ["ia"] = "ina",
            ["ig"] = "ibo",
            ["kg"] = "kon",
            ["kri"] = "kri",
            ["loz"] = "loz",
            ["lua"] = "lua",
            ["mfe"] = "mfe",
            ["mo"] = "mol",
            ["ny"] = "nya",
            ["nyn"] = "nyn",
            ["pcm"] = "pcm",
            ["qu"] = "que",
            ["rn"] = "run",
            ["st"] = "sot",
            ["tn"] = "tsn",
            ["to"] = "ton",
            ["tum"] = "tum",
            ["tw"] = "twi",
            ["lg"] = "lug",
            ["ach"] = "ach",
            ["nso"] = "nso",
        };

        // Language names subtitlecat prints in "(translated from ...)" that
        // .NET's own culture table either names differently or does not carry
        // as a language at all.
        private static readonly Dictionary<string, string> EnglishNameOverrides = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Chinese Simplified"] = "zho",
            ["Chinese Traditional"] = "zho",
            ["Chinese (Simplified)"] = "zho",
            ["Chinese (Traditional)"] = "zho",
            ["Mandarin Chinese"] = "zho",
            ["Cantonese"] = "zho",
            ["Farsi"] = "fas",
            ["Tagalog"] = "fil",
            ["Cambodian"] = "khm",
            ["Hebrew"] = "heb",
            ["Indonesian"] = "ind",
            ["Javanese"] = "jav",
        };

        private static readonly Lazy<Dictionary<string, string>> EnglishNameToIso6392 =
            new(BuildEnglishNameMap);

        private static readonly Lazy<Dictionary<string, string>> ThreeLetterToCanonical =
            new(BuildThreeLetterMap);

        /// <summary>
        /// Resolves a subtitlecat language code, Jellyfin language code (ISO 639-1,
        /// ISO 639-2/B, or ISO 639-2/T), or common subtitle tag to a canonical
        /// ISO 639-2/T three-letter code (e.g. "chi" / "zh-CN" / "chs" -> "zho").
        /// Returns null if no mapping could be determined.
        /// </summary>
        public static string? ToThreeLetter(string? code)
        {
            if (string.IsNullOrWhiteSpace(code))
            {
                return null;
            }

            var normalized = code.Trim().Replace('_', '-');

            if (Iso6392BToT.TryGetValue(normalized, out var mappedB))
            {
                return mappedB;
            }

            if (ThreeLetterToCanonical.Value.TryGetValue(normalized, out var knownThree))
            {
                return knownThree;
            }

            var candidate = CultureOverrides.TryGetValue(normalized, out var overrideName)
                ? overrideName
                : normalized;

            try
            {
                var culture = CultureInfo.GetCultureInfo(candidate);
                if (!string.IsNullOrWhiteSpace(culture.ThreeLetterISOLanguageName)
                    && culture.ThreeLetterISOLanguageName.Length == 3
                    && !string.Equals(culture.ThreeLetterISOLanguageName, "ivl", StringComparison.OrdinalIgnoreCase))
                {
                    return NormalizeToCanonicalThreeLetter(culture.ThreeLetterISOLanguageName);
                }
            }
            catch (CultureNotFoundException)
            {
                // fall through
            }

            if (ManualIso6392.TryGetValue(normalized, out var manual))
            {
                return manual;
            }

            // Try bare language subtag for regional tags like "en-US" or "fr-CA".
            var dash = normalized.IndexOf('-');
            if (dash > 0)
            {
                return ToThreeLetter(normalized.Substring(0, dash));
            }

            return null;
        }

        /// <summary>
        /// Resolves the language string that should be returned to Jellyfin on
        /// RemoteSubtitleInfo.ThreeLetterISOLanguageName and SubtitleResponse.Language.
        ///
        /// Crucially, when Jellyfin asked for a specific language (e.g. "chi"),
        /// we echo that exact requested code back instead of replacing it with
        /// .NET's ISO 639-2/T equivalent ("zho"). Jellyfin's SubtitleDownloader
        /// compares existing subtitle tracks against the requested language string
        /// verbatim, so returning "zho" for a "chi" request caused Jellyfin to
        /// think Chinese was still missing and re-download .zho.0/.1/.2.srt files
        /// on every scheduled run.
        /// </summary>
        public static string ResolveOutputLanguage(string subtitleCatCode, string? requestedLanguage)
        {
            if (!string.IsNullOrWhiteSpace(requestedLanguage))
            {
                var sanitized = requestedLanguage.Trim().ToLowerInvariant();
                if (sanitized.IndexOfAny(new[] { '/', '\\', ':' }) < 0)
                {
                    return sanitized;
                }
            }

            return ToThreeLetter(subtitleCatCode) ?? subtitleCatCode.Trim().ToLowerInvariant();
        }

        /// <summary>
        /// Returns true if two language codes or subtitle tags denote the same
        /// language (for example "chi" and "zho", "zh-CN" and "chs", "ger" and "deu").
        /// </summary>
        public static bool AreEquivalent(string? left, string? right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            {
                return false;
            }

            var normLeft = left.Trim().Replace('_', '-');
            var normRight = right.Trim().Replace('_', '-');

            if (string.Equals(normLeft, normRight, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var threeLeft = ToThreeLetter(normLeft);
            var threeRight = ToThreeLetter(normRight);
            return threeLeft is not null
                   && threeRight is not null
                   && string.Equals(threeLeft, threeRight, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Returns true if the given subtitlecat language code corresponds to
        /// the language Jellyfin is asking for, respecting explicit Simplified /
        /// Traditional Chinese requests (such as "zh-tw" or "zh-cn") as well as
        /// ISO 639-2/B codes like "chi", "ger", "fre".
        /// </summary>
        public static bool Matches(string subtitleCatCode, string? requested, string? requestedTwoLetter = null)
        {
            if (string.IsNullOrWhiteSpace(requested) && string.IsNullOrWhiteSpace(requestedTwoLetter))
            {
                return false;
            }

            var languageMatched = (!string.IsNullOrWhiteSpace(requested) && AreEquivalent(subtitleCatCode, requested))
                                  || (!string.IsNullOrWhiteSpace(requestedTwoLetter) && AreEquivalent(subtitleCatCode, requestedTwoLetter));
            if (!languageMatched)
            {
                return false;
            }

            // If Jellyfin explicitly asked for a Chinese script (e.g. zh-TW or zh-CN),
            // do not match the opposite script.
            var requestedScript = DetectChineseScript(requested);
            var candidateScript = DetectChineseScript(subtitleCatCode);
            if (requestedScript != ChineseScript.None
                && candidateScript != ChineseScript.None
                && requestedScript != candidateScript)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Returns true if a subtitlecat language code is allowed under the
        /// configured Chinese script preference. Explicit script requests
        /// (like "zh-tw" or "zh-cn") bypass this filter because Matches() already
        /// enforced the requested script.
        /// </summary>
        public static bool AllowedByChinesePreference(string subtitleCatCode, string? requestedLanguage, ChineseVariant preference)
        {
            if (!IsChineseCode(subtitleCatCode))
            {
                return true;
            }

            if (DetectChineseScript(requestedLanguage) != ChineseScript.None)
            {
                return true;
            }

            var script = DetectChineseScript(subtitleCatCode);
            return preference switch
            {
                ChineseVariant.SimplifiedOnly => script != ChineseScript.Traditional,
                ChineseVariant.TraditionalOnly => script != ChineseScript.Simplified,
                _ => true,
            };
        }

        /// <summary>
        /// Lower numbers are preferred when ordering multiple matching language
        /// entries from the same detail page (e.g. zh-CN vs zh-TW).
        /// </summary>
        public static int ChinesePreferenceOrder(string subtitleCatCode, string? requestedLanguage, ChineseVariant preference)
        {
            if (!IsChineseCode(subtitleCatCode))
            {
                return 0;
            }

            var script = DetectChineseScript(subtitleCatCode);
            var requestedScript = DetectChineseScript(requestedLanguage);

            if (requestedScript == ChineseScript.Simplified)
            {
                return script == ChineseScript.Simplified ? 0 : 1;
            }

            if (requestedScript == ChineseScript.Traditional)
            {
                return script == ChineseScript.Traditional ? 0 : 1;
            }

            return preference switch
            {
                ChineseVariant.PreferSimplified or ChineseVariant.SimplifiedOnly => script switch
                {
                    ChineseScript.Simplified => 0,
                    ChineseScript.None => 1,
                    _ => 2,
                },
                ChineseVariant.PreferTraditional or ChineseVariant.TraditionalOnly => script switch
                {
                    ChineseScript.Traditional => 0,
                    ChineseScript.None => 1,
                    _ => 2,
                },
                _ => 0,
            };
        }

        /// <summary>
        /// Resolves the English language name subtitlecat appends to a search
        /// row - the "Chinese" of "(translated from Chinese)" - to a canonical
        /// ISO 639-2/T three-letter code.
        /// </summary>
        public static string? ToThreeLetterFromEnglishName(string? englishName)
        {
            if (string.IsNullOrWhiteSpace(englishName))
            {
                return null;
            }

            var name = englishName.Trim();
            if (EnglishNameToIso6392.Value.TryGetValue(name, out var three))
            {
                return NormalizeToCanonicalThreeLetter(three);
            }

            // "Chinese (Simplified)" and friends: fall back to the bare name.
            var bracket = name.IndexOf('(');
            if (bracket > 0
                && EnglishNameToIso6392.Value.TryGetValue(name.Substring(0, bracket).Trim(), out var baseThree))
            {
                return NormalizeToCanonicalThreeLetter(baseThree);
            }

            return null;
        }

        /// <summary>
        /// Returns true when a subtitlecat source-language name ("Chinese")
        /// denotes the same language Jellyfin asked for (including ISO 639-2/B
        /// codes such as "chi", "ger", "fre").
        /// </summary>
        public static bool EnglishNameMatches(string? englishName, string? requested, string? requestedTwoLetter = null)
        {
            if (string.IsNullOrWhiteSpace(englishName)
                || (string.IsNullOrWhiteSpace(requested) && string.IsNullOrWhiteSpace(requestedTwoLetter)))
            {
                return false;
            }

            var three = ToThreeLetterFromEnglishName(englishName);
            if (three is null)
            {
                return false;
            }

            return (!string.IsNullOrWhiteSpace(requested) && AreEquivalent(three, requested))
                   || (!string.IsNullOrWhiteSpace(requestedTwoLetter) && AreEquivalent(three, requestedTwoLetter));
        }

        /// <summary>
        /// Detects whether a language tag explicitly identifies Simplified or
        /// Traditional Chinese.
        /// </summary>
        internal static ChineseScript DetectChineseScript(string? code)
        {
            if (string.IsNullOrWhiteSpace(code))
            {
                return ChineseScript.None;
            }

            var normalized = code.Trim().Replace('_', '-').ToLowerInvariant();
            return normalized switch
            {
                "zh-cn" or "zh-sg" or "zh-hans" or "chs" or "sc" or "gb" or "cn" => ChineseScript.Simplified,
                "zh-tw" or "zh-hk" or "zh-mo" or "zh-hant" or "cht" or "tc" or "big5" => ChineseScript.Traditional,
                _ when normalized.Contains("hans", StringComparison.Ordinal) => ChineseScript.Simplified,
                _ when normalized.Contains("hant", StringComparison.Ordinal) => ChineseScript.Traditional,
                _ => ChineseScript.None,
            };
        }

        internal static bool IsChineseCode(string? code)
        {
            return string.Equals(ToThreeLetter(code), "zho", StringComparison.OrdinalIgnoreCase);
        }

        internal enum ChineseScript
        {
            None,
            Simplified,
            Traditional,
        }

        private static string NormalizeToCanonicalThreeLetter(string three)
        {
            var trimmed = three.Trim().ToLowerInvariant();
            return Iso6392BToT.TryGetValue(trimmed, out var canonical) ? canonical : trimmed;
        }

        private static Dictionary<string, string> BuildEnglishNameMap()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            AddCultureNames(map, CultureInfo.GetCultures(CultureTypes.NeutralCultures));
            AddCultureNames(map, CultureInfo.GetCultures(CultureTypes.AllCultures));

            foreach (var pair in EnglishNameOverrides)
            {
                map[pair.Key] = pair.Value;
            }

            return map;
        }

        private static void AddCultureNames(Dictionary<string, string> map, CultureInfo[] cultures)
        {
            foreach (var culture in cultures)
            {
                var three = culture.ThreeLetterISOLanguageName;
                if (string.IsNullOrWhiteSpace(three) || three.Length != 3)
                {
                    continue;
                }

                var canonical = NormalizeToCanonicalThreeLetter(three);
                var english = culture.EnglishName;
                if (string.IsNullOrWhiteSpace(english))
                {
                    continue;
                }

                AddCultureName(map, english, canonical);

                var bracket = english.IndexOf('(');
                if (bracket > 0)
                {
                    AddCultureName(map, english.Substring(0, bracket).Trim(), canonical);
                }
            }
        }

        private static void AddCultureName(Dictionary<string, string> map, string name, string three)
        {
            if (string.IsNullOrWhiteSpace(name) || map.ContainsKey(name))
            {
                return;
            }

            map[name] = three;
        }

        private static Dictionary<string, string> BuildThreeLetterMap()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var culture in CultureInfo.GetCultures(CultureTypes.AllCultures))
            {
                var three = culture.ThreeLetterISOLanguageName;
                if (string.IsNullOrWhiteSpace(three) || three.Length != 3
                    || string.Equals(three, "ivl", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var canonical = NormalizeToCanonicalThreeLetter(three);
                map.TryAdd(three, canonical);
            }

            foreach (var pair in Iso6392BToT)
            {
                map[pair.Key] = pair.Value;
                map.TryAdd(pair.Value, pair.Value);
            }

            foreach (var pair in ManualIso6392)
            {
                map.TryAdd(pair.Value, pair.Value);
            }

            return map;
        }
    }
}
