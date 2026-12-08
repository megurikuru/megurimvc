using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Meguri.Data;
using Meguri.Models;
using Meguri.ViewModels.Tag;
using Meguri.ViewModels.Shared;
using Meguri.Services;

namespace Meguri.Controllers {
    public class TagController : Controller {
        private readonly ApplicationDbContext _context;
        private readonly ITagService _tagService;
        private readonly IStringLocalizer<SharedResource> _localizer;

        public TagController(ApplicationDbContext context, ITagService tagService, IStringLocalizer<SharedResource> localizer) {
            _context = context;
            _tagService = tagService;
            _localizer = localizer;
        }

        // GET: /Tag
        public async Task<IActionResult> Index(string? q, int? skip) {
            const int pageSize = 10;

            // 総件数の取得 (SQL)
            int totalCount;
            if (!string.IsNullOrWhiteSpace(q)) {
                var keywordPattern = $"%{q.Trim()}%";
                totalCount = await _context.Database
                    .SqlQuery<int>($@"
                        SELECT COUNT(DISTINCT tc.""Id"") AS ""Value""
                        FROM ""TagConcepts"" tc
                        INNER JOIN ""Tags"" t ON tc.""Id"" = t.""TagConceptId""
                        WHERE t.""TagText"" LIKE {keywordPattern}")
                    .SingleAsync();
            } else {
                totalCount = await _context.TagConcepts.CountAsync();
            }

            var resolvedSkip = skip.HasValue && skip.Value > 0 ? skip.Value : 0;
            if (resolvedSkip >= totalCount) {
                resolvedSkip = Math.Max(0, totalCount - pageSize);
            }

            // データの取得 (SQLで投稿数の多い順にIDを取得し、Include後も順序を維持)
            List<long> orderedConceptIds;
            if (!string.IsNullOrWhiteSpace(q)) {
                var keywordPattern = $"%{q.Trim()}%";
                orderedConceptIds = await _context.Database
                    .SqlQuery<long>($@"
                        SELECT tc.""Id"" AS ""Value""
                        FROM ""TagConcepts"" tc
                        INNER JOIN ""Tags"" t ON tc.""Id"" = t.""TagConceptId""
                        LEFT JOIN ""PostTags"" pt ON tc.""Id"" = pt.""TagConceptId""
                        LEFT JOIN ""ImageTags"" it ON tc.""Id"" = it.""TagConceptId""
                        WHERE t.""TagText"" LIKE {keywordPattern}
                        GROUP BY tc.""Id""
                        ORDER BY COUNT(DISTINCT pt.""PostId"") DESC, COUNT(DISTINCT it.""Id"") DESC, tc.""Id"" ASC
                        LIMIT {pageSize} OFFSET {resolvedSkip}")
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
                        LIMIT {pageSize} OFFSET {resolvedSkip}")
                    .ToListAsync();
            }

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
                    .ToDictionaryAsync(tc => tc.Id);

                concepts = orderedConceptIds
                    .Where(id => conceptMap.ContainsKey(id))
                    .Select(id => conceptMap[id])
                    .ToList();
            } else {
                concepts = new List<TagConcept>();
            }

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
                .FromSqlInterpolated($"SELECT * FROM \"TagConcepts\" WHERE \"Id\" = {conceptId}")
                .AsNoTracking()
                .AsSplitQuery()
                .Include(tc => tc.Tags)
                .Include(tc => tc.User)
                .Include(tc => tc.SubjectRelationships).ThenInclude(sr => sr.ObjectConcept).ThenInclude(oc => oc.Tags)
                .Include(tc => tc.ObjectRelationships).ThenInclude(or => or.SubjectConcept).ThenInclude(sc => sc.Tags)
                .FirstOrDefaultAsync();

            if (concept == null) return NotFound();

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var isAuthenticated = User.Identity?.IsAuthenticated == true && !string.IsNullOrEmpty(currentUserId);
            var canEdit = concept.UserId == currentUserId || User.IsInRole("Admin");

            bool showSexual = false;
            bool showViolence = false;
            if (isAuthenticated) {
                var currentUser = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == currentUserId);
                var isAdult = currentUser?.IsAdult() == true;
                showSexual = isAdult && currentUser!.ShowSexual;
                showViolence = isAdult && currentUser!.ShowViolence;
            }

            // PostTags の件数取得とデータ取得 (SQL)
            int postTagsTotalCount;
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

            var resolvedPostSkip = postSkip.HasValue && postSkip.Value > 0 ? postSkip.Value : 0;
            if (resolvedPostSkip >= postTagsTotalCount) {
                resolvedPostSkip = Math.Max(0, postTagsTotalCount - pageSize);
            }

            List<PostTag> postTags;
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
                    .AsNoTracking()
                    .AsSplitQuery()
                    .Include(pt => pt.Post).ThenInclude(p => p.User)
                    .Include(pt => pt.Post).ThenInclude(p => p.Fandom).ThenInclude(f => f.Translations)
                    .Include(pt => pt.Post).ThenInclude(p => p.PostImages).ThenInclude(pi => pi.Image)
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
                    .AsNoTracking()
                    .AsSplitQuery()
                    .Include(pt => pt.Post).ThenInclude(p => p.User)
                    .Include(pt => pt.Post).ThenInclude(p => p.Fandom).ThenInclude(f => f.Translations)
                    .Include(pt => pt.Post).ThenInclude(p => p.PostImages).ThenInclude(pi => pi.Image)
                    .Include(pt => pt.Post).ThenInclude(p => p.Reactions)
                    .ToListAsync();
            }

            // ImageTags の件数取得とデータ取得 (SQL)
            var imageTagsTotalCount = await _context.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS \"Value\" FROM \"ImageTags\" WHERE \"TagConceptId\" = {conceptId}")
                .SingleAsync();

            var resolvedImageSkip = imageSkip.HasValue && imageSkip.Value > 0 ? imageSkip.Value : 0;
            if (resolvedImageSkip >= imageTagsTotalCount) {
                resolvedImageSkip = Math.Max(0, imageTagsTotalCount - pageSize);
            }

            var imageTags = await _context.ImageTags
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

            var primaryTag = concept.GetPrimaryTagText($"Tag#{concept.Id}");

            var viewModel = new TagDetailsViewModel {
                Concept = concept,
                PrimaryTag = primaryTag,
                CanEdit = canEdit,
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

        // GET: /Tag/Search?q=... (AJAX オートコンプリート)
        [HttpGet]
        public async Task<IActionResult> Search(string q) {
            var results = await _tagService.SearchTagsAsync(q, 10);
            return Json(results);
        }

        // GET: /Tag/Disambiguation/5
        [Authorize]
        public async Task<IActionResult> Disambiguation(long id) {
            var concept = await _context.TagConcepts
                .FromSqlInterpolated($"SELECT * FROM \"TagConcepts\" WHERE \"Id\" = {id}")
                .Include(tc => tc.Tags)
                .Include(tc => tc.SubjectRelationships).ThenInclude(sr => sr.ObjectConcept).ThenInclude(oc => oc.Tags)
                .Include(tc => tc.ObjectRelationships).ThenInclude(or => or.SubjectConcept).ThenInclude(sc => sc.Tags)
                .FirstOrDefaultAsync();

            if (concept == null) return NotFound();

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var canEdit = concept.UserId == currentUserId || User.IsInRole("Admin");

            var primaryTag = concept.GetPrimaryTagText($"Tag#{concept.Id}");

            var vm = new DisambiguationViewModel {
                TagConceptId = concept.Id,
                PrimaryTagText = primaryTag,
                Category = concept.Category,
                CanEdit = canEdit,
                Synonyms = concept.Tags
                    .Where(t => t.TagText != primaryTag)
                    .Select(t => new SynonymDto {
                        TagId = t.Id,
                        Text = t.TagText
                    }).ToList(),

                BroaderConcepts = concept.SubjectRelationships
                    .Where(r => r.Predicate == "broader")
                    .Select(r => new RelatedConceptDto {
                        RelationshipId = r.Id,
                        ConceptId = r.ObjectConceptId,
                        Text = r.ObjectConcept.GetPrimaryTagText()
                    }).ToList(),

                NarrowerConcepts = concept.ObjectRelationships
                    .Where(r => r.Predicate == "broader")
                    .Select(r => new RelatedConceptDto {
                        RelationshipId = r.Id,
                        ConceptId = r.SubjectConceptId,
                        Text = r.SubjectConcept.GetPrimaryTagText()
                    }).ToList(),

                RelatedConcepts = concept.SubjectRelationships
                    .Where(r => r.Predicate == "related")
                    .Select(r => new RelatedConceptDto {
                        RelationshipId = r.Id,
                        ConceptId = r.ObjectConceptId,
                        Text = r.ObjectConcept.GetPrimaryTagText()
                    })
                    .Concat(concept.ObjectRelationships
                        .Where(r => r.Predicate == "related")
                        .Select(r => new RelatedConceptDto {
                            RelationshipId = r.Id,
                            ConceptId = r.SubjectConceptId,
                            Text = r.SubjectConcept.GetPrimaryTagText()
                        }))
                    .ToList()
            };

            return View(vm);
        }

        // POST: /Tag/AddSynonym
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AddSynonym(long tagConceptId, string synonymText) {
            var concept = await _context.TagConcepts
                .FromSqlInterpolated($"SELECT * FROM \"TagConcepts\" WHERE \"Id\" = {tagConceptId}")
                .FirstOrDefaultAsync();

            if (concept == null) return NotFound();

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var isAdmin = User.IsInRole("Admin");
            if (concept.UserId != currentUserId && !isAdmin) {
                return Forbid();
            }

            if (!string.IsNullOrWhiteSpace(synonymText)) {
                var text = synonymText.Trim();
                var normalized = text.ToLowerInvariant();

                var existingTag = await _context.Tags
                    .Include(t => t.TagConcept)
                    .FirstOrDefaultAsync(t => t.NormalizedText == normalized);

                if (existingTag == null) {
                    await _context.Database.ExecuteSqlInterpolatedAsync($@"
                        INSERT INTO ""Tags"" (""TagConceptId"", ""TagText"", ""NormalizedText"", ""LanguageCode"", ""IsCanonical"")
                        VALUES ({tagConceptId}, {text}, {normalized}, 'ja', false)
                        ON CONFLICT (""NormalizedText"") DO NOTHING");
                } else if (existingTag.TagConceptId == tagConceptId) {
                    TempData["SynonymError"] = _localizer["Tag_SynonymAlreadyExists"].Value;
                } else {
                    var sourceConceptId = existingTag.TagConceptId;
                    var canMergeSource = isAdmin || existingTag.TagConcept.UserId == currentUserId;
                    if (!canMergeSource) {
                        TempData["SynonymError"] = _localizer["Tag_SynonymOwnedByOther"].Value;
                    } else {
                        await using var transaction = await _context.Database.BeginTransactionAsync();

                        await _context.Database.ExecuteSqlInterpolatedAsync($@"
                            UPDATE ""PostTags""
                            SET ""TagConceptId"" = {tagConceptId}
                            WHERE ""TagConceptId"" = {sourceConceptId}");

                        await _context.Database.ExecuteSqlInterpolatedAsync($@"
                            DELETE FROM ""ImageTags"" it_src
                            WHERE it_src.""TagConceptId"" = {sourceConceptId}
                              AND EXISTS (
                                  SELECT 1 FROM ""ImageTags"" it_dst
                                  WHERE it_dst.""ImageId"" = it_src.""ImageId""
                                    AND it_dst.""TagConceptId"" = {tagConceptId}
                              )");
                        await _context.Database.ExecuteSqlInterpolatedAsync($@"
                            UPDATE ""ImageTags""
                            SET ""TagConceptId"" = {tagConceptId}
                            WHERE ""TagConceptId"" = {sourceConceptId}");

                        await _context.Database.ExecuteSqlInterpolatedAsync($@"
                            DELETE FROM ""TagRelationships"" tr_src
                            WHERE tr_src.""SubjectConceptId"" = {sourceConceptId}
                              AND (
                                  tr_src.""ObjectConceptId"" = {tagConceptId}
                                  OR EXISTS (
                                      SELECT 1 FROM ""TagRelationships"" tr_dst
                                      WHERE tr_dst.""SubjectConceptId"" = {tagConceptId}
                                        AND tr_dst.""ObjectConceptId"" = tr_src.""ObjectConceptId""
                                        AND tr_dst.""Predicate"" = tr_src.""Predicate""
                                  )
                                  OR (
                                      tr_src.""Predicate"" = 'related'
                                      AND EXISTS (
                                          SELECT 1 FROM ""TagRelationships"" tr_rev
                                          WHERE tr_rev.""SubjectConceptId"" = tr_src.""ObjectConceptId""
                                            AND tr_rev.""ObjectConceptId"" = {tagConceptId}
                                            AND tr_rev.""Predicate"" = 'related'
                                      )
                                  )
                              )");
                        await _context.Database.ExecuteSqlInterpolatedAsync($@"
                            UPDATE ""TagRelationships""
                            SET ""SubjectConceptId"" = {tagConceptId}
                            WHERE ""SubjectConceptId"" = {sourceConceptId}");

                        await _context.Database.ExecuteSqlInterpolatedAsync($@"
                            DELETE FROM ""TagRelationships"" tr_src
                            WHERE tr_src.""ObjectConceptId"" = {sourceConceptId}
                              AND (
                                  tr_src.""SubjectConceptId"" = {tagConceptId}
                                  OR EXISTS (
                                      SELECT 1 FROM ""TagRelationships"" tr_dst
                                      WHERE tr_dst.""SubjectConceptId"" = tr_src.""SubjectConceptId""
                                        AND tr_dst.""ObjectConceptId"" = {tagConceptId}
                                        AND tr_dst.""Predicate"" = tr_src.""Predicate""
                                  )
                                  OR (
                                      tr_src.""Predicate"" = 'related'
                                      AND EXISTS (
                                          SELECT 1 FROM ""TagRelationships"" tr_rev
                                          WHERE tr_rev.""SubjectConceptId"" = {tagConceptId}
                                            AND tr_rev.""ObjectConceptId"" = tr_src.""SubjectConceptId""
                                            AND tr_rev.""Predicate"" = 'related'
                                      )
                                  )
                              )");
                        await _context.Database.ExecuteSqlInterpolatedAsync($@"
                            UPDATE ""TagRelationships""
                            SET ""ObjectConceptId"" = {tagConceptId}
                            WHERE ""ObjectConceptId"" = {sourceConceptId}");

                        await _context.Database.ExecuteSqlInterpolatedAsync($@"
                            UPDATE ""Tags""
                            SET ""TagConceptId"" = {tagConceptId}, ""IsCanonical"" = false
                            WHERE ""TagConceptId"" = {sourceConceptId}");

                        await _context.Database.ExecuteSqlInterpolatedAsync($@"
                            DELETE FROM ""TagConcepts""
                            WHERE ""Id"" = {sourceConceptId}");

                        await transaction.CommitAsync();
                    }
                }
            }

            return RedirectToAction(nameof(Disambiguation), new { id = tagConceptId });
        }

        // POST: /Tag/RemoveSynonym
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RemoveSynonym(long tagId, long tagConceptId) {
            var tag = await _context.Tags
                .FromSqlInterpolated($"SELECT * FROM \"Tags\" WHERE \"Id\" = {tagId} AND \"TagConceptId\" = {tagConceptId}")
                .FirstOrDefaultAsync();

            if (tag != null && !tag.IsCanonical) {
                var concept = await _context.TagConcepts
                    .FromSqlInterpolated($"SELECT * FROM \"TagConcepts\" WHERE \"Id\" = {tagConceptId}")
                    .FirstOrDefaultAsync();

                var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (concept != null && (concept.UserId == currentUserId || User.IsInRole("Admin"))) {
                    var totalTagCount = await _context.Database
                        .SqlQuery<int>($"SELECT COUNT(*) AS \"Value\" FROM \"Tags\" WHERE \"TagConceptId\" = {tagConceptId}")
                        .SingleAsync();

                    if (totalTagCount > 1) {
                        await _context.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM \"Tags\" WHERE \"Id\" = {tagId}");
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
                .FromSqlInterpolated($"SELECT * FROM \"TagConcepts\" WHERE \"Id\" = {tagConceptId}")
                .FirstOrDefaultAsync();

            if (concept == null) return NotFound();

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (concept.UserId != currentUserId && !User.IsInRole("Admin")) {
                return Forbid();
            }

            var tag = await _context.Tags
                .FromSqlInterpolated($"SELECT * FROM \"Tags\" WHERE \"Id\" = {tagId} AND \"TagConceptId\" = {tagConceptId}")
                .FirstOrDefaultAsync();

            if (tag != null && !tag.IsCanonical) {
                await using var transaction = await _context.Database.BeginTransactionAsync();

                await _context.Database.ExecuteSqlInterpolatedAsync($@"
                    UPDATE ""Tags""
                    SET ""IsCanonical"" = false
                    WHERE ""TagConceptId"" = {tagConceptId}");

                await _context.Database.ExecuteSqlInterpolatedAsync($@"
                    UPDATE ""Tags""
                    SET ""IsCanonical"" = true
                    WHERE ""Id"" = {tagId} AND ""TagConceptId"" = {tagConceptId}");

                await transaction.CommitAsync();
            }

            return RedirectToAction(nameof(Disambiguation), new { id = tagConceptId });
        }

        // POST: /Tag/AddRelationship
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AddRelationship(long tagConceptId, string predicate, string targetTagText) {
            var concept = await _context.TagConcepts
                .FromSqlInterpolated($"SELECT * FROM \"TagConcepts\" WHERE \"Id\" = {tagConceptId}")
                .FirstOrDefaultAsync();

            if (concept == null) return NotFound();

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (concept.UserId != currentUserId && !User.IsInRole("Admin")) {
                return Forbid();
            }

            if (!string.IsNullOrWhiteSpace(targetTagText)) {
                var targetConcepts = await _tagService.GetOrCreateTagConceptsAsync(new[] { targetTagText }, currentUserId);
                var targetConcept = targetConcepts.FirstOrDefault();

                if (targetConcept != null && targetConcept.Id != tagConceptId) {
                    if (predicate == "broader") {
                        var existsCount = await _context.Database
                            .SqlQuery<int>($"SELECT COUNT(*) AS \"Value\" FROM \"TagRelationships\" WHERE \"SubjectConceptId\" = {tagConceptId} AND \"ObjectConceptId\" = {targetConcept.Id} AND \"Predicate\" = 'broader'")
                            .SingleAsync();

                        if (existsCount == 0) {
                            await _context.Database.ExecuteSqlInterpolatedAsync($@"
                                INSERT INTO ""TagRelationships"" (""SubjectConceptId"", ""ObjectConceptId"", ""Predicate"")
                                VALUES ({tagConceptId}, {targetConcept.Id}, 'broader')");
                        }
                    } else if (predicate == "narrower") {
                        var existsCount = await _context.Database
                            .SqlQuery<int>($"SELECT COUNT(*) AS \"Value\" FROM \"TagRelationships\" WHERE \"SubjectConceptId\" = {targetConcept.Id} AND \"ObjectConceptId\" = {tagConceptId} AND \"Predicate\" = 'broader'")
                            .SingleAsync();

                        if (existsCount == 0) {
                            await _context.Database.ExecuteSqlInterpolatedAsync($@"
                                INSERT INTO ""TagRelationships"" (""SubjectConceptId"", ""ObjectConceptId"", ""Predicate"")
                                VALUES ({targetConcept.Id}, {tagConceptId}, 'broader')");
                        }
                    } else if (predicate == "related") {
                        var existsCount = await _context.Database
                            .SqlQuery<int>($@"
                                SELECT COUNT(*) AS ""Value"" FROM ""TagRelationships"" 
                                WHERE (""SubjectConceptId"" = {tagConceptId} AND ""ObjectConceptId"" = {targetConcept.Id} AND ""Predicate"" = 'related')
                                   OR (""SubjectConceptId"" = {targetConcept.Id} AND ""ObjectConceptId"" = {tagConceptId} AND ""Predicate"" = 'related')")
                            .SingleAsync();

                        if (existsCount == 0) {
                            await _context.Database.ExecuteSqlInterpolatedAsync($@"
                                INSERT INTO ""TagRelationships"" (""SubjectConceptId"", ""ObjectConceptId"", ""Predicate"")
                                VALUES ({tagConceptId}, {targetConcept.Id}, 'related')");
                        }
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
                .FromSqlInterpolated($"SELECT * FROM \"TagRelationships\" WHERE \"Id\" = {relationshipId}")
                .FirstOrDefaultAsync();

            if (rel != null) {
                var concept = await _context.TagConcepts
                    .FromSqlInterpolated($"SELECT * FROM \"TagConcepts\" WHERE \"Id\" = {tagConceptId}")
                    .FirstOrDefaultAsync();

                var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (concept != null && (concept.UserId == currentUserId || User.IsInRole("Admin"))) {
                    await _context.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM \"TagRelationships\" WHERE \"Id\" = {relationshipId}");
                }
            }
            return RedirectToAction(nameof(Disambiguation), new { id = tagConceptId });
        }
    }
}