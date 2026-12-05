using System;
using System.Collections.Generic;
using System.Globalization;

namespace Futools;

internal static class WindowsVoiceLanguage
{
    internal static int Choose(IReadOnlyList<CultureInfo> languages, CultureInfo ui, CultureInfo format)
    {
        var preferred = new[] { ui, format, CultureInfo.GetCultureInfo("zh-CN"), CultureInfo.GetCultureInfo("en-US") };
        foreach (var culture in preferred)
        {
            if (culture.Equals(CultureInfo.InvariantCulture)) continue;
            var group = culture.IsNeutralCulture ? culture : culture.Parent;
            var bestIndex = -1;
            var bestRank = 0;
            for (var index = 0; index < languages.Count; index++)
            {
                var language = languages[index];
                if (language.Equals(culture)) return index;
                if (language.TwoLetterISOLanguageName != culture.TwoLetterISOLanguageName) continue;
                var rank = language.Equals(group) || language.Parent.Equals(group) ? 2 : 1;
                if (rank <= bestRank) continue;
                bestRank = rank;
                bestIndex = index;
            }
            if (bestIndex >= 0) return bestIndex;
        }
        return languages.Count > 0 ? 0 : -1;
    }
}
