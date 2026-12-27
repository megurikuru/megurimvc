using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Meguri.Data;
using Meguri.Models;
using Meguri.Validation;
using Meguri.ViewModels.Tag;
using Meguri.ViewModels.Shared;
using Meguri.Services;

namespace Meguri.Controllers {
    public class TagController : Controller {
        private const int MaxDescriptionLength = 200;

        private readonly ApplicationDbContext _context;
        private readonly ITagService _tagService;
        private readonly IStringLocalizer<SharedResource> _localizer;

        public TagController(ApplicationDbContext context, ITagService tagService, IStringLocalizer<SharedResource> localizer) {
            _context = context;
            _tagService = tagService;
            _localizer = localizer;
        }

        private static string GetCurrentLanguageCode() {
            var current = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            return string.IsNullOrWhiteSpace(current) || current == "iv" ? "ja" : current.ToLowerInvariant();
        }

        private async Task<HashSet<long>> GetHomographConceptIdsAsync(IEnumerable<TagConcept> concepts) {
            var conceptList = concepts.ToList();
            if (conceptList.Count == 0) {
                return new HashSet<long>();
            }

            var normalizedTexts = conceptList
                .SelectMany(c => c.Tags.Select(t => t.NormalizedText))
                .Where(n => !string.IsNullOrEmpty(n))
                .Distinct()
                .ToList();

            if (normalizedTexts.Count == 0) {
                return new HashSet<long>();
            }

            var multiConceptTexts = await _context.Tags
                .AsNoTracking()
                .Where(t => normalizedTexts.Contains(t.NormalizedText))
                .GroupBy(t => t.NormalizedText)
                .Where(g => g.Select(x => x.TagConceptId).Distinct().Count() > 1)
                .Select(g => g.Key)
                .ToListAsync();

            if (multiConceptTexts.Count == 0) {
                return new HashSet<long>();
            }

            var multiSet = multiConceptTexts.ToHashSet(StringComparer.Ordinal);
            return conceptList
                .Where(c => c.Tags.Any(t => multiSet.Contains(t.NormalizedText)))
                .Select(c => c.Id)
                .ToHashSet();
        }

        private async Task<List<HomographConceptSummaryViewModel>> LoadHomographSummariesAsync(
            TagConcept concept,
            string? currentUserId,
            bool isAdmin) {
            var normalizedTexts = concept.Tags
                .Select(t => t.NormalizedText)
                .Where(n => !string.IsNullOrEmpty(n))
                .Distinct()
                .ToList();

            if (normalizedTexts.Count == 0) {
                return new List<HomographConceptSummaryViewModel>();
            }

            var normalizedSet = normalizedTexts.ToHashSet(StringComparer.Ordinal);
            var others = await _context.TagConcepts
                .AsNoTracking()
                .AsSplitQuery()
                .Where(tc => tc.Id != concept.Id && tc.Tags.Any(t => normalizedTexts.Contains(t.NormalizedText)))
                .Include(tc => tc.Tags)
                .Include(tc => tc.SubjectRelationships).ThenInclude(sr => sr.ObjectConcept).ThenInclude(oc => oc.Tags)
                .Include(tc => tc.ObjectRelationships).ThenInclude(or => or.SubjectConcept).ThenInclude(sc => sc.Tags)
                .OrderBy(tc => tc.Id)
                .ToListAsync();

            if (others.Count == 0) {
                return new List<HomographConceptSummaryViewModel>();
            }

            var otherIds = others.Select(o => o.Id).ToList();
            var postCounts = await _context.PostTags
                .AsNoTracking()
                .Where(pt => otherIds.Contains(pt.TagConceptId))
                .Select(pt => new { pt.TagConceptId, pt.PostId })
                .Distinct()
                .GroupBy(x => x.TagConceptId)
                .Select(g => new { ConceptId = g.Key, Count = g.Count() })
                .ToListAsync();

            var imageCounts = await _context.ImageTags
                .AsNoTracking()
                .Where(it => otherIds.Contains(it.TagConceptId))
                .GroupBy(it => it.TagConceptId)
                .Select(g => new { ConceptId = g.Key, Count = g.Count() })
                .ToListAsync();

            var usageMap = otherIds.ToDictionary(id => id, _ => 0);
            foreach (var row in postCounts) {
                usageMap[row.ConceptId] = usageMap.GetValueOrDefault(row.ConceptId) + row.Count;
            }
            foreach (var row in imageCounts) {
                usageMap[row.ConceptId] = usageMap.GetValueOrDefault(row.ConceptId) + row.Count;
            }

            return others.Select(other => {
                var primary = other.GetPrimaryTagText($"Tag#{other.Id}");
                var shared = other.Tags
                    .Where(t => normalizedSet.Contains(t.NormalizedText))
                    .Select(t => t.TagText)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var canMerge = isAdmin || (!string.IsNullOrEmpty(currentUserId) && other.UserId == currentUserId);

                return new HomographConceptSummaryViewModel {
                    ConceptId = other.Id,
                    PrimaryTag = primary,
                    Hint = other.GetDisambiguationHint(primary),
                    SharedTexts = shared,
                    UsageCount = usageMap.GetValueOrDefault(other.Id),
                    CanMerge = canMerge
                };
            }).ToList();
        }

        // GET: /Tag
        public async Task<IActionResult> Index(string? q, int? skip) {
            const int pageSize = 10;

            int totalCount;
            List<long> orderedConceptIds;

            if (_context.Database.IsRelational()) {
                if (!string.IsNullOrWhiteSpace(q)) {
                    var trimmed = q.Trim();
                    var keywordPattern = SearchQueryHelper.ToContainsPattern(trimmed);
                    var lowerPattern = SearchQueryHelper.ToContainsPattern(trimmed.ToLowerInvariant());
                    totalCount = await _context.Database
                        .SqlQuery<int>($@"
                            SELECT COUNT(DISTINCT tc.""Id"") AS ""Value""
                            FROM ""TagConcepts"" tc
                            INNER JOIN ""Tags"" t ON tc.""Id"" = t.""TagConceptId""
                            WHERE t.""TagText"" LIKE {keywordPattern} ESCAPE '\'
                               OR t.""NormalizedText"" LIKE {lowerPattern} ESCAPE '\'
                               OR LOWER(COALESCE(tc.""Description"", '')) LIKE {lowerPattern} ESCAPE '\'")
                        .SingleAsync();
                } else {
                    totalCount = await _context.TagConcepts.CountAsync();
                }

                var resolvedRelSkip = skip.HasValue && skip.Value > 0 ? skip.Value : 0;
                if (resolvedRelSkip >= totalCount) {
                    resolvedRelSkip = Math.Max(0, totalCount - pageSize);
                }

                if (!string.IsNullOrWhiteSpace(q)) {
                    var trimmed = q.Trim();
                    var keywordPattern = SearchQueryHelper.ToContainsPattern(trimmed);
                    var lowerPattern = SearchQueryHelper.ToContainsPattern(trimmed.ToLowerInvariant());
                    orderedConceptIds = await _context.Database
                        .SqlQuery<long>($@"
                            SELECT tc.""Id"" AS ""Value""
                            FROM ""TagConcepts"" tc
                            INNER JOIN ""Tags"" t ON tc.""Id"" = t.""TagConceptId""
                            LEFT JOIN ""PostTags"" pt ON tc.""Id"" = pt.""TagConceptId""
                            LEFT JOIN ""ImageTags"" it ON tc.""Id"" = it.""TagConceptId""
                            WHERE t.""TagText"" LIKE {keywordPattern} ESCAPE '\'
                               OR t.""NormalizedText"" LIKE {lowerPattern} ESCAPE '\'
                               OR LOWER(COALESCE(tc.""Description"", '')) LIKE {lowerPattern} ESCAPE '\'
                            GROUP BY tc.""Id""
                            ORDER BY COUNT(DISTINCT pt.""PostId"") DESC, COUNT(DISTINCT it.""Id"") DESC, tc.""Id"" ASC
                            LIMIT {pageSize} OFFSET {resolvedRelSkip}")
                        .ToListAsync();
                } else {
                    orderedConceptIds = await _context.Database
                        .SqlQuery<long>($@"
                            SELECT tc.""Id"" AS ""Value""
                            FROM ""TagConcepts"" tc
                            LEFT JOIN ""PostTags"" pt ON tc.""Id"" = pt.""TagConceptId""
                            LEFT JOIN ""ImageTags"" it ON tc.""Id"" = it.""TagConceptId""
                            GROUP BY tc.""Id""
                            ORDER BY COUNT(DISTINCT pt.""PostId"") DESC, COUNT(DISTINCT it.""Id"") DESC, tc.""Id"" ASC
                            LIMIT {pageSize} OFFSET {resolvedRelSkip}")
                        .ToListAsync();
                }
                skip = resolvedRelSkip;
            } else {
                var query = _context.TagConcepts.AsNoTracking().AsQueryable();
                if (!string.IsNullOrWhiteSpace(q)) {
                    var trimmed = q.Trim();
                    var lower = trimmed.ToLowerInvariant();
                    query = query.Where(tc =>
                        tc.Tags.Any(t => t.TagText.Contains(trimmed) || t.NormalizedText.Contains(lower)) ||
                        (tc.Description != null && tc.Description.ToLower().Contains(lower)));
                }
                totalCount = await query.CountAsync();
                var resolvedMemSkip = skip.HasValue && skip.Value > 0 ? skip.Value : 0;
                if (resolvedMemSkip >= totalCount) {
                    resolvedMemSkip = Math.Max(0, totalCount - pageSize);
                }
                orderedConceptIds = await query
                    .OrderByDescending(tc => tc.PostTags.Select(pt => pt.PostId).Distinct().Count())
                    .ThenByDescending(tc => tc.ImageTags.Count)
                    .ThenBy(tc => tc.Id)
                    .Skip(resolvedMemSkip)
                    .Take(pageSize)
                    .Select(tc => tc.Id)
                    .ToListAsync();
                skip = resolvedMemSkip;
            }

            var resolvedSkip = skip ?? 0;

            List<TagConcept> concepts;
            if (orderedConceptIds.Count > 0) {
                var conceptMap = await _context.TagConcepts
                    .AsNoTracking()
                    .AsSplitQuery()
                    .Where(tc => orderedConceptIds.Contains(tc.Id))
                    .Include(tc => tc.Tags)
                    .Include(tc => tc.PostTags)
                    .Include(tc => tc.ImageTags)
                    .Include(tc => tc.User)
                    .Include(tc => tc.SubjectRelationships).ThenInclude(sr => sr.ObjectConcept).ThenInclude(oc => oc.Tags)
                    .Include(tc => tc.ObjectRelationships).ThenInclude(or => or.SubjectConcept).ThenInclude(sc => sc.Tags)
                    .ToDictionaryAsync(tc => tc.Id);

                concepts = orderedConceptIds
                    .Where(id => conceptMap.ContainsKey(id))
                    .Select(id => conceptMap[id])
                    .ToList();
            } else {
                concepts = new List<TagConcept>();
            }

            var homographConceptIds = await GetHomographConceptIdsAsync(concepts);

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var isAdmin = User.IsInRole("Admin");
            var editableConceptIds = concepts
                .Where(c => (!string.IsNullOrEmpty(currentUserId) && c.UserId == currentUserId) || isAdmin)
                .Select(c => c.Id)
                .ToHashSet();

            var routeValues = new Dictionary<string, string>();
            if (!string.IsNullOrWhiteSpace(q)) {
                routeValues["q"] = q;
            }

            var viewModel = new TagIndexViewModel {
                Concepts = concepts,
                EditableConceptIds = editableConceptIds,
                HomographConceptIds = homographConceptIds,
                SearchQuery = q,
                Pagination = new PaginationViewModel {
                    Controller = "Tag",
                    Action = "Index",
                    PageSize = pageSize,
                    TotalCount = totalCount,
                    Skip = resolvedSkip,
                    HasPrevious = resolvedSkip > 0,
                    HasNext = resolvedSkip + concepts.Count < totalCount,
                    PreviousSkip = Math.Max(0, resolvedSkip - pageSize),
                    NextSkip = resolvedSkip + pageSize,
                    CurrentCount = concepts.Count,
                    RouteValues = routeValues
                }
            };

            return View(viewModel);
        }

        // GET: /Tag/Details/5
        public async Task<IActionResult> Details(long conceptId, int? postSkip, int? imageSkip) {
            const int pageSize = 10;

            var concept = await _context.TagConcepts
                .AsNoTracking()
                .AsSplitQuery()
                .Include(tc => tc.Tags)
                .Include(tc => tc.User)
                .Include(tc => tc.SubjectRelationships).ThenInclude(sr => sr.ObjectConcept).ThenInclude(oc => oc.Tags)
                .Include(tc => tc.ObjectRelationships).ThenInclude(or => or.SubjectConcept).ThenInclude(sc => sc.Tags)
                .FirstOrDefaultAsync(tc => tc.Id == conceptId);

            if (concept == null) return NotFound();

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var isAuthenticated = User.Identity?.IsAuthenticated == true && !string.IsNullOrEmpty(currentUserId);
            var isAdmin = User.IsInRole("Admin");
            var canEdit = (!string.IsNullOrEmpty(currentUserId) && concept.UserId == currentUserId) || isAdmin;

            bool showSexual = false;
            bool showViolence = false;
            if (isAuthenticated) {
                var currentUser = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == currentUserId);
                var isAdult = currentUser?.IsAdult() == true;
                showSexual = isAdult && currentUser!.ShowSexual;
                showViolence = isAdult && currentUser!.ShowViolence;
            }

            int postTagsTotalCount;
            List<PostTag> postTags;
            int resolvedPostSkip;
            int imageTagsTotalCount;
            List<ImageTag> imageTags;
            int resolvedImageSkip;

            if (_context.Database.IsRelational()) {
                if (isAuthenticated) {
                    postTagsTotalCount = await _context.Database
                        .SqlQuery<int>($@"
                            SELECT COUNT(DISTINCT pt.""PostId"") AS ""Value""
                            FROM ""PostTags"" pt
                            INNER JOIN ""Posts"" p ON pt.""PostId"" = p.""Id""
                            WHERE pt.""TagConceptId"" = {conceptId}
                              AND (p.""IsSexual"" = FALSE OR {showSexual})
                              AND (p.""IsViolence"" = FALSE OR {showViolence})")
                        .SingleAsync();
                } else {
                    postTagsTotalCount = await _context.Database
                        .SqlQuery<int>($@"
                            SELECT COUNT(DISTINCT pt.""PostId"") AS ""Value""
                            FROM ""PostTags"" pt
                            INNER JOIN ""Posts"" p ON pt.""PostId"" = p.""Id""
                            WHERE pt.""TagConceptId"" = {conceptId}
                              AND p.""IsPublic"" = TRUE
                              AND p.""IsSexual"" = FALSE
                              AND p.""IsViolence"" = FALSE")
                        .SingleAsync();
                }

                resolvedPostSkip = postSkip.HasValue && postSkip.Value > 0 ? postSkip.Value : 0;
                if (resolvedPostSkip >= postTagsTotalCount) {
                    resolvedPostSkip = Math.Max(0, postTagsTotalCount - pageSize);
                }

                if (isAuthenticated) {
                    postTags = await _context.PostTags
                        .FromSqlInterpolated($@"
                            SELECT pt.*
                            FROM (
                                SELECT DISTINCT ON (pt_inner.""PostId"") pt_inner.*
                                FROM ""PostTags"" pt_inner
                                INNER JOIN ""Posts"" p_inner ON pt_inner.""PostId"" = p_inner.""Id""
                                WHERE pt_inner.""TagConceptId"" = {conceptId}
                                  AND (p_inner.""IsSexual"" = FALSE OR {showSexual})
                                  AND (p_inner.""IsViolence"" = FALSE OR {showViolence})
                                ORDER BY pt_inner.""PostId"", pt_inner.""Id""
                            ) pt
                            INNER JOIN ""Posts"" p ON pt.""PostId"" = p.""Id""
                            ORDER BY p.""CreatedAt"" DESC
                            LIMIT {pageSize} OFFSET {resolvedPostSkip}")
                        .AsNoTrackingWithIdentityResolution()
                        .AsSplitQuery()
                        .Include(pt => pt.Post).ThenInclude(p => p.User)
                        .Include(pt => pt.Post).ThenInclude(p => p.Fandom).ThenInclude(f => f.Translations)
                        .Include(pt => pt.Post).ThenInclude(p => p.PostImages).ThenInclude(pi => pi.Image)
                        .Include(pt => pt.Post).ThenInclude(p => p.PostTags).ThenInclude(pt => pt.Tag)
                        .Include(pt => pt.Post).ThenInclude(p => p.PostTags).ThenInclude(pt => pt.TagConcept)
                        .Include(pt => pt.Post).ThenInclude(p => p.Reactions)
                        .ToListAsync();
                } else {
                    postTags = await _context.PostTags
                        .FromSqlInterpolated($@"
                            SELECT pt.*
                            FROM (
                                SELECT DISTINCT ON (pt_inner.""PostId"") pt_inner.*
                                FROM ""PostTags"" pt_inner
                                INNER JOIN ""Posts"" p_inner ON pt_inner.""PostId"" = p_inner.""Id""
                                WHERE pt_inner.""TagConceptId"" = {conceptId}
                                  AND p_inner.""IsPublic"" = TRUE
                                  AND p_inner.""IsSexual"" = FALSE
                                  AND p_inner.""IsViolence"" = FALSE
                                ORDER BY pt_inner.""PostId"", pt_inner.""Id""
                            ) pt
                            INNER JOIN ""Posts"" p ON pt.""PostId"" = p.""Id""
                            ORDER BY p.""CreatedAt"" DESC
                            LIMIT {pageSize} OFFSET {resolvedPostSkip}")
                        .AsNoTrackingWithIdentityResolution()
                        .AsSplitQuery()
                        .Include(pt => pt.Post).ThenInclude(p => p.User)
                        .Include(pt => pt.Post).ThenInclude(p => p.Fandom).ThenInclude(f => f.Translations)
                        .Include(pt => pt.Post).ThenInclude(p => p.PostImages).ThenInclude(pi => pi.Image)
                        .Include(pt => pt.Post).ThenInclude(p => p.PostTags).ThenInclude(pt => pt.Tag)
                        .Include(pt => pt.Post).ThenInclude(p => p.PostTags).ThenInclude(pt => pt.TagConcept)
                        .Include(pt => pt.Post).ThenInclude(p => p.Reactions)
                        .ToListAsync();
                }

                imageTagsTotalCount = await _context.Database
                    .SqlQuery<int>($"SELECT COUNT(*) AS \"Value\" FROM \"ImageTags\" WHERE \"TagConceptId\" = {conceptId}")
                    .SingleAsync();

                resolvedImageSkip = imageSkip.HasValue && imageSkip.Value > 0 ? imageSkip.Value : 0;
                if (resolvedImageSkip >= imageTagsTotalCount) {
                    resolvedImageSkip = Math.Max(0, imageTagsTotalCount - pageSize);
                }

                imageTags = await _context.ImageTags
                    .FromSqlInterpolated($@"
                        SELECT it.*
                        FROM ""ImageTags"" it
                        INNER JOIN ""Images"" i ON it.""ImageId"" = i.""Id""
                        WHERE it.""TagConceptId"" = {conceptId}
                        ORDER BY i.""CreatedAt"" DESC
                        LIMIT {pageSize} OFFSET {resolvedImageSkip}")
                    .AsNoTracking()
                    .Include(it => it.Image)
                    .ToListAsync();
            } else {
                var filteredPts = await _context.PostTags
                    .AsNoTrackingWithIdentityResolution()
                    .AsSplitQuery()
                    .Where(pt => pt.TagConceptId == conceptId)
                    .Where(pt => isAuthenticated
                        ? ((!pt.Post.IsSexual || showSexual) && (!pt.Post.IsViolence || showViolence))
                        : (pt.Post.IsPublic && !pt.Post.IsSexual && !pt.Post.IsViolence))
                    .Include(pt => pt.Post).ThenInclude(p => p.User)
                    .Include(pt => pt.Post).ThenInclude(p => p.Fandom).ThenInclude(f => f.Translations)
                    .Include(pt => pt.Post).ThenInclude(p => p.PostImages).ThenInclude(pi => pi.Image)
                    .Include(pt => pt.Post).ThenInclude(p => p.PostTags).ThenInclude(pt => pt.Tag)
                    .Include(pt => pt.Post).ThenInclude(p => p.PostTags).ThenInclude(pt => pt.TagConcept)
                    .Include(pt => pt.Post).ThenInclude(p => p.Reactions)
                    .ToListAsync();

                var distinctByPost = filteredPts
                    .GroupBy(pt => pt.PostId)
                    .Select(g => g.OrderBy(pt => pt.Id).First())
                    .OrderByDescending(pt => pt.Post.CreatedAt)
                    .ToList();

                postTagsTotalCount = distinctByPost.Count;
                resolvedPostSkip = postSkip.HasValue && postSkip.Value > 0 ? postSkip.Value : 0;
                if (resolvedPostSkip >= postTagsTotalCount) {
                    resolvedPostSkip = Math.Max(0, postTagsTotalCount - pageSize);
                }
                postTags = distinctByPost.Skip(resolvedPostSkip).Take(pageSize).ToList();

                var allImageTags = await _context.ImageTags
                    .AsNoTracking()
                    .Where(it => it.TagConceptId == conceptId)
                    .Include(it => it.Image)
                    .OrderByDescending(it => it.Image.CreatedAt)
                    .ToListAsync();

                imageTagsTotalCount = allImageTags.Count;
                resolvedImageSkip = imageSkip.HasValue && imageSkip.Value > 0 ? imageSkip.Value : 0;
                if (resolvedImageSkip >= imageTagsTotalCount) {
                    resolvedImageSkip = Math.Max(0, imageTagsTotalCount - pageSize);
                }
                imageTags = allImageTags.Skip(resolvedImageSkip).Take(pageSize).ToList();
            }

            var primaryTag = concept.GetPrimaryTagText($"Tag#{concept.Id}");
            var homographConcepts = await LoadHomographSummariesAsync(concept, currentUserId, isAdmin);
            var disambiguationHint = !string.IsNullOrWhiteSpace(concept.Description)
                ? concept.Description.Trim()
                : (homographConcepts.Count > 0 ? concept.GetDisambiguationHint(primaryTag) : null);

            var viewModel = new TagDetailsViewModel {
                Concept = concept,
                PrimaryTag = primaryTag,
                DisambiguationHint = disambiguationHint,
                CanEdit = canEdit,
                HomographConcepts = homographConcepts,
                PostTags = postTags,
                PostTagsPageSize = pageSize,
                PostTagsTotalCount = postTagsTotalCount,
                PostTagsSkip = resolvedPostSkip,
                PostTagsHasPrevious = resolvedPostSkip > 0,
                PostTagsHasNext = resolvedPostSkip + postTags.Count < postTagsTotalCount,
                PostTagsPreviousSkip = Math.Max(0, resolvedPostSkip - pageSize),
                PostTagsNextSkip = resolvedPostSkip + pageSize,
                ImageTags = imageTags,
                ImageTagsPageSize = pageSize,
                ImageTagsTotalCount = imageTagsTotalCount,
                ImageTagsSkip = resolvedImageSkip,
                ImageTagsHasPrevious = resolvedImageSkip > 0,
                ImageTagsHasNext = resolvedImageSkip + imageTags.Count < imageTagsTotalCount,
                ImageTagsPreviousSkip = Math.Max(0, resolvedImageSkip - pageSize),
                ImageTagsNextSkip = resolvedImageSkip + pageSize
            };

            return View(viewModel);
        }

        // GET: /Tag/Search?q=...&fandomId=... (AJAX オートコンプリート)
        [HttpGet]
        public async Task<IActionResult> Search(string q, int? fandomId = null) {
            var results = await _tagService.SearchTagsAsync(q, 10, fandomId);
            return Json(results);
        }

        // GET: /Tag/Disambiguation/5
        [Authorize]
        public async Task<IActionResult> Disambiguation(long id) {
            var concept = await _context.TagConcepts
                .AsNoTracking()
                .AsSplitQuery()
                .Include(tc => tc.Tags)
                .Include(tc => tc.SubjectRelationships).ThenInclude(sr => sr.ObjectConcept).ThenInclude(oc => oc.Tags)
                .Include(tc => tc.ObjectRelationships).ThenInclude(or => or.SubjectConcept).ThenInclude(sc => sc.Tags)
                .FirstOrDefaultAsync(tc => tc.Id == id);

            if (concept == null) return NotFound();

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var isAdmin = User.IsInRole("Admin");
            var canEdit = (!string.IsNullOrEmpty(currentUserId) && concept.UserId == currentUserId) || isAdmin;

            var primaryTag = concept.GetPrimaryTagText($"Tag#{concept.Id}");
            var homographConcepts = await LoadHomographSummariesAsync(concept, currentUserId, isAdmin);

            var conceptWithoutManualDescription = new TagConcept {
                Id = concept.Id,
                Tags = concept.Tags,
                SubjectRelationships = concept.SubjectRelationships,
                ObjectRelationships = concept.ObjectRelationships
            };

            var vm = new DisambiguationViewModel {
                TagConceptId = concept.Id,
                PrimaryTagText = primaryTag,
                Category = concept.Category,
                Description = concept.Description,
                AutoHint = conceptWithoutManualDescription.GetDisambiguationHint(primaryTag),
                CanEdit = canEdit,
                HomographConcepts = homographConcepts,
                Synonyms = concept.Tags
                    .Where(t => t.TagText != primaryTag)
                    .Select(t => new SynonymDto {
                        TagId = t.Id,
                        Text = t.TagText
                    }).ToList(),

                BroaderConcepts = concept.SubjectRelationships
                    .Where(r => r.Predicate == "broader")
                    .Select(r => {
                        var text = r.ObjectConcept.GetPrimaryTagText();
                        return new RelatedConceptDto {
                            RelationshipId = r.Id,
                            ConceptId = r.ObjectConceptId,
                            Text = text,
                            Hint = r.ObjectConcept.Description
                        };
                    }).ToList(),

                NarrowerConcepts = concept.ObjectRelationships
                    .Where(r => r.Predicate == "broader")
                    .Select(r => {
                        var text = r.SubjectConcept.GetPrimaryTagText();
                        return new RelatedConceptDto {
                            RelationshipId = r.Id,
                            ConceptId = r.SubjectConceptId,
                            Text = text,
                            Hint = r.SubjectConcept.Description
                        };
                    }).ToList(),

                RelatedConcepts = concept.SubjectRelationships
                    .Where(r => r.Predicate == "related")
                    .Select(r => {
                        var text = r.ObjectConcept.GetPrimaryTagText();
                        return new RelatedConceptDto {
                            RelationshipId = r.Id,
                            ConceptId = r.ObjectConceptId,
                            Text = text,
                            Hint = r.ObjectConcept.Description
                        };
                    })
                    .Concat(concept.ObjectRelationships
                        .Where(r => r.Predicate == "related")
                        .Select(r => {
                            var text = r.SubjectConcept.GetPrimaryTagText();
                            return new RelatedConceptDto {
                                RelationshipId = r.Id,
                                ConceptId = r.SubjectConceptId,
                                Text = text,
                                Hint = r.SubjectConcept.Description
                            };
                        }))
                    .ToList()
            };

            return View(vm);
        }

        // POST: /Tag/UpdateDescription
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UpdateDescription(long tagConceptId, string? description) {
            var concept = await _context.TagConcepts.FirstOrDefaultAsync(tc => tc.Id == tagConceptId);
            if (concept == null) return NotFound();

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (concept.UserId != currentUserId && !User.IsInRole("Admin")) {
                return Forbid();
            }

            var trimmed = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
            if (trimmed != null && trimmed.Length > MaxDescriptionLength) {
                TempData["DescriptionError"] = _localizer["Tag_DescriptionTooLong"].Value;
                return RedirectToAction(nameof(Disambiguation), new { id = tagConceptId });
            }

            concept.Description = trimmed;
            await _context.SaveChangesAsync();
            TempData["DescriptionSaved"] = _localizer["Tag_DescriptionSaved"].Value;

            return RedirectToAction(nameof(Disambiguation), new { id = tagConceptId });
        }

        // POST: /Tag/CreateHomograph
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CreateHomograph(string tagText, string? description, long? fromConceptId = null) {
            if (TagService.IsInvalidPlaceholderTagText(tagText)) {
                if (fromConceptId.HasValue) {
                    return RedirectToAction(nameof(Details), new { conceptId = fromConceptId.Value });
                }
                return RedirectToAction(nameof(Index));
            }

            var trimmedText = tagText.Trim();
            if (trimmedText.Length > 100) {
                trimmedText = trimmedText[..100];
            }

            var trimmedDescription = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
            if (trimmedDescription != null && trimmedDescription.Length > MaxDescriptionLength) {
                if (fromConceptId.HasValue) {
                    TempData["HomographError"] = _localizer["Tag_DescriptionTooLong"].Value;
                    return RedirectToAction(nameof(Details), new { conceptId = fromConceptId.Value });
                }
                trimmedDescription = trimmedDescription[..MaxDescriptionLength];
            }

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var createdTags = await _tagService.ResolveOrCreateTagsAsync(
                new[] {
                    new TagInputItem {
                        Text = trimmedText,
                        CreateNewConcept = true,
                        Description = trimmedDescription
                    }
                },
                currentUserId);

            var created = createdTags.FirstOrDefault();
            if (created != null) {
                return RedirectToAction(nameof(Details), new { conceptId = created.TagConceptId });
            }

            return RedirectToAction(nameof(Index));
        }

        // POST: /Tag/AddSynonym
        // 同義語・表記揺れを同一概念内に追加する（他のタグ概念の自動統合は行わない）
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AddSynonym(long tagConceptId, string synonymText) {
            var concept = await _context.TagConcepts
                .Include(tc => tc.Tags)
                .FirstOrDefaultAsync(tc => tc.Id == tagConceptId);

            if (concept == null) return NotFound();

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var isAdmin = User.IsInRole("Admin");
            if (concept.UserId != currentUserId && !isAdmin) {
                return Forbid();
            }

            if (!TagService.IsInvalidPlaceholderTagText(synonymText)) {
                var text = synonymText.Trim();
                if (text.Length > 100) {
                    text = text[..100];
                }
                var normalized = text.ToLowerInvariant();

                var existsInSameConcept = concept.Tags.Any(t => t.NormalizedText == normalized);
                if (existsInSameConcept) {
                    TempData["SynonymError"] = _localizer["Tag_SynonymAlreadyExists"].Value;
                } else {
                    _context.Tags.Add(new Tag {
                        TagConceptId = tagConceptId,
                        TagText = text,
                        NormalizedText = normalized,
                        LanguageCode = GetCurrentLanguageCode(),
                        IsCanonical = false
                    });
                    await _context.SaveChangesAsync();
                }
            }

            return RedirectToAction(nameof(Disambiguation), new { id = tagConceptId });
        }

        // POST: /Tag/MergeConcept
        // 指定した別のタグ概念（sourceConceptId）をこのタグ概念（tagConceptId）に明示的に統合する
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> MergeConcept(long tagConceptId, long sourceConceptId) {
            var targetConcept = await _context.TagConcepts
                .Include(tc => tc.Tags)
                .FirstOrDefaultAsync(tc => tc.Id == tagConceptId);

            if (targetConcept == null) return NotFound();

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var isAdmin = User.IsInRole("Admin");
            if (targetConcept.UserId != currentUserId && !isAdmin) {
                return Forbid();
            }

            if (sourceConceptId <= 0 || sourceConceptId == tagConceptId) {
                TempData["MergeError"] = _localizer["Tag_MergeInvalidTarget"].Value;
                return RedirectToAction(nameof(Disambiguation), new { id = tagConceptId });
            }

            var sourceConcept = await _context.TagConcepts
                .Include(tc => tc.Tags)
                .FirstOrDefaultAsync(tc => tc.Id == sourceConceptId);

            if (sourceConcept == null) {
                TempData["MergeError"] = _localizer["Tag_MergeTargetNotFound"].Value;
                return RedirectToAction(nameof(Disambiguation), new { id = tagConceptId });
            }

            if (!isAdmin && sourceConcept.UserId != currentUserId) {
                TempData["MergeError"] = _localizer["Tag_MergeOwnedByOther"].Value;
                return RedirectToAction(nameof(Disambiguation), new { id = tagConceptId });
            }

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync()
                : null;

            // 1. PostTags と Tags の重複考慮付き移行（PostTag -> Tag の Cascade Delete に注意）
            var sourcePostTags = await _context.PostTags
                .Where(pt => pt.TagConceptId == sourceConceptId)
                .ToListAsync();
            var targetPostTags = await _context.PostTags
                .Where(pt => pt.TagConceptId == tagConceptId)
                .ToListAsync();

            var existingPostTagPairs = targetPostTags
                .Select(pt => (pt.PostId, pt.TagId))
                .ToHashSet();

            var tagsToDelete = new List<Tag>();
            foreach (var srcTag in sourceConcept.Tags.ToList()) {
                var dstTag = targetConcept.Tags.FirstOrDefault(t => t.NormalizedText == srcTag.NormalizedText);
                var ptsForSrcTag = sourcePostTags.Where(pt => pt.TagId == srcTag.Id).ToList();

                if (dstTag != null) {
                    foreach (var pt in ptsForSrcTag) {
                        if (existingPostTagPairs.Add((pt.PostId, dstTag.Id))) {
                            pt.TagId = dstTag.Id;
                            pt.TagConceptId = tagConceptId;
                        } else {
                            _context.PostTags.Remove(pt);
                        }
                    }
                    tagsToDelete.Add(srcTag);
                } else {
                    foreach (var pt in ptsForSrcTag) {
                        pt.TagConceptId = tagConceptId;
                    }
                    srcTag.TagConceptId = tagConceptId;
                    srcTag.IsCanonical = false;
                }
            }

            foreach (var orphanPt in sourcePostTags.Where(pt => pt.TagConceptId == sourceConceptId)) {
                orphanPt.TagConceptId = tagConceptId;
            }

            await _context.SaveChangesAsync();

            if (tagsToDelete.Count > 0) {
                _context.Tags.RemoveRange(tagsToDelete);
                await _context.SaveChangesAsync();
            }

            // 2. ImageTags の重複考慮付き移行
            var sourceImageTags = await _context.ImageTags
                .Where(it => it.TagConceptId == sourceConceptId)
                .ToListAsync();
            var targetImageIds = (await _context.ImageTags
                    .Where(it => it.TagConceptId == tagConceptId)
                    .Select(it => it.ImageId)
                    .ToListAsync())
                .ToHashSet();

            foreach (var it in sourceImageTags) {
                if (targetImageIds.Add(it.ImageId)) {
                    it.TagConceptId = tagConceptId;
                } else {
                    _context.ImageTags.Remove(it);
                }
            }
            await _context.SaveChangesAsync();

            // 3. TagRelationships の重複・自己参照除去付き移行
            var involvedRelationships = await _context.TagRelationships
                .Where(r => r.SubjectConceptId == sourceConceptId
                    || r.ObjectConceptId == sourceConceptId
                    || r.SubjectConceptId == tagConceptId
                    || r.ObjectConceptId == tagConceptId)
                .ToListAsync();

            var targetRelKeys = involvedRelationships
                .Where(r => r.SubjectConceptId != sourceConceptId && r.ObjectConceptId != sourceConceptId)
                .Select(r => (r.SubjectConceptId, r.ObjectConceptId, r.Predicate))
                .ToHashSet();

            var sourceRels = involvedRelationships
                .Where(r => r.SubjectConceptId == sourceConceptId || r.ObjectConceptId == sourceConceptId)
                .ToList();

            _context.TagRelationships.RemoveRange(sourceRels);
            await _context.SaveChangesAsync();

            foreach (var rel in sourceRels) {
                var newSubjectId = rel.SubjectConceptId == sourceConceptId ? tagConceptId : rel.SubjectConceptId;
                var newObjectId = rel.ObjectConceptId == sourceConceptId ? tagConceptId : rel.ObjectConceptId;

                if (newSubjectId == newObjectId) {
                    continue;
                }

                if (rel.Predicate == "related" && targetRelKeys.Contains((newObjectId, newSubjectId, "related"))) {
                    continue;
                }

                if (targetRelKeys.Add((newSubjectId, newObjectId, rel.Predicate))) {
                    _context.TagRelationships.Add(new TagRelationship {
                        SubjectConceptId = newSubjectId,
                        ObjectConceptId = newObjectId,
                        Predicate = rel.Predicate
                    });
                }
            }
            await _context.SaveChangesAsync();

            // 4. 統合先の補足説明が空なら統合元の補足説明を引き継ぎ、統合元概念を削除
            if (string.IsNullOrWhiteSpace(targetConcept.Description) && !string.IsNullOrWhiteSpace(sourceConcept.Description)) {
                targetConcept.Description = sourceConcept.Description;
            }

            _context.TagConcepts.Remove(sourceConcept);
            await _context.SaveChangesAsync();

            if (transaction != null) {
                await transaction.CommitAsync();
            }

            TempData["MergeSuccess"] = _localizer["Tag_MergeSuccess"].Value;
            return RedirectToAction(nameof(Disambiguation), new { id = tagConceptId });
        }

        // POST: /Tag/RemoveSynonym
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RemoveSynonym(long tagId, long tagConceptId) {
            var concept = await _context.TagConcepts
                .Include(tc => tc.Tags)
                .FirstOrDefaultAsync(tc => tc.Id == tagConceptId);

            if (concept != null) {
                var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (concept.UserId == currentUserId || User.IsInRole("Admin")) {
                    var tag = concept.Tags.FirstOrDefault(t => t.Id == tagId);
                    if (tag != null && !tag.IsCanonical && concept.Tags.Count > 1) {
                        var fallbackTag = concept.Tags.FirstOrDefault(t => t.Id != tagId && t.IsCanonical)
                            ?? concept.Tags.First(t => t.Id != tagId);

                        var affectedPostTags = await _context.PostTags
                            .Where(pt => pt.TagId == tagId)
                            .ToListAsync();

                        if (affectedPostTags.Count > 0) {
                            var affectedPostIds = affectedPostTags.Select(pt => pt.PostId).ToList();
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
                            await _context.SaveChangesAsync();
                        }

                        _context.Tags.Remove(tag);
                        await _context.SaveChangesAsync();
                    }
                }
            }

            return RedirectToAction(nameof(Disambiguation), new { id = tagConceptId });
        }

        // POST: /Tag/SetCanonicalTag
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SetCanonicalTag(long tagId, long tagConceptId) {
            var concept = await _context.TagConcepts
                .Include(tc => tc.Tags)
                .FirstOrDefaultAsync(tc => tc.Id == tagConceptId);

            if (concept == null) return NotFound();

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (concept.UserId != currentUserId && !User.IsInRole("Admin")) {
                return Forbid();
            }

            var tag = concept.Tags.FirstOrDefault(t => t.Id == tagId);
            if (tag != null && !tag.IsCanonical) {
                foreach (var t in concept.Tags) {
                    t.IsCanonical = t.Id == tagId;
                }
                await _context.SaveChangesAsync();
            }

            return RedirectToAction(nameof(Disambiguation), new { id = tagConceptId });
        }

        // POST: /Tag/AddRelationship
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AddRelationship(long tagConceptId, string predicate, string targetTagText, long? targetConceptId = null) {
            var concept = await _context.TagConcepts
                .FirstOrDefaultAsync(tc => tc.Id == tagConceptId);

            if (concept == null) return NotFound();

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (concept.UserId != currentUserId && !User.IsInRole("Admin")) {
                return Forbid();
            }

            TagConcept? targetConcept = null;
            if (targetConceptId.HasValue && targetConceptId.Value > 0) {
                var candidate = await _context.TagConcepts
                    .Include(tc => tc.Tags)
                    .FirstOrDefaultAsync(tc => tc.Id == targetConceptId.Value);

                if (candidate != null && (string.IsNullOrWhiteSpace(targetTagText)
                    || candidate.Tags.Any(t => string.Equals(t.TagText, targetTagText.Trim(), StringComparison.OrdinalIgnoreCase)))) {
                    targetConcept = candidate;
                }
            }

            if (targetConcept == null && !string.IsNullOrWhiteSpace(targetTagText)) {
                var targetConcepts = await _tagService.GetOrCreateTagConceptsAsync(new[] { targetTagText }, currentUserId);
                targetConcept = targetConcepts.FirstOrDefault();
            }

            if (targetConcept != null && targetConcept.Id != tagConceptId) {
                if (predicate == "broader") {
                    var exists = await _context.TagRelationships.AnyAsync(r =>
                        r.SubjectConceptId == tagConceptId &&
                        r.ObjectConceptId == targetConcept.Id &&
                        r.Predicate == "broader");

                    if (!exists) {
                        _context.TagRelationships.Add(new TagRelationship {
                            SubjectConceptId = tagConceptId,
                            ObjectConceptId = targetConcept.Id,
                            Predicate = "broader"
                        });
                        await _context.SaveChangesAsync();
                    }
                } else if (predicate == "narrower") {
                    var exists = await _context.TagRelationships.AnyAsync(r =>
                        r.SubjectConceptId == targetConcept.Id &&
                        r.ObjectConceptId == tagConceptId &&
                        r.Predicate == "broader");

                    if (!exists) {
                        _context.TagRelationships.Add(new TagRelationship {
                            SubjectConceptId = targetConcept.Id,
                            ObjectConceptId = tagConceptId,
                            Predicate = "broader"
                        });
                        await _context.SaveChangesAsync();
                    }
                } else if (predicate == "related") {
                    var exists = await _context.TagRelationships.AnyAsync(r =>
                        r.Predicate == "related" &&
                        ((r.SubjectConceptId == tagConceptId && r.ObjectConceptId == targetConcept.Id) ||
                         (r.SubjectConceptId == targetConcept.Id && r.ObjectConceptId == tagConceptId)));

                    if (!exists) {
                        _context.TagRelationships.Add(new TagRelationship {
                            SubjectConceptId = tagConceptId,
                            ObjectConceptId = targetConcept.Id,
                            Predicate = "related"
                        });
                        await _context.SaveChangesAsync();
                    }
                }
            }

            return RedirectToAction(nameof(Disambiguation), new { id = tagConceptId });
        }

        // POST: /Tag/RemoveRelationship
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RemoveRelationship(long relationshipId, long tagConceptId) {
            var rel = await _context.TagRelationships
                .FirstOrDefaultAsync(r => r.Id == relationshipId);

            if (rel != null) {
                var concept = await _context.TagConcepts
                    .FirstOrDefaultAsync(tc => tc.Id == tagConceptId);

                var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (concept != null && (concept.UserId == currentUserId || User.IsInRole("Admin"))) {
                    _context.TagRelationships.Remove(rel);
                    await _context.SaveChangesAsync();
                }
            }
            return RedirectToAction(nameof(Disambiguation), new { id = tagConceptId });
        }

        // POST: /Tag/DeleteConcept
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteConcept(long tagConceptId) {
            var concept = await _context.TagConcepts
                .Include(tc => tc.Tags)
                .FirstOrDefaultAsync(tc => tc.Id == tagConceptId);

            if (concept == null) {
                return NotFound();
            }

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(currentUserId)) {
                return Challenge();
            }

            var isAdmin = User.IsInRole("Admin");
            if (concept.UserId != currentUserId && !isAdmin) {
                return Forbid();
            }

            if (!isAdmin) {
                var usedByOtherPosts = await _context.PostTags
                    .AnyAsync(pt => pt.TagConceptId == tagConceptId && pt.Post.UserId != currentUserId);
                var usedByOtherImages = await _context.ImageTags
                    .AnyAsync(it => it.TagConceptId == tagConceptId && it.Image.UserId != currentUserId);

                if (usedByOtherPosts || usedByOtherImages) {
                    TempData["DeleteError"] = _localizer["Tag_DeleteUsedByOthers"].Value;
                    return RedirectToAction(nameof(Disambiguation), new { id = tagConceptId });
                }
            }

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync()
                : null;

            var rels = await _context.TagRelationships
                .Where(r => r.SubjectConceptId == tagConceptId || r.ObjectConceptId == tagConceptId)
                .ToListAsync();
            if (rels.Count > 0) {
                _context.TagRelationships.RemoveRange(rels);
            }

            var postTags = await _context.PostTags
                .Where(pt => pt.TagConceptId == tagConceptId)
                .ToListAsync();
            if (postTags.Count > 0) {
                _context.PostTags.RemoveRange(postTags);
            }

            var imageTags = await _context.ImageTags
                .Where(it => it.TagConceptId == tagConceptId)
                .ToListAsync();
            if (imageTags.Count > 0) {
                _context.ImageTags.RemoveRange(imageTags);
            }

            _context.Tags.RemoveRange(concept.Tags);
            _context.TagConcepts.Remove(concept);
            await _context.SaveChangesAsync();

            if (transaction != null) {
                await transaction.CommitAsync();
            }

            return RedirectToAction(nameof(Index));
        }
    }
}