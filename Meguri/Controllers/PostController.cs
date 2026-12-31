using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Meguri.Data;
using Meguri.Models;
using Meguri.ViewModels.Post;
using Meguri.ViewModels.Shared;
using Meguri.Services;

namespace Meguri.Controllers {
    public class PostController : Controller {
        private const int MaxImagesPerPost = 16;
        private const int MaxTagsPerPost = 10;

        private readonly ApplicationDbContext _context;
        private readonly ITagService _tagService;
        private readonly IR2StorageService _r2StorageService;
        private readonly IImageProcessingService _imageProcessingService;
        private readonly IMarkdownService _markdownService;
        private readonly IStringLocalizer<SharedResource> _localizer;
        private readonly INotificationService _notificationService;
        private readonly ILogger<PostController> _logger;
        private readonly IAuditLogger _auditLogger;

        public PostController(
            ApplicationDbContext context,
            ITagService tagService,
            IR2StorageService r2StorageService,
            IImageProcessingService imageProcessingService,
            IMarkdownService markdownService,
            IStringLocalizer<SharedResource> localizer,
            INotificationService? notificationService = null,
            ILogger<PostController>? logger = null,
            IAuditLogger? auditLogger = null) {
            _context = context;
            _tagService = tagService;
            _r2StorageService = r2StorageService;
            _imageProcessingService = imageProcessingService;
            _markdownService = markdownService;
            _localizer = localizer;
            _notificationService = notificationService ?? new NotificationService(context);
            _logger = logger ?? NullLogger<PostController>.Instance;
            _auditLogger = auditLogger ?? NullAuditLogger.Instance;
        }

        private static List<TagInputItem> BuildTagInputItems(List<PostTagInputViewModel>? tagItems, List<string>? legacyTags) {
            if (tagItems != null && tagItems.Count > 0) {
                return tagItems
                    .Where(i => i != null && (!TagService.IsInvalidPlaceholderTagText(i.Text) || (i.ConceptId.HasValue && i.ConceptId.Value > 0)))
                    .Select(i => new TagInputItem {
                        Text = TagService.IsInvalidPlaceholderTagText(i.Text) ? string.Empty : i.Text!.Trim(),
                        ConceptId = i.ConceptId,
                        CreateNewConcept = i.CreateNewConcept,
                        Description = i.Description
                    })
                    .ToList();
            }

            if (legacyTags != null && legacyTags.Count > 0) {
                return legacyTags
                    .Where(t => !TagService.IsInvalidPlaceholderTagText(t))
                    .Select(t => new TagInputItem { Text = t.Trim() })
                    .ToList();
            }

            return new List<TagInputItem>();
        }

        private async Task<HashSet<long>> GetHomographConceptIdsAsync(IEnumerable<TagConcept> concepts) {
            var conceptList = concepts.Where(c => c != null).ToList();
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

        // GET: /Post
        public async Task<IActionResult> Index(int? fandomId, string? tag, string? search, int? skip, long? tagConceptId = null) {
            const int pageSize = 10;
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var isAuthenticated = User.Identity?.IsAuthenticated == true && !string.IsNullOrEmpty(currentUserId);

            var query = _context.Posts
                .AsNoTracking()
                .AsSplitQuery()
                .Include(p => p.User)
                .Include(p => p.Fandom).ThenInclude(f => f.Translations)
                .Include(p => p.PostImages).ThenInclude(pi => pi.Image)
                .Include(p => p.PostTags).ThenInclude(pt => pt.Tag)
                .Include(p => p.PostTags).ThenInclude(pt => pt.TagConcept).ThenInclude(tc => tc.Tags)
                .Include(p => p.PostTags).ThenInclude(pt => pt.TagConcept).ThenInclude(tc => tc.SubjectRelationships).ThenInclude(sr => sr.ObjectConcept).ThenInclude(oc => oc.Tags)
                .Include(p => p.Reactions)
                .AsQueryable();

            if (!isAuthenticated) {
                query = query.Where(p => p.IsPublic && !p.IsSexual && !p.IsViolence);
            } else {
                var currentUser = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == currentUserId);
                var isAdult = currentUser?.IsAdult() == true;
                var showSexual = isAdult && currentUser!.ShowSexual;
                var showViolence = isAdult && currentUser!.ShowViolence;
                query = query.Where(p => (!p.IsSexual || showSexual) && (!p.IsViolence || showViolence));
            }

            Fandom? currentFandom = null;
            if (fandomId.HasValue) {
                query = query.Where(p => p.FandomId == fandomId.Value);
                currentFandom = await _context.Fandoms
                    .AsNoTracking()
                    .Include(f => f.Translations)
                    .FirstOrDefaultAsync(f => f.Id == fandomId.Value);
            }

            if (tagConceptId.HasValue && tagConceptId.Value > 0) {
                query = query.Where(p => p.PostTags.Any(pt => pt.TagConceptId == tagConceptId.Value));
            } else if (!string.IsNullOrEmpty(tag)) {
                var normalized = tag.Trim().ToLowerInvariant();
                query = query.Where(p => p.PostTags.Any(pt => pt.TagConcept.Tags.Any(t => t.NormalizedText == normalized)));
            }

            if (!string.IsNullOrEmpty(search)) {
                query = query.Where(p => p.Subject.Contains(search) || p.Body.Contains(search));
            }

            var totalCount = await query.CountAsync();
            var resolvedSkip = skip.HasValue && skip.Value > 0 ? skip.Value : 0;
            if (resolvedSkip >= totalCount) {
                resolvedSkip = Math.Max(0, totalCount - pageSize);
            }

            var posts = await query
                .OrderByDescending(p => p.CreatedAt)
                .Skip(resolvedSkip)
                .Take(pageSize)
                .ToListAsync();

            var fandoms = await _context.Fandoms
                .AsNoTracking()
                .Include(f => f.Translations)
                .OrderBy(f => f.Id)
                .ToListAsync();
            var canPostToCurrentFandom = !fandomId.HasValue || (fandomId.Value != 1 && currentUserId != null && await IsJoinedAsync(fandomId.Value, currentUserId));

            var routeValues = new Dictionary<string, string>();
            if (currentFandom != null) {
                routeValues["fandomId"] = currentFandom.Id.ToString();
            }
            if (!string.IsNullOrEmpty(tag)) {
                routeValues["tag"] = tag;
            }
            if (!string.IsNullOrEmpty(search)) {
                routeValues["search"] = search;
            }

            var viewModel = new PostIndexViewModel {
                Posts = posts,
                Fandoms = fandoms,
                CurrentFandom = currentFandom,
                CurrentTag = tag,
                CurrentSearch = search,
                CanPostToCurrentFandom = canPostToCurrentFandom,
                Pagination = new PaginationViewModel {
                    Controller = "Post",
                    Action = "Index",
                    PageSize = pageSize,
                    TotalCount = totalCount,
                    Skip = resolvedSkip,
                    HasPrevious = resolvedSkip > 0,
                    HasNext = resolvedSkip + posts.Count < totalCount,
                    PreviousSkip = Math.Max(0, resolvedSkip - pageSize),
                    NextSkip = resolvedSkip + pageSize,
                    CurrentCount = posts.Count,
                    RouteValues = routeValues
                }
            };
            return View(viewModel);
        }

        // GET: /Post/Details/5
        public async Task<IActionResult> Details(long? id) {
            if (id == null) return NotFound();

            var post = await _context.Posts
                .AsNoTracking()
                .AsSplitQuery()
                .Include(p => p.User)
                .Include(p => p.Fandom).ThenInclude(f => f.Translations)
                .Include(p => p.PostImages).ThenInclude(pi => pi.Image)
                .Include(p => p.PostTags).ThenInclude(pt => pt.Tag)
                .Include(p => p.PostTags).ThenInclude(pt => pt.TagConcept).ThenInclude(tc => tc.Tags)
                .Include(p => p.PostTags).ThenInclude(pt => pt.TagConcept).ThenInclude(tc => tc.SubjectRelationships).ThenInclude(sr => sr.ObjectConcept).ThenInclude(oc => oc.Tags)
                .Include(p => p.PostTags).ThenInclude(pt => pt.TagConcept).ThenInclude(tc => tc.ObjectRelationships).ThenInclude(or => or.SubjectConcept).ThenInclude(sc => sc.Tags)
                .Include(p => p.Reactions)
                .Include(p => p.Comments).ThenInclude(c => c.User)
                .Include(p => p.Comments).ThenInclude(c => c.CommentImages)
                .Include(p => p.Comments).ThenInclude(c => c.Reactions)
                .FirstOrDefaultAsync(p => p.Id == id);

            if (post == null) return NotFound();
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var isAuthorOrAdmin = !string.IsNullOrEmpty(currentUserId) && (post.UserId == currentUserId || User.IsInRole("Admin"));
            if (User.Identity?.IsAuthenticated != true) {
                if (!post.IsPublic || post.IsSexual || post.IsViolence) {
                    return NotFound();
                }
            } else if (!isAuthorOrAdmin && (post.IsSexual || post.IsViolence)) {
                var currentUser = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == currentUserId);
                var isAdult = currentUser?.IsAdult() == true;
                var showSexual = isAdult && currentUser!.ShowSexual;
                var showViolence = isAdult && currentUser!.ShowViolence;
                if ((post.IsSexual && !showSexual) || (post.IsViolence && !showViolence)) {
                    return NotFound();
                }
            }

            // 多階層パンくず用：投稿先の界隈の祖先を最上位から順に取得する。
            var ancestors = new List<Fandom>();
            var parentId = post.Fandom?.ParentFandomId;
            var visited = new HashSet<int> { post.FandomId };
            while (parentId.HasValue && visited.Add(parentId.Value)) {
                var ancestor = await _context.Fandoms
                    .AsNoTracking()
                    .Include(f => f.Translations)
                    .FirstOrDefaultAsync(f => f.Id == parentId.Value);
                if (ancestor == null) break;
                ancestors.Insert(0, ancestor);
                parentId = ancestor.ParentFandomId;
            }

            // 閲覧カウントアップ（AsNoTrackingを維持しつつ対象行のみ直接更新）
            if (_context.Database.IsRelational()) {
                await _context.Posts
                    .Where(p => p.Id == post.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.ViewCount, p => p.ViewCount + 1));
            } else {
                var tracked = await _context.Posts.FirstOrDefaultAsync(p => p.Id == post.Id);
                if (tracked != null) {
                    tracked.ViewCount++;
                    await _context.SaveChangesAsync();
                }
            }
            post.ViewCount++;

            if (User.Identity?.IsAuthenticated == true && !string.IsNullOrEmpty(currentUserId)) {
                await _notificationService.MarkPostReadAsync(currentUserId, post.Id);
            }

            var homographConceptIds = await GetHomographConceptIdsAsync(
                post.PostTags.Where(pt => pt.TagConcept != null).Select(pt => pt.TagConcept));

            var viewModel = new PostDetailsViewModel {
                Post = post,
                DisplayTitle = string.IsNullOrWhiteSpace(post.Subject) ? _localizer["Post_Untitled"].Value : post.Subject,
                RenderedBodyHtml = post.UseMarkdown ? _markdownService.ToSafeHtml(post.Body) : string.Empty,
                IsAuthor = isAuthorOrAdmin,
                Ancestors = ancestors,
                HomographConceptIds = homographConceptIds
            };

            return View(viewModel);
        }

        // POST: /Post/PreviewMarkdown
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public IActionResult PreviewMarkdown([FromBody] MarkdownPreviewRequest? request) {
            var html = _markdownService.ToSafeHtml(request?.Markdown);
            return Json(new { html });
        }

        // GET: /Post/Create
        [Authorize]
        public async Task<IActionResult> Create(int? fandomId) {
            if (fandomId == 1) return BadRequest();
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Challenge();
            var fandoms = await GetJoinedFandomsAsync(userId);
            if (fandomId.HasValue && !fandoms.Any(f => f.Id == fandomId.Value)) return Forbid();
            ViewBag.Fandoms = fandoms;
            return View(new PostCreateViewModel { FandomId = fandomId ?? fandoms.FirstOrDefault()?.Id ?? 1 });
        }

        private Task<bool> IsJoinedAsync(int fandomId, string userId) =>
            _context.FandomUsers.AnyAsync(fu => fu.FandomId == fandomId && fu.UserId == userId);

        private async Task<List<Fandom>> GetJoinedFandomsAsync(string userId) {
            return await _context.Fandoms
                .AsNoTracking()
                .Include(f => f.Translations)
                .Where(f => f.Id != 1 && _context.FandomUsers.Any(fu => fu.FandomId == f.Id && fu.UserId == userId))
                .ToListAsync();
        }

        // POST: /Post/Create
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        [RequestSizeLimit(200L * 1024 * 1024)]
        [RequestFormLimits(MultipartBodyLengthLimit = 200L * 1024 * 1024)]
        public async Task<IActionResult> Create(PostCreateViewModel model) {
            if (model.FandomId == 1) return BadRequest();

            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Challenge();

            if (!await IsJoinedAsync(model.FandomId, userId)) return Forbid();

            var validCreateFiles = model.ImageFiles?.Where(f => f != null && f.Length > 0).ToList();
            if (string.IsNullOrWhiteSpace(model.Name) && string.IsNullOrWhiteSpace(model.Text) && (validCreateFiles?.Count ?? 0) == 0) {
                ModelState.AddModelError(string.Empty, _localizer["Post_ContentRequired"]);
            }
            if (validCreateFiles != null) {
                if (validCreateFiles.Count > MaxImagesPerPost) {
                    ModelState.AddModelError("ImageFiles", string.Format(_localizer["Js_MaxImagesAlertFormat"].Value, MaxImagesPerPost));
                }
                foreach (var file in validCreateFiles) {
                    if (file.Length > ImageProcessingService.MaxInputSizeBytes) {
                        ModelState.AddModelError("ImageFiles", $"{file.FileName}: {string.Format(_localizer["Image_Error_MaxSizeExceeded"].Value, file.Length / 1024.0 / 1024.0)}");
                    }
                }
            }

            if (!ModelState.IsValid) {
                ViewBag.Fandoms = await GetJoinedFandomsAsync(userId);
                return View(model);
            }

            var processedCreateFiles = new List<(Microsoft.AspNetCore.Http.IFormFile File, ProcessedImageResult Processed)>();
            if (validCreateFiles != null && validCreateFiles.Count > 0) {
                foreach (var file in validCreateFiles) {
                    try {
                        var processed = await _imageProcessingService.ProcessAndOptimizeImageAsync(file);
                        processedCreateFiles.Add((file, processed));
                    } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) {
                        ModelState.AddModelError("ImageFiles", $"{file.FileName}: {ex.Message}");
                    } catch (Exception ex) {
                        _logger.LogError(ex, "Unexpected error optimizing image in PostController.Create.");
                        ModelState.AddModelError("ImageFiles", $"{file.FileName}: {_localizer["Image_Error_UploadFailed"].Value}");
                    }
                }
                if (!ModelState.IsValid) {
                    ViewBag.Fandoms = await GetJoinedFandomsAsync(userId);
                    return View(model);
                }
            }

            var post = new Post {
                UserId = userId,
                Subject = model.Name ?? string.Empty,
                Body = model.Text ?? string.Empty,
                UseMarkdown = model.UseMarkdown,
                FandomId = model.FandomId,
                IsSexual = model.IsSexual,
                IsViolence = model.IsViolence,
                IsPublic = model.IsPublic,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            // 画像の保存と添付
            if (processedCreateFiles.Count > 0) {
                int order = 0;
                foreach (var (file, processed) in processedCreateFiles) {
                    try {
                        var storageKey = $"{userId}/{Guid.NewGuid():N}.webp";

                        using var uploadStream = new MemoryStream(processed.Data);
                        await _r2StorageService.UploadFileAsync(uploadStream, storageKey, processed.ContentType);

                        var image = new Image {
                            UserId = userId,
                            Name = Path.GetFileNameWithoutExtension(file.FileName) + ".webp",
                            StorageKey = storageKey,
                            ContentType = processed.ContentType,
                            FileSize = processed.FileSize,
                            Width = processed.Width,
                            Height = processed.Height,
                            Alt = Path.GetFileNameWithoutExtension(file.FileName)
                        };
                        image.UserImages.Add(new UserImage {
                            UserId = userId,
                            Image = image
                        });
                        _context.Images.Add(image);
                        await _context.SaveChangesAsync();

                        post.PostImages.Add(new PostImage {
                            ImageId = image.Id,
                            DisplayOrder = order++
                        });
                    } catch (Exception ex) {
                        _logger.LogError(ex, "Failed to upload post image to storage in PostController.Create.");
                        ModelState.AddModelError("ImageFiles", $"{file.FileName}: {_localizer["Image_Error_UploadFailed"].Value}");
                        ViewBag.Fandoms = await GetJoinedFandomsAsync(userId);
                        return View(model);
                    }
                }
            }

            // タグの関連付け（最大10個・同表記異義タグは別概念として共存可、同一概念は重複排除）
            var tagInputs = BuildTagInputItems(model.TagItems, model.Tags);
            var tags = await _tagService.ResolveOrCreateTagsAsync(tagInputs, userId, model.FandomId);
            var tagOrder = 0;
            foreach (var tag in tags.GroupBy(t => t.TagConceptId).Select(g => g.First())) {
                post.PostTags.Add(new PostTag {
                    TagConceptId = tag.TagConceptId,
                    TagId = tag.Id,
                    DisplayOrder = tagOrder++
                });
            }

            _context.Posts.Add(post);
            await _context.SaveChangesAsync();
            _auditLogger.LogContentMutation(HttpContext, "PostCreated", userId, "Post", post.Id.ToString(), $"FandomId={post.FandomId};Images={post.PostImages.Count}");

            return RedirectToAction(nameof(Details), new { id = post.Id });
        }

        // GET: /Post/Edit/5
        [Authorize]
        public async Task<IActionResult> Edit(long? id) {
            if (id == null) return NotFound();

            var post = await _context.Posts
                .AsSplitQuery()
                .Include(p => p.PostImages).ThenInclude(pi => pi.Image)
                .Include(p => p.PostTags).ThenInclude(pt => pt.Tag)
                .Include(p => p.PostTags).ThenInclude(pt => pt.TagConcept).ThenInclude(tc => tc.Tags)
                .Include(p => p.PostTags).ThenInclude(pt => pt.TagConcept).ThenInclude(tc => tc.SubjectRelationships).ThenInclude(sr => sr.ObjectConcept).ThenInclude(oc => oc.Tags)
                .Include(p => p.PostTags).ThenInclude(pt => pt.TagConcept).ThenInclude(tc => tc.ObjectRelationships).ThenInclude(or => or.SubjectConcept).ThenInclude(sc => sc.Tags)
                .FirstOrDefaultAsync(p => p.Id == id);

            if (post == null) return NotFound();

            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (post.UserId != userId && !User.IsInRole("Admin")) {
                return Forbid();
            }

            var homographConceptIds = await GetHomographConceptIdsAsync(
                post.PostTags.Where(pt => pt.TagConcept != null).Select(pt => pt.TagConcept));

            var orderedPostTags = post.PostTags.OrderBy(pt => pt.DisplayOrder).ToList();

            var vm = new PostEditViewModel {
                Id = post.Id,
                Name = post.Subject,
                Text = post.Body,
                UseMarkdown = post.UseMarkdown,
                FandomId = post.FandomId,
                IsSexual = post.IsSexual,
                IsViolence = post.IsViolence,
                IsPublic = post.IsPublic,
                IsPinned = post.IsPinned,
                IsLocked = post.IsLocked,
                Tags = orderedPostTags
                    .Select(pt => pt.Tag?.TagText ?? pt.TagConcept.GetPrimaryTagTextOrNull())
                    .Where(t => !string.IsNullOrEmpty(t) && !TagService.IsInvalidPlaceholderTagText(t))
                    .Select(t => t!)
                    .ToList(),
                TagItems = orderedPostTags
                    .Select(pt => {
                        var text = pt.TagConcept?.GetPrimaryTagTextOrNull() ?? pt.Tag?.TagText;
                        if (string.IsNullOrEmpty(text) || TagService.IsInvalidPlaceholderTagText(text)) return null;
                        var hint = !string.IsNullOrWhiteSpace(pt.TagConcept?.Description)
                            ? pt.TagConcept!.Description!.Trim()
                            : (homographConceptIds.Contains(pt.TagConceptId) ? pt.TagConcept?.GetDisambiguationHint(text) : null);
                        return new PostTagInputViewModel {
                            Text = text,
                            ConceptId = pt.TagConceptId,
                            Description = pt.TagConcept?.Description,
                            Hint = hint
                        };
                    })
                    .Where(x => x != null)
                    .Select(x => x!)
                    .ToList(),
                ExistingImages = post.PostImages
                    .OrderBy(pi => pi.DisplayOrder)
                    .Select(pi => new PostImageItemViewModel {
                        ImageId = pi.ImageId,
                        ImageName = pi.Image.Name,
                        DisplayOrder = pi.DisplayOrder,
                        Remove = false
                    })
                    .ToList()
            };

            ViewBag.Fandoms = await _context.Fandoms
                .AsNoTracking()
                .Include(f => f.Translations)
                .OrderBy(f => f.Id)
                .ToListAsync();
            return View(vm);
        }

        // POST: /Post/Edit/5
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        [RequestSizeLimit(200L * 1024 * 1024)]
        [RequestFormLimits(MultipartBodyLengthLimit = 200L * 1024 * 1024)]
        public async Task<IActionResult> Edit(long id, PostEditViewModel model) {
            if (id != model.Id) return NotFound();
            if (model.FandomId == 1) return BadRequest();

            var post = await _context.Posts
                .Include(p => p.PostImages)
                .Include(p => p.PostTags)
                .FirstOrDefaultAsync(p => p.Id == id);

            if (post == null) return NotFound();

            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (post.UserId != userId && !User.IsInRole("Admin")) {
                return Forbid();
            }

            var remainingExistingCount = post.PostImages.Count(pi =>
                model.ExistingImages == null || !model.ExistingImages.Any(ei => ei.ImageId == pi.ImageId && ei.Remove));
            var validNewFiles = model.NewImageFiles?.Where(f => f != null && f.Length > 0).ToList();
            if (string.IsNullOrWhiteSpace(model.Name) && string.IsNullOrWhiteSpace(model.Text) && remainingExistingCount + (validNewFiles?.Count ?? 0) == 0) {
                ModelState.AddModelError(string.Empty, _localizer["Post_ContentRequired"]);
            }
            if (remainingExistingCount + (validNewFiles?.Count ?? 0) > MaxImagesPerPost) {
                ModelState.AddModelError("NewImageFiles", string.Format(_localizer["Js_MaxImagesAlertFormat"].Value, MaxImagesPerPost));
            }
            if (validNewFiles != null) {
                foreach (var file in validNewFiles) {
                    if (file.Length > ImageProcessingService.MaxInputSizeBytes) {
                        ModelState.AddModelError("NewImageFiles", $"{file.FileName}: {string.Format(_localizer["Image_Error_MaxSizeExceeded"].Value, file.Length / 1024.0 / 1024.0)}");
                    }
                }
            }
            if (!ModelState.IsValid) {
                ViewBag.Fandoms = await _context.Fandoms.ToListAsync();
                return View(model);
            }

            var processedNewFiles = new List<(Microsoft.AspNetCore.Http.IFormFile File, ProcessedImageResult Processed)>();
            if (validNewFiles != null && validNewFiles.Count > 0) {
                foreach (var file in validNewFiles) {
                    try {
                        var processed = await _imageProcessingService.ProcessAndOptimizeImageAsync(file);
                        processedNewFiles.Add((file, processed));
                    } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) {
                        ModelState.AddModelError("NewImageFiles", $"{file.FileName}: {ex.Message}");
                    } catch (Exception ex) {
                        _logger.LogError(ex, "Unexpected error optimizing image in PostController.Edit.");
                        ModelState.AddModelError("NewImageFiles", $"{file.FileName}: {_localizer["Image_Error_UploadFailed"].Value}");
                    }
                }
                if (!ModelState.IsValid) {
                    ViewBag.Fandoms = await _context.Fandoms.ToListAsync();
                    return View(model);
                }
            }

            post.Subject = model.Name ?? string.Empty;
            post.Body = model.Text ?? string.Empty;
            post.UseMarkdown = model.UseMarkdown;
            post.FandomId = model.FandomId;
            post.IsSexual = model.IsSexual;
            post.IsViolence = model.IsViolence;
            post.IsPublic = model.IsPublic;
            post.IsPinned = model.IsPinned;
            post.IsLocked = model.IsLocked;

            // 既存画像の並び替えと削除処理
            if (model.ExistingImages != null) {
                foreach (var imgItem in model.ExistingImages) {
                    var postImage = post.PostImages.FirstOrDefault(pi => pi.ImageId == imgItem.ImageId);
                    if (postImage != null) {
                        if (imgItem.Remove) {
                            post.PostImages.Remove(postImage);
                        } else {
                            postImage.DisplayOrder = imgItem.DisplayOrder;
                        }
                    }
                }
            }

            // 新規画像の追加
            if (processedNewFiles.Count > 0) {
                int nextOrder = post.PostImages.Any() ? post.PostImages.Max(pi => pi.DisplayOrder) + 1 : 0;
                foreach (var (file, processed) in processedNewFiles) {
                    try {
                        var storageKey = $"{userId}/{Guid.NewGuid():N}.webp";

                        using var uploadStream = new MemoryStream(processed.Data);
                        await _r2StorageService.UploadFileAsync(uploadStream, storageKey, processed.ContentType);

                        var image = new Image {
                            UserId = userId,
                            Name = Path.GetFileNameWithoutExtension(file.FileName) + ".webp",
                            StorageKey = storageKey,
                            ContentType = processed.ContentType,
                            FileSize = processed.FileSize,
                            Width = processed.Width,
                            Height = processed.Height,
                            Alt = Path.GetFileNameWithoutExtension(file.FileName)
                        };
                        image.UserImages.Add(new UserImage {
                            UserId = userId,
                            Image = image
                        });
                        _context.Images.Add(image);
                        await _context.SaveChangesAsync();

                        post.PostImages.Add(new PostImage {
                            ImageId = image.Id,
                            DisplayOrder = nextOrder++
                        });
                    } catch (Exception ex) {
                        _logger.LogError(ex, "Failed to upload post image to storage in PostController.Edit.");
                        ModelState.AddModelError("NewImageFiles", $"{file.FileName}: {_localizer["Image_Error_UploadFailed"].Value}");
                        ViewBag.Fandoms = await _context.Fandoms
                            .AsNoTracking()
                            .Include(f => f.Translations)
                            .OrderBy(f => f.Id)
                            .ToListAsync();
                        return View(model);
                    }
                }
            }

            // タグの更新（最大10個・TagConceptId単位で重複排除しTagId単位で差分更新）
            var tagInputs = BuildTagInputItems(model.TagItems, model.Tags);
            var tags = (await _tagService.ResolveOrCreateTagsAsync(tagInputs, userId, model.FandomId))
                .GroupBy(t => t.TagConceptId)
                .Select(g => g.First())
                .ToList();
            var desiredTagIds = tags.Select(t => t.Id).ToHashSet();

            var toRemove = post.PostTags.Where(pt => !desiredTagIds.Contains(pt.TagId)).ToList();
            foreach (var pt in toRemove) {
                post.PostTags.Remove(pt);
            }

            var existingByTagId = post.PostTags.ToDictionary(pt => pt.TagId);
            for (var i = 0; i < tags.Count; i++) {
                var tag = tags[i];
                if (existingByTagId.TryGetValue(tag.Id, out var existing)) {
                    existing.TagConceptId = tag.TagConceptId;
                    existing.DisplayOrder = i;
                } else {
                    post.PostTags.Add(new PostTag {
                        PostId = post.Id,
                        TagConceptId = tag.TagConceptId,
                        TagId = tag.Id,
                        DisplayOrder = i
                    });
                }
            }

            await _context.SaveChangesAsync();
            _auditLogger.LogContentMutation(HttpContext, "PostUpdated", userId, "Post", post.Id.ToString(), $"FandomId={post.FandomId}");
            return RedirectToAction(nameof(Details), new { id = post.Id });
        }

        // POST: /Post/AddTag
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AddTag(
            long postId,
            string tagText,
            long? conceptId = null,
            bool createNewConcept = false,
            string? description = null) {
            var post = await _context.Posts
                .Include(p => p.PostTags)
                .FirstOrDefaultAsync(p => p.Id == postId);

            if (post == null) return NotFound();

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(currentUserId)) return Challenge();

            var isAuthorOrAdmin = post.UserId == currentUserId || User.IsInRole("Admin");

            if (!isAuthorOrAdmin && (post.IsSexual || post.IsViolence)) {
                var currentUser = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == currentUserId);
                var isAdult = currentUser?.IsAdult() == true;
                var showSexual = isAdult && currentUser!.ShowSexual;
                var showViolence = isAdult && currentUser!.ShowViolence;
                if ((post.IsSexual && !showSexual) || (post.IsViolence && !showViolence)) {
                    return NotFound();
                }
            }

            if (post.IsLocked && !isAuthorOrAdmin) {
                TempData["PostTagError"] = _localizer["Post_TagError_Locked"].Value;
                return RedirectToAction(nameof(Details), new { id = post.Id });
            }

            var trimmed = TagService.IsInvalidPlaceholderTagText(tagText)
                ? string.Empty
                : tagText.Trim();
            if (string.IsNullOrEmpty(trimmed) && (!conceptId.HasValue || conceptId.Value <= 0)) {
                return RedirectToAction(nameof(Details), new { id = post.Id });
            }

            if (post.PostTags.Count >= MaxTagsPerPost) {
                TempData["PostTagError"] = string.Format(_localizer["Post_TagError_MaxLimit"].Value, MaxTagsPerPost);
                return RedirectToAction(nameof(Details), new { id = post.Id });
            }

            var tags = await _tagService.ResolveOrCreateTagsAsync(
                new[] {
                    new TagInputItem {
                        Text = trimmed,
                        ConceptId = conceptId,
                        CreateNewConcept = createNewConcept,
                        Description = description
                    }
                },
                currentUserId,
                post.FandomId);

            var tag = tags.FirstOrDefault();
            if (tag != null) {
                if (post.PostTags.Any(pt => pt.TagConceptId == tag.TagConceptId || pt.TagId == tag.Id)) {
                    TempData["PostTagError"] = _localizer["Post_TagError_AlreadyExists"].Value;
                } else {
                    var nextOrder = post.PostTags.Count > 0 ? post.PostTags.Max(pt => pt.DisplayOrder) + 1 : 0;
                    post.PostTags.Add(new PostTag {
                        PostId = post.Id,
                        TagConceptId = tag.TagConceptId,
                        TagId = tag.Id,
                        DisplayOrder = nextOrder
                    });
                    await _context.SaveChangesAsync();
                }
            }

            return RedirectToAction(nameof(Details), new { id = post.Id });
        }

        // POST: /Post/RemoveTag
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RemoveTag(long postId, long tagConceptId) {
            var post = await _context.Posts
                .Include(p => p.PostTags)
                .FirstOrDefaultAsync(p => p.Id == postId);

            if (post == null) {
                return NotFound();
            }

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(currentUserId)) {
                return Challenge();
            }

            if (post.UserId != currentUserId && !User.IsInRole("Admin")) {
                return Forbid();
            }

            var matching = post.PostTags
                .Where(pt => pt.TagConceptId == tagConceptId)
                .ToList();

            if (matching.Count > 0) {
                _context.PostTags.RemoveRange(matching);
                await _context.SaveChangesAsync();
            }

            return RedirectToAction(nameof(Details), new { id = post.Id });
        }

        // POST: /Post/Delete/5
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Delete(long id) {
            var post = await _context.Posts
                .Include(p => p.PostImages)
                .ThenInclude(pi => pi.Image)
                .FirstOrDefaultAsync(p => p.Id == id);

            if (post != null) {
                var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (post.UserId == userId || User.IsInRole("Admin")) {
                    var fandomId = post.FandomId;
                    var ownerUserId = post.UserId;
                    foreach (var pi in post.PostImages) {
                        if (pi.Image != null && !string.IsNullOrEmpty(pi.Image.StorageKey)) {
                            await _r2StorageService.DeleteFileAsync(pi.Image.StorageKey);
                        }
                    }
                    _context.Posts.Remove(post);
                    await _context.SaveChangesAsync();
                    if (ownerUserId != userId && User.IsInRole("Admin")) {
                        _auditLogger.LogModeration(HttpContext, "AdminPostDeleted", userId, "Post", id.ToString(), $"OwnerUserId={ownerUserId};FandomId={fandomId}", LogLevel.Warning);
                    } else {
                        _auditLogger.LogContentMutation(HttpContext, "PostDeleted", userId, "Post", id.ToString(), $"FandomId={fandomId}");
                    }
                    return RedirectToAction(nameof(FandomController.Details), "Fandom", new { id = fandomId });
                }
            }
            // return RedirectToAction(nameof(Index));
            return RedirectToAction(nameof(HomeController.Index), "Home");
        }
    }
}
