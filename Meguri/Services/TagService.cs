using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Meguri.Data;
using Meguri.Models;

namespace Meguri.Services {
    public interface ITagService {
        Task<List<Tag>> GetOrCreateTagsAsync(IEnumerable<string> tagTexts, string? userId, string? languageCode = null);
        Task<List<TagConcept>> GetOrCreateTagConceptsAsync(IEnumerable<string> tagTexts, string? userId, string? languageCode = null);
        Task<List<TagSearchDto>> SearchTagsAsync(string query, int maxResults = 10);
    }

    public class TagSearchDto {
        public long ConceptId { get; set; }
        public string Text { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
    }

    public class TagService : ITagService {
        private readonly ApplicationDbContext _context;

        public TagService(ApplicationDbContext context) {
            _context = context;
        }

        private static string ResolveLanguageCode(string? languageCode) {
            if (!string.IsNullOrWhiteSpace(languageCode)) {
                return languageCode.Contains('-') ? languageCode.Split('-')[0].ToLowerInvariant() : languageCode.ToLowerInvariant();
            }
            var current = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            return string.IsNullOrWhiteSpace(current) || current == "iv" ? "ja" : current.ToLowerInvariant();
        }

        public async Task<List<Tag>> GetOrCreateTagsAsync(IEnumerable<string> tagTexts, string? userId, string? languageCode = null) {
            var resolvedLanguageCode = ResolveLanguageCode(languageCode);
            var distinctTags = tagTexts
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .ToList();

            var result = new List<Tag>();

            foreach (var text in distinctTags) {
                var normalized = text.ToLowerInvariant();

                // 既存のタグを検索
                var existingTag = await _context.Tags
                    .Include(t => t.TagConcept)
                    .FirstOrDefaultAsync(t => t.NormalizedText == normalized);

                if (existingTag != null) {
                    result.Add(existingTag);
                } else {
                    // 新規シソーラス概念とタグを作成
                    var concept = new TagConcept {
                        Category = "general",
                        UserId = userId,
                        CreatedAt = DateTimeOffset.UtcNow
                    };
                    _context.TagConcepts.Add(concept);
                    await _context.SaveChangesAsync();

                    var tag = new Tag {
                        TagConceptId = concept.Id,
                        TagConcept = concept,
                        TagText = text,
                        NormalizedText = normalized,
                        LanguageCode = resolvedLanguageCode,
                        IsCanonical = true
                    };
                    _context.Tags.Add(tag);
                    await _context.SaveChangesAsync();

                    result.Add(tag);
                }
            }

            return result;
        }

        public async Task<List<TagConcept>> GetOrCreateTagConceptsAsync(IEnumerable<string> tagTexts, string? userId, string? languageCode = null) {
            var tags = await GetOrCreateTagsAsync(tagTexts, userId, languageCode);
            return tags
                .Select(t => t.TagConcept)
                .GroupBy(tc => tc.Id)
                .Select(g => g.First())
                .ToList();
        }

        public async Task<List<TagSearchDto>> SearchTagsAsync(string query, int maxResults = 10) {
            if (string.IsNullOrWhiteSpace(query)) {
                return new List<TagSearchDto>();
            }

            var trimmedQuery = query.Trim();
            var normalized = trimmedQuery.ToLowerInvariant();
            var currentLanguage = ResolveLanguageCode(null);

            var matchedTags = await _context.Tags
                .AsNoTracking()
                .Include(t => t.TagConcept)
                    .ThenInclude(tc => tc.Tags)
                .Where(t => t.NormalizedText.Contains(normalized) || t.TagText.Contains(trimmedQuery))
                .OrderByDescending(t => t.LanguageCode == currentLanguage)
                .ThenByDescending(t => t.IsCanonical)
                .Take(maxResults * 3)
                .ToListAsync();

            return matchedTags
                .GroupBy(t => t.TagConceptId)
                .Take(maxResults)
                .Select(g => {
                    var first = g.First();
                    return new TagSearchDto {
                        ConceptId = first.TagConceptId,
                        Text = first.TagConcept.GetPrimaryTagText(first.TagText),
                        Category = first.TagConcept.Category
                    };
                })
                .ToList();
        }
    }
}
