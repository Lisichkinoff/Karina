using System;

namespace Morror
{
    internal static class Localization
    {
        internal const string Russian = "ru";
        internal const string English = "en";
        internal const string SettingsKey = "Language";

        internal static string Language = Russian;

        internal static string Normalize(string language)
        {
            return string.Equals(language, English, StringComparison.OrdinalIgnoreCase) ? English : Russian;
        }

        internal static string Text(string russian)
        {
            string english;
            return Language == English && EnglishStrings.Values.TryGetValue(russian, out english) ? english : russian;
        }
    }
}
