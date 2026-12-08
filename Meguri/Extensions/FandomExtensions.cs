using System;
using System.Globalization;
using System.Linq;
using Meguri.Models;

namespace Meguri.Extensions {

    // Fandom のカルチャ別表示名を取得するための拡張メソッド
    public static class FandomExtensions {

        // 現在のUIカルチャ（または指定されたカルチャ）に対応する界隈名を取得します。
        // 該当する翻訳が存在しない場合は Fandom.Name にフォールバックします。
        public static string GetLocalizedName(this Fandom? fandom, string? culture = null) {
            if (fandom == null) {
                return string.Empty;
            }

            if (fandom.Translations == null || fandom.Translations.Count == 0) {
                return fandom.Name;
            }

            var targetCulture = culture ?? CultureInfo.CurrentUICulture.Name;
            var twoLetterCulture = string.IsNullOrEmpty(culture)
                ? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName
                : (culture.Contains('-') ? culture.Split('-')[0] : culture);

            var translation = fandom.Translations.FirstOrDefault(t =>
                string.Equals(t.Culture, targetCulture, StringComparison.OrdinalIgnoreCase))
                ?? fandom.Translations.FirstOrDefault(t =>
                    string.Equals(t.Culture, twoLetterCulture, StringComparison.OrdinalIgnoreCase));

            return string.IsNullOrWhiteSpace(translation?.Name) ? fandom.Name : translation.Name;
        }
    }
}
