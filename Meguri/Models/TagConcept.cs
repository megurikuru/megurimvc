using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

// タグの概念（実体・カテゴリ）を表すクラス
namespace Meguri.Models {
    public class TagConcept {
        public long Id { get; set; }
        public string Category { get; set; } = "general";
        public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

        // 所有者（作成者）
        public string? UserId { get; set; }
        public virtual ApplicationUser? User { get; set; }

        // ナビゲーションプロパティ
        public virtual ICollection<Tag> Tags { get; set; } = new List<Tag>();
        public virtual ICollection<TagRelationship> SubjectRelationships { get; set; } = new List<TagRelationship>();
        public virtual ICollection<TagRelationship> ObjectRelationships { get; set; } = new List<TagRelationship>();
        public virtual ICollection<PostTag> PostTags { get; set; } = new List<PostTag>();
        public virtual ICollection<ImageTag> ImageTags { get; set; } = new List<ImageTag>();

        // 代表タグ名（現在のUIカルチャ・IsCanonical=true 優先）を取得
        public string? GetPrimaryTagTextOrNull(string? culture = null) {
            if (Tags == null || Tags.Count == 0) {
                return null;
            }

            var targetLanguage = string.IsNullOrWhiteSpace(culture)
                ? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName
                : (culture.Contains('-') ? culture.Split('-')[0] : culture);

            return Tags.FirstOrDefault(t => string.Equals(t.LanguageCode, targetLanguage, StringComparison.OrdinalIgnoreCase) && t.IsCanonical)?.TagText
                ?? Tags.FirstOrDefault(t => string.Equals(t.LanguageCode, targetLanguage, StringComparison.OrdinalIgnoreCase))?.TagText
                ?? Tags.FirstOrDefault(t => t.IsCanonical)?.TagText
                ?? Tags.FirstOrDefault()?.TagText;
        }

        public string GetPrimaryTagText(string? fallback = null, string? culture = null) {
            return GetPrimaryTagTextOrNull(culture) ?? fallback ?? $"Concept#{Id}";
        }
    }
}
