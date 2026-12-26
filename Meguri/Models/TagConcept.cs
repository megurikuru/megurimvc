#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq;

// タグの概念（実体・カテゴリ）を表すクラス
namespace Meguri.Models {
    public class TagConcept {
        public long Id { get; set; }
        public string Category { get; set; } = "general";

        [MaxLength(200)]
        public string? Description { get; set; }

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

        // 区別メモまたはシソーラス関係から区別用ヒント文字列を取得
        public string? GetDisambiguationHint(string? primaryTagText = null, string? culture = null) {
            if (!string.IsNullOrWhiteSpace(Description)) {
                return Description.Trim();
            }

            if (SubjectRelationships != null) {
                var broader = SubjectRelationships
                    .Where(r => r.Predicate == "broader" && r.ObjectConcept != null)
                    .Select(r => r.ObjectConcept.GetPrimaryTagTextOrNull(culture))
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Distinct(StringComparer.Ordinal)
                    .Take(2)
                    .ToList();
                if (broader.Count > 0) {
                    return $"↑ {string.Join(", ", broader)}";
                }
            }

            var related = new List<string>();
            if (SubjectRelationships != null) {
                related.AddRange(SubjectRelationships
                    .Where(r => r.Predicate == "related" && r.ObjectConcept != null)
                    .Select(r => r.ObjectConcept.GetPrimaryTagTextOrNull(culture))
                    .Where(t => !string.IsNullOrWhiteSpace(t))!);
            }
            if (ObjectRelationships != null) {
                related.AddRange(ObjectRelationships
                    .Where(r => r.Predicate == "related" && r.SubjectConcept != null)
                    .Select(r => r.SubjectConcept.GetPrimaryTagTextOrNull(culture))
                    .Where(t => !string.IsNullOrWhiteSpace(t))!);
            }
            var distinctRelated = related.Distinct(StringComparer.Ordinal).Take(2).ToList();
            if (distinctRelated.Count > 0) {
                return $"↔ {string.Join(", ", distinctRelated)}";
            }

            if (Tags != null && Tags.Count > 1) {
                var resolvedPrimary = primaryTagText ?? GetPrimaryTagTextOrNull(culture);
                var targetLanguage = string.IsNullOrWhiteSpace(culture)
                    ? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName
                    : (culture.Contains('-') ? culture.Split('-')[0] : culture);

                var synonyms = Tags
                    .Where(t => !string.Equals(t.TagText, resolvedPrimary, StringComparison.Ordinal))
                    .OrderByDescending(t => string.Equals(t.LanguageCode, targetLanguage, StringComparison.OrdinalIgnoreCase))
                    .Select(t => t.TagText)
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Distinct(StringComparer.Ordinal)
                    .Take(2)
                    .ToList();
                if (synonyms.Count > 0) {
                    return $"= {string.Join(", ", synonyms)}";
                }
            }

            return null;
        }
    }
}
