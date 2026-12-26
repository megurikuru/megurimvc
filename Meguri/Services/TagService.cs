#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Meguri.Data;
using Meguri.Models;

namespace Meguri.Services {
    public class TagInputItem {
        public string Text { get; set; } = string.Empty;
        public long? ConceptId { get; set; }
        public bool CreateNewConcept { get; set; }
        public string? Description { get; set; }
    }

    public interface ITagService {
        Task<List<Tag>> ResolveOrCreateTagsAsync(IEnumerable<TagInputItem> items, string? userId, int? fandomId = null, string? languageCode = null);
        Task<List<Tag>> GetOrCreateTagsAsync(IEnumerable<string> tagTexts, string? userId, string? languageCode = null, int? fandomId = null);
        Task<List<TagConcept>> GetOrCreateTagConceptsAsync(IEnumerable<string> tagTexts, string? userId, string? languageCode = null, int? fandomId = null);
        Task<List<TagSearchDto>> SearchTagsAsync(string query, int maxResults = 10, int? fandomId = null);
        Task<int> PurgeInvalidPlaceholderTagsAsync();
    }

    public class TagSearchDto {
        public long ConceptId { get; set; }
        public string Text { get; set; } = string.Empty;
        public string? MatchedSynonym { get; set; }
        public string Category { get; set; } = string.Empty;
        public string? Description { get; set; }
        public string? Hint { get; set; }
        public int UsageCount { get; set; }
        public bool ExactMatch { get; set; }
    }

    public class TagService : ITagService {
        private const int MaxTagsPerTarget = 10;
        private const int MaxDescriptionLength = 200;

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

        private static string? NormalizeDescription(string? description) {
            if (string.IsNullOrWhiteSpace(description)) {
                return null;
            }
            var trimmed = description.Trim();
            return trimmed.Length > MaxDescriptionLength ? trimmed[..MaxDescriptionLength] : trimmed;
        }

        public static bool IsInvalidPlaceholderTagText(string? text) {
            if (string.IsNullOrWhiteSpace(text)) {
                return true;
            }
            return string.Equals(text.Trim(), "[object Object]", StringComparison.OrdinalIgnoreCase);
        }

        public async Task<List<Tag>> ResolveOrCreateTagsAsync(
            IEnumerable<TagInputItem> items,
            string? userId,
            int? fandomId = null,
            string? languageCode = null) {
            var resolvedLanguageCode = ResolveLanguageCode(languageCode);
            var result = new List<Tag>();
            var usedConceptIds = new HashSet<long>();

            if (items == null) {
                return result;
            }

            foreach (var item in items) {
                if (result.Count >= MaxTagsPerTarget) {
                    break;
                }
                if (item == null) {
                    continue;
                }

                var trimmedText = IsInvalidPlaceholderTagText(item.Text)
                    ? string.Empty
                    : item.Text!.Trim();
                var normalized = trimmedText.ToLowerInvariant();

                // 1. 既存概念IDが明示指定されている場合
                if (item.ConceptId.HasValue && item.ConceptId.Value > 0 && !item.CreateNewConcept) {
                    var concept = await _context.TagConcepts
                        .Include(tc => tc.Tags)
                        .FirstOrDefaultAsync(tc => tc.Id == item.ConceptId.Value);

                    if (concept != null) {
                        if (!usedConceptIds.Add(concept.Id)) {
                            continue;
                        }

                        var matchedTag = (!string.IsNullOrEmpty(normalized)
                                ? concept.Tags.FirstOrDefault(t => t.NormalizedText == normalized)
                                : null)
                            ?? concept.Tags.FirstOrDefault(t => string.Equals(t.LanguageCode, resolvedLanguageCode, StringComparison.OrdinalIgnoreCase) && t.IsCanonical)
                            ?? concept.Tags.FirstOrDefault(t => string.Equals(t.LanguageCode, resolvedLanguageCode, StringComparison.OrdinalIgnoreCase))
                            ?? concept.Tags.FirstOrDefault(t => t.IsCanonical)
                            ?? concept.Tags.FirstOrDefault();

                        if (matchedTag != null) {
                            matchedTag.TagConcept = concept;
                            result.Add(matchedTag);
                            continue;
                        }
                    }

                    if (string.IsNullOrEmpty(trimmedText)) {
                        continue;
                    }
                }

                if (string.IsNullOrEmpty(trimmedText)) {
                    continue;
                }

                // 2. 同表記でも新しい概念として明示作成する場合
                if (item.CreateNewConcept) {
                    var createdTag = await CreateConceptWithTagAsync(
                        trimmedText,
                        normalized,
                        resolvedLanguageCode,
                        userId,
                        NormalizeDescription(item.Description));
                    usedConceptIds.Add(createdTag.TagConceptId);
                    result.Add(createdTag);
                    continue;
                }

                // 3. テキストのみ指定（後方互換・単一概念・フォールバック）
                var candidates = await _context.Tags
                    .Include(t => t.TagConcept)
                    .Where(t => t.NormalizedText == normalized)
                    .ToListAsync();

                if (candidates.Count == 0) {
                    var createdTag = await CreateConceptWithTagAsync(
                        trimmedText,
                        normalized,
                        resolvedLanguageCode,
                        userId,
                        NormalizeDescription(item.Description));
                    usedConceptIds.Add(createdTag.TagConceptId);
                    result.Add(createdTag);
                } else {
                    var candidateConceptIds = candidates.Select(t => t.TagConceptId).Distinct().ToList();
                    Tag chosen;
                    if (candidateConceptIds.Count == 1) {
                        chosen = ChoosePreferredTagInConcept(candidates, resolvedLanguageCode);
                    } else {
                        chosen = await ChooseBestHomographCandidateAsync(candidates, candidateConceptIds, fandomId, resolvedLanguageCode);
                    }

                    if (usedConceptIds.Add(chosen.TagConceptId)) {
                        result.Add(chosen);
                    }
                }
            }

            return result;
        }

        private static Tag ChoosePreferredTagInConcept(IEnumerable<Tag> tags, string languageCode) {
            return tags.FirstOrDefault(t => string.Equals(t.LanguageCode, languageCode, StringComparison.OrdinalIgnoreCase) && t.IsCanonical)
                ?? tags.FirstOrDefault(t => string.Equals(t.LanguageCode, languageCode, StringComparison.OrdinalIgnoreCase))
                ?? tags.FirstOrDefault(t => t.IsCanonical)
                ?? tags.First();
        }

        private async Task<Tag> ChooseBestHomographCandidateAsync(
            List<Tag> candidates,
            List<long> conceptIds,
            int? fandomId,
            string languageCode) {
            var fandomCounts = new Dictionary<long, int>();
            if (fandomId.HasValue && fandomId.Value > 0) {
                var fandomRows = await _context.PostTags
                    .AsNoTracking()
                    .Where(pt => conceptIds.Contains(pt.TagConceptId) && pt.Post.FandomId == fandomId.Value)
                    .Select(pt => new { pt.TagConceptId, pt.PostId })
                    .Distinct()
                    .GroupBy(x => x.TagConceptId)
                    .Select(g => new { ConceptId = g.Key, Count = g.Count() })
                    .ToListAsync();

                foreach (var row in fandomRows) {
                    fandomCounts[row.ConceptId] = row.Count;
                }
            }

            var postRows = await _context.PostTags
                .AsNoTracking()
                .Where(pt => conceptIds.Contains(pt.TagConceptId))
                .Select(pt => new { pt.TagConceptId, pt.PostId })
                .Distinct()
                .GroupBy(x => x.TagConceptId)
                .Select(g => new { ConceptId = g.Key, Count = g.Count() })
                .ToListAsync();

            var imageRows = await _context.ImageTags
                .AsNoTracking()
                .Where(it => conceptIds.Contains(it.TagConceptId))
                .GroupBy(it => it.TagConceptId)
                .Select(g => new { ConceptId = g.Key, Count = g.Count() })
                .ToListAsync();

            var totalCounts = conceptIds.ToDictionary(id => id, _ => 0);
            foreach (var row in postRows) {
                totalCounts[row.ConceptId] = totalCounts.GetValueOrDefault(row.ConceptId) + row.Count;
            }
            foreach (var row in imageRows) {
                totalCounts[row.ConceptId] = totalCounts.GetValueOrDefault(row.ConceptId) + row.Count;
            }

            var winningConceptGroup = candidates
                .GroupBy(t => t.TagConceptId)
                .OrderByDescending(g => fandomCounts.GetValueOrDefault(g.Key))
                .ThenByDescending(g => totalCounts.GetValueOrDefault(g.Key))
                .ThenBy(g => g.Key)
                .First();

            return ChoosePreferredTagInConcept(winningConceptGroup, languageCode);
        }

        private async Task<Tag> CreateConceptWithTagAsync(
            string text,
            string normalized,
            string languageCode,
            string? userId,
            string? description) {
            var concept = new TagConcept {
                Category = "general",
                Description = description,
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
                LanguageCode = languageCode,
                IsCanonical = true
            };
            _context.Tags.Add(tag);
            await _context.SaveChangesAsync();

            return tag;
        }

        public async Task<List<Tag>> GetOrCreateTagsAsync(
            IEnumerable<string> tagTexts,
            string? userId,
            string? languageCode = null,
            int? fandomId = null) {
            if (tagTexts == null) {
                return new List<Tag>();
            }

            var items = tagTexts
                .Where(t => !IsInvalidPlaceholderTagText(t))
                .Select(t => t.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxTagsPerTarget)
                .Select(t => new TagInputItem { Text = t });

            return await ResolveOrCreateTagsAsync(items, userId, fandomId, languageCode);
        }

        public async Task<List<TagConcept>> GetOrCreateTagConceptsAsync(
            IEnumerable<string> tagTexts,
            string? userId,
            string? languageCode = null,
            int? fandomId = null) {
            var tags = await GetOrCreateTagsAsync(tagTexts, userId, languageCode, fandomId);
            return tags
                .Select(t => t.TagConcept)
                .GroupBy(tc => tc.Id)
                .Select(g => g.First())
                .ToList();
        }

        public async Task<List<TagSearchDto>> SearchTagsAsync(string query, int maxResults = 10, int? fandomId = null) {
            if (string.IsNullOrWhiteSpace(query)) {
                return new List<TagSearchDto>();
            }

            var trimmedQuery = query.Trim();
            var normalized = trimmedQuery.ToLowerInvariant();
            var currentLanguage = ResolveLanguageCode(null);
            var candidatePoolLimit = Math.Max(maxResults * 4, 30);

            var matchingConceptIds = await _context.TagConcepts
                .AsNoTracking()
                .Where(tc =>
                    tc.Tags.Any(t => t.NormalizedText.Contains(normalized) || t.TagText.Contains(trimmedQuery)) ||
                    (tc.Description != null && tc.Description.ToLower().Contains(normalized)))
                .OrderByDescending(tc => tc.Tags.Any(t => t.NormalizedText == normalized))
                .ThenByDescending(tc => tc.Tags.Any(t => t.NormalizedText.StartsWith(normalized)))
                .ThenBy(tc => tc.Id)
                .Select(tc => tc.Id)
                .Take(candidatePoolLimit)
                .ToListAsync();

            if (matchingConceptIds.Count == 0) {
                return new List<TagSearchDto>();
            }

            var concepts = await _context.TagConcepts
                .AsNoTracking()
                .AsSplitQuery()
                .Where(tc => matchingConceptIds.Contains(tc.Id))
                .Include(tc => tc.Tags)
                .Include(tc => tc.SubjectRelationships).ThenInclude(sr => sr.ObjectConcept).ThenInclude(oc => oc.Tags)
                .Include(tc => tc.ObjectRelationships).ThenInclude(or => or.SubjectConcept).ThenInclude(sc => sc.Tags)
                .ToListAsync();

            var postRows = await _context.PostTags
                .AsNoTracking()
                .Where(pt => matchingConceptIds.Contains(pt.TagConceptId))
                .Select(pt => new { pt.TagConceptId, pt.PostId })
                .Distinct()
                .GroupBy(x => x.TagConceptId)
                .Select(g => new { ConceptId = g.Key, Count = g.Count() })
                .ToListAsync();

            var imageRows = await _context.ImageTags
                .AsNoTracking()
                .Where(it => matchingConceptIds.Contains(it.TagConceptId))
                .GroupBy(it => it.TagConceptId)
                .Select(g => new { ConceptId = g.Key, Count = g.Count() })
                .ToListAsync();

            var usageCounts = matchingConceptIds.ToDictionary(id => id, _ => 0);
            foreach (var row in postRows) {
                usageCounts[row.ConceptId] = usageCounts.GetValueOrDefault(row.ConceptId) + row.Count;
            }
            foreach (var row in imageRows) {
                usageCounts[row.ConceptId] = usageCounts.GetValueOrDefault(row.ConceptId) + row.Count;
            }

            var fandomCounts = new Dictionary<long, int>();
            if (fandomId.HasValue && fandomId.Value > 0) {
                var fandomRows = await _context.PostTags
                    .AsNoTracking()
                    .Where(pt => matchingConceptIds.Contains(pt.TagConceptId) && pt.Post.FandomId == fandomId.Value)
                    .Select(pt => new { pt.TagConceptId, pt.PostId })
                    .Distinct()
                    .GroupBy(x => x.TagConceptId)
                    .Select(g => new { ConceptId = g.Key, Count = g.Count() })
                    .ToListAsync();

                foreach (var row in fandomRows) {
                    fandomCounts[row.ConceptId] = row.Count;
                }
            }

            return concepts
                .Select(tc => {
                    var primaryText = tc.GetPrimaryTagText(culture: currentLanguage);
                    var exactMatch = tc.Tags.Any(t => t.NormalizedText == normalized);
                    var startsWithMatch = tc.Tags.Any(t => t.NormalizedText.StartsWith(normalized));
                    var languageMatch = tc.Tags.Any(t =>
                        string.Equals(t.LanguageCode, currentLanguage, StringComparison.OrdinalIgnoreCase) &&
                        (t.NormalizedText.Contains(normalized) || t.TagText.Contains(trimmedQuery)));
                    var matchedSynonym = tc.Tags
                        .Where(t => !string.Equals(t.TagText, primaryText, StringComparison.Ordinal)
                            && (t.NormalizedText.Contains(normalized) || t.TagText.Contains(trimmedQuery)))
                        .OrderByDescending(t => t.NormalizedText == normalized)
                        .ThenByDescending(t => string.Equals(t.LanguageCode, currentLanguage, StringComparison.OrdinalIgnoreCase))
                        .Select(t => t.TagText)
                        .FirstOrDefault();

                    return new {
                        Concept = tc,
                        PrimaryText = primaryText,
                        MatchedSynonym = matchedSynonym,
                        ExactMatch = exactMatch,
                        StartsWithMatch = startsWithMatch,
                        LanguageMatch = languageMatch,
                        FandomUsage = fandomCounts.GetValueOrDefault(tc.Id),
                        TotalUsage = usageCounts.GetValueOrDefault(tc.Id),
                        Hint = tc.GetDisambiguationHint(primaryText, currentLanguage)
                    };
                })
                .OrderByDescending(x => x.ExactMatch)
                .ThenByDescending(x => x.StartsWithMatch)
                .ThenByDescending(x => x.FandomUsage > 0)
                .ThenByDescending(x => x.FandomUsage)
                .ThenByDescending(x => x.LanguageMatch)
                .ThenByDescending(x => x.TotalUsage)
                .ThenBy(x => x.Concept.Id)
                .Take(maxResults)
                .Select(x => new TagSearchDto {
                    ConceptId = x.Concept.Id,
                    Text = x.PrimaryText,
                    MatchedSynonym = x.MatchedSynonym,
                    Category = x.Concept.Category,
                    Description = x.Concept.Description,
                    Hint = x.Hint,
                    UsageCount = x.TotalUsage,
                    ExactMatch = x.ExactMatch
                })
                .ToList();
        }

        public async Task<int> PurgeInvalidPlaceholderTagsAsync() {
            var invalidTags = await _context.Tags
                .Where(t => t.NormalizedText == "[object object]")
                .ToListAsync();

            if (invalidTags.Count == 0) {
                return 0;
            }

            var affectedConceptIds = invalidTags
                .Select(t => t.TagConceptId)
                .Distinct()
                .ToList();

            var concepts = await _context.TagConcepts
                .Include(tc => tc.Tags)
                .Where(tc => affectedConceptIds.Contains(tc.Id))
                .ToListAsync();

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync()
                : null;

            foreach (var concept in concepts) {
                var validTags = concept.Tags
                    .Where(t => !IsInvalidPlaceholderTagText(t.TagText) && t.NormalizedText != "[object object]")
                    .ToList();

                if (validTags.Count == 0) {
                    var rels = await _context.TagRelationships
                        .Where(r => r.SubjectConceptId == concept.Id || r.ObjectConceptId == concept.Id)
                        .ToListAsync();
                    if (rels.Count > 0) {
                        _context.TagRelationships.RemoveRange(rels);
                    }

                    var postTags = await _context.PostTags
                        .Where(pt => pt.TagConceptId == concept.Id)
                        .ToListAsync();
                    if (postTags.Count > 0) {
                        _context.PostTags.RemoveRange(postTags);
                    }

                    var imageTags = await _context.ImageTags
                        .Where(it => it.TagConceptId == concept.Id)
                        .ToListAsync();
                    if (imageTags.Count > 0) {
                        _context.ImageTags.RemoveRange(imageTags);
                    }

                    _context.Tags.RemoveRange(concept.Tags);
                    _context.TagConcepts.Remove(concept);
                } else {
                    var fallbackTag = validTags.FirstOrDefault(t => t.IsCanonical) ?? validTags[0];
                    if (!validTags.Any(t => t.IsCanonical)) {
                        fallbackTag.IsCanonical = true;
                    }

                    var invalidTagIds = concept.Tags
                        .Where(t => IsInvalidPlaceholderTagText(t.TagText) || t.NormalizedText == "[object object]")
                        .Select(t => t.Id)
                        .ToHashSet();

                    var affectedPostTags = await _context.PostTags
                        .Where(pt => invalidTagIds.Contains(pt.TagId))
                        .ToListAsync();

                    if (affectedPostTags.Count > 0) {
                        var affectedPostIds = affectedPostTags.Select(pt => pt.PostId).Distinct().ToList();
                        var postsAlreadyHavingFallback = (await _context.PostTags
                                .Where(pt => affectedPostIds.Contains(pt.PostId) && pt.TagId == fallbackTag.Id)
                                .Select(pt => pt.PostId)
                                .ToListAsync())
                            .ToHashSet();

                        foreach (var pt in affectedPostTags) {
                            if (postsAlreadyHavingFallback.Add(pt.PostId)) {
                                pt.TagId = fallbackTag.Id;
                            } else {
                                _context.PostTags.Remove(pt);
                            }
                        }
                    }

                    _context.Tags.RemoveRange(concept.Tags.Where(t => invalidTagIds.Contains(t.Id)));
                }
            }

            await _context.SaveChangesAsync();

            if (transaction != null) {
                await transaction.CommitAsync();
            }

            return invalidTags.Count;
        }
    }
}
