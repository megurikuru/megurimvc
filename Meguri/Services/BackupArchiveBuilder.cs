using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Meguri.Data;
using Meguri.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Meguri.Services {
    public class BackupArchiveBuilder : IBackupArchiveBuilder {
        private const string ArchiveFormatVersion = "1.0";
        private const long EntryHeaderOverheadBytes = 256;
        private const long MaxFixedReserveBytes = 128 * 1024;
        private static readonly UTF8Encoding Utf8NoBom = new(false);

        private static readonly Regex ImageReferenceRegex = new(
            @"/Image/File/(?<id>\d+)(?![0-9])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly JsonSerializerOptions JsonOptions = new() {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private readonly ApplicationDbContext _context;
        private readonly IR2StorageService _r2StorageService;
        private readonly ILogger<BackupArchiveBuilder> _logger;

        public BackupArchiveBuilder(
            ApplicationDbContext context,
            IR2StorageService r2StorageService,
            ILogger<BackupArchiveBuilder> logger) {
            _context = context;
            _r2StorageService = r2StorageService;
            _logger = logger;
        }

        public async Task<BackupBuildResult> BuildArchiveAsync(
            string userId,
            string outputZipPath,
            long maxArchiveSizeBytes,
            CancellationToken cancellationToken = default) {
            if (string.IsNullOrWhiteSpace(userId)) {
                throw new ArgumentException("userId is required.", nameof(userId));
            }
            if (string.IsNullOrWhiteSpace(outputZipPath)) {
                throw new ArgumentException("outputZipPath is required.", nameof(outputZipPath));
            }
            if (maxArchiveSizeBytes <= 0) {
                throw new ArgumentOutOfRangeException(nameof(maxArchiveSizeBytes));
            }

            var exportedAt = DateTime.UtcNow;

            var user = await _context.Users
                .AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => new UserProfileSnapshot {
                    Id = u.Id,
                    UserName = u.UserName ?? string.Empty,
                    IsWithdrawn = u.IsWithdrawn,
                    DateOfBirth = u.DateOfBirth,
                    Bio = u.Bio ?? string.Empty,
                    UseMarkdownBio = u.UseMarkdownBio,
                    ExternalUrls = u.ExternalUrls ?? string.Empty,
                    IsProfilePublic = u.IsProfilePublic,
                    ShowSexual = u.ShowSexual,
                    ShowViolence = u.ShowViolence,
                    NotifyMessages = u.NotifyMessages,
                    NotifyReplies = u.NotifyReplies,
                    NotifyReactions = u.NotifyReactions,
                    ActiveAvatarImageId = u.ActiveAvatarImageId,
                    HeaderImageId = u.HeaderImageId
                })
                .FirstOrDefaultAsync(cancellationToken);

            if (user == null || user.IsWithdrawn) {
                throw new InvalidOperationException("Target user does not exist or has withdrawn.");
            }

            var fandoms = await _context.FandomUsers
                .AsNoTracking()
                .Where(fu => fu.UserId == userId)
                .Select(fu => new {
                    fandomId = fu.FandomId,
                    name = fu.Fandom.Name
                })
                .OrderBy(f => f.fandomId)
                .ToListAsync(cancellationToken);

            var posts = await _context.Posts
                .AsNoTracking()
                .Where(p => p.UserId == userId)
                .Include(p => p.Fandom)
                .Include(p => p.PostTags)
                    .ThenInclude(pt => pt.Tag)
                .Include(p => p.PostImages)
                .OrderByDescending(p => p.CreatedAt)
                .ThenByDescending(p => p.Id)
                .ToListAsync(cancellationToken);

            var comments = await _context.Comments
                .AsNoTracking()
                .Where(c => c.UserId == userId)
                .Include(c => c.CommentImages)
                .OrderByDescending(c => c.CreatedAt)
                .ThenByDescending(c => c.Id)
                .ToListAsync(cancellationToken);

            var conversations = await _context.Conversations
                .AsNoTracking()
                .Where(c => c.Members.Any(m => m.UserId == userId))
                .Include(c => c.Members)
                    .ThenInclude(m => m.User)
                .Include(c => c.Messages)
                    .ThenInclude(m => m.Sender)
                .Include(c => c.Messages)
                    .ThenInclude(m => m.MessageImages)
                .OrderByDescending(c => c.UpdatedAt)
                .ThenByDescending(c => c.Id)
                .ToListAsync(cancellationToken);

            var reactions = await _context.Reactions
                .AsNoTracking()
                .Where(r => r.UserId == userId)
                .OrderByDescending(r => r.CreatedAt)
                .ThenByDescending(r => r.Id)
                .Select(r => new {
                    id = r.Id,
                    type = r.Type.ToString(),
                    postId = r.PostId,
                    commentId = r.CommentId,
                    imageId = r.ImageId,
                    messageId = r.MessageId,
                    createdAt = r.CreatedAt
                })
                .ToListAsync(cancellationToken);

            // 画像候補IDを収集
            var ownedImageIds = await _context.Images
                .AsNoTracking()
                .Where(i => i.UserId == userId)
                .Select(i => i.Id)
                .ToListAsync(cancellationToken);

            var candidateImageIds = new HashSet<long>(ownedImageIds);
            if (user.ActiveAvatarImageId.HasValue) {
                candidateImageIds.Add(user.ActiveAvatarImageId.Value);
            }
            if (user.HeaderImageId.HasValue) {
                candidateImageIds.Add(user.HeaderImageId.Value);
            }

            foreach (var post in posts) {
                foreach (var pi in post.PostImages) {
                    candidateImageIds.Add(pi.ImageId);
                }
            }
            foreach (var comment in comments) {
                foreach (var ci in comment.CommentImages) {
                    candidateImageIds.Add(ci.ImageId);
                }
            }
            foreach (var conv in conversations) {
                foreach (var msg in conv.Messages.Where(m => !m.IsDeleted)) {
                    foreach (var mi in msg.MessageImages) {
                        candidateImageIds.Add(mi.ImageId);
                    }
                }
            }

            // Markdown 参照画像ID（後で所有者権限と照合）
            var markdownRefPairs = new List<(string ExpectedOwnerId, long ImageId)>();
            if (user.UseMarkdownBio) {
                foreach (var imgId in ExtractImageIds(user.Bio)) {
                    candidateImageIds.Add(imgId);
                    markdownRefPairs.Add((userId, imgId));
                }
            }
            foreach (var post in posts.Where(p => p.UseMarkdown)) {
                foreach (var imgId in ExtractImageIds(post.Body)) {
                    candidateImageIds.Add(imgId);
                    markdownRefPairs.Add((userId, imgId));
                }
            }
            foreach (var comment in comments.Where(c => !c.IsDeleted && c.UseMarkdown)) {
                foreach (var imgId in ExtractImageIds(comment.Text)) {
                    candidateImageIds.Add(imgId);
                    markdownRefPairs.Add((userId, imgId));
                }
            }
            foreach (var conv in conversations) {
                foreach (var msg in conv.Messages.Where(m => !m.IsDeleted && m.UseMarkdown)) {
                    foreach (var imgId in ExtractImageIds(msg.Body)) {
                        candidateImageIds.Add(imgId);
                        markdownRefPairs.Add((msg.SenderId, imgId));
                    }
                }
            }

            var imagesById = candidateImageIds.Count == 0
                ? new Dictionary<long, Image>()
                : await _context.Images
                    .AsNoTracking()
                    .Where(i => candidateImageIds.Contains(i.Id))
                    .ToDictionaryAsync(i => i.Id, cancellationToken);

            // 許可済み画像判定:
            // - 本人所有画像
            // - 本人の投稿/コメントおよび参加会話メッセージへの直接添付画像
            // - Markdown参照画像のうち、発言者自身が所有している画像
            var allowedImageIds = new HashSet<long>(ownedImageIds);
            foreach (var post in posts) {
                foreach (var pi in post.PostImages) {
                    if (imagesById.ContainsKey(pi.ImageId)) {
                        allowedImageIds.Add(pi.ImageId);
                    }
                }
            }
            foreach (var comment in comments) {
                foreach (var ci in comment.CommentImages) {
                    if (imagesById.ContainsKey(ci.ImageId)) {
                        allowedImageIds.Add(ci.ImageId);
                    }
                }
            }
            foreach (var conv in conversations) {
                foreach (var msg in conv.Messages.Where(m => !m.IsDeleted)) {
                    foreach (var mi in msg.MessageImages) {
                        if (imagesById.ContainsKey(mi.ImageId)) {
                            allowedImageIds.Add(mi.ImageId);
                        }
                    }
                }
            }
            foreach (var (expectedOwnerId, imgId) in markdownRefPairs) {
                if (imagesById.TryGetValue(imgId, out var img) && img.UserId == expectedOwnerId) {
                    allowedImageIds.Add(imgId);
                }
            }
            if (user.ActiveAvatarImageId.HasValue && imagesById.TryGetValue(user.ActiveAvatarImageId.Value, out var av) && av.UserId == userId) {
                allowedImageIds.Add(av.Id);
            }
            if (user.HeaderImageId.HasValue && imagesById.TryGetValue(user.HeaderImageId.Value, out var hd) && hd.UserId == userId) {
                allowedImageIds.Add(hd.Id);
            }

            // タイムライン項目の構築（新しい順）
            var timelineItems = new List<TimelineItem>(posts.Count + comments.Count + conversations.Sum(c => c.Messages.Count));

            foreach (var post in posts) {
                var imgIds = post.PostImages
                    .Select(pi => pi.ImageId)
                    .Concat(post.UseMarkdown ? ExtractImageIds(post.Body) : Enumerable.Empty<long>())
                    .Where(id => allowedImageIds.Contains(id) && imagesById.ContainsKey(id))
                    .Distinct()
                    .ToList();
                var textBytes = EstimatePostBytes(post);
                timelineItems.Add(new TimelineItem {
                    Kind = TimelineItemKind.Post,
                    Id = post.Id,
                    CreatedAt = NormalizeUtc(post.CreatedAt),
                    EstimatedTextBytes = textBytes,
                    ImageIds = imgIds,
                    Post = post
                });
            }

            foreach (var comment in comments) {
                var imgIds = (comment.IsDeleted ? Enumerable.Empty<long>() : comment.CommentImages.Select(ci => ci.ImageId))
                    .Concat(!comment.IsDeleted && comment.UseMarkdown ? ExtractImageIds(comment.Text) : Enumerable.Empty<long>())
                    .Where(id => allowedImageIds.Contains(id) && imagesById.ContainsKey(id))
                    .Distinct()
                    .ToList();
                var textBytes = EstimateCommentBytes(comment);
                timelineItems.Add(new TimelineItem {
                    Kind = TimelineItemKind.Comment,
                    Id = comment.Id,
                    CreatedAt = NormalizeUtc(comment.CreatedAt),
                    EstimatedTextBytes = textBytes,
                    ImageIds = imgIds,
                    Comment = comment
                });
            }

            foreach (var conv in conversations) {
                foreach (var msg in conv.Messages) {
                    var imgIds = (msg.IsDeleted ? Enumerable.Empty<long>() : msg.MessageImages.Select(mi => mi.ImageId))
                        .Concat(!msg.IsDeleted && msg.UseMarkdown ? ExtractImageIds(msg.Body) : Enumerable.Empty<long>())
                        .Where(id => allowedImageIds.Contains(id) && imagesById.ContainsKey(id))
                        .Distinct()
                        .ToList();
                    var textBytes = EstimateMessageBytes(msg);
                    timelineItems.Add(new TimelineItem {
                        Kind = TimelineItemKind.Message,
                        Id = msg.Id,
                        CreatedAt = NormalizeUtc(msg.CreatedAt),
                        EstimatedTextBytes = textBytes,
                        ImageIds = imgIds,
                        Conversation = conv,
                        Message = msg
                    });
                }
            }

            timelineItems.Sort((a, b) => {
                var cmp = b.CreatedAt.CompareTo(a.CreatedAt);
                if (cmp != 0) return cmp;
                cmp = a.Kind.CompareTo(b.Kind);
                if (cmp != 0) return cmp;
                return b.Id.CompareTo(a.Id);
            });

            // 固定枠・予約マージンを計算
            var reserveBytes = Math.Min(MaxFixedReserveBytes, Math.Max(4096, maxArchiveSizeBytes / 10));
            var profileJsonPreview = SerializeProfileJson(user, new HashSet<long>());
            var fandomsJsonBytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(fandoms, JsonOptions));
            var reactionsJsonBytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(reactions, JsonOptions));
            var bioMdPreviewBytes = Utf8NoBom.GetByteCount(user.Bio ?? string.Empty);

            long fixedTextBytes =
                Utf8NoBom.GetByteCount(profileJsonPreview) +
                fandomsJsonBytes.Length +
                reactionsJsonBytes.Length +
                bioMdPreviewBytes +
                EntryHeaderOverheadBytes * 6;

            long remainingBytes = Math.Max(0, maxArchiveSizeBytes - reserveBytes - fixedTextBytes);

            // アバター・ヘッダー画像を優先枠として計上
            var selectedImageIds = new HashSet<long>();
            foreach (var profileImgId in new[] { user.ActiveAvatarImageId, user.HeaderImageId }) {
                if (!profileImgId.HasValue) continue;
                if (!allowedImageIds.Contains(profileImgId.Value)) continue;
                if (!imagesById.TryGetValue(profileImgId.Value, out var img)) continue;
                if (selectedImageIds.Contains(img.Id)) continue;

                var est = Math.Max(0, img.FileSize) + EntryHeaderOverheadBytes;
                if (est <= remainingBytes) {
                    selectedImageIds.Add(img.Id);
                    remainingBytes -= est;
                }
            }

            // タイムライン項目を新しい順に採用（1件でも収まらなくなった時点で打ち切り）
            var selectedPosts = new List<Post>();
            var selectedComments = new List<Comment>();
            var selectedMessagesByConv = new Dictionary<long, List<Message>>();
            var excludedPostCount = 0;
            var excludedCommentCount = 0;
            var excludedMessageCount = 0;
            var cutoff = false;
            DateTime? oldestIncludedAt = null;

            foreach (var item in timelineItems) {
                if (cutoff) {
                    CountExcluded(item.Kind, ref excludedPostCount, ref excludedCommentCount, ref excludedMessageCount);
                    continue;
                }

                long newImageBytes = 0;
                foreach (var imgId in item.ImageIds) {
                    if (selectedImageIds.Contains(imgId)) continue;
                    var img = imagesById[imgId];
                    newImageBytes += Math.Max(0, img.FileSize) + EntryHeaderOverheadBytes;
                }

                var required = item.EstimatedTextBytes + newImageBytes;
                if (required > remainingBytes) {
                    cutoff = true;
                    CountExcluded(item.Kind, ref excludedPostCount, ref excludedCommentCount, ref excludedMessageCount);
                    continue;
                }

                remainingBytes -= required;
                foreach (var imgId in item.ImageIds) {
                    selectedImageIds.Add(imgId);
                }

                if (oldestIncludedAt == null || item.CreatedAt < oldestIncludedAt.Value) {
                    oldestIncludedAt = item.CreatedAt;
                }

                switch (item.Kind) {
                    case TimelineItemKind.Post:
                        selectedPosts.Add(item.Post!);
                        break;
                    case TimelineItemKind.Comment:
                        selectedComments.Add(item.Comment!);
                        break;
                    case TimelineItemKind.Message:
                        var convId = item.Conversation!.Id;
                        if (!selectedMessagesByConv.TryGetValue(convId, out var list)) {
                            list = new List<Message>();
                            selectedMessagesByConv[convId] = list;
                        }
                        list.Add(item.Message!);
                        break;
                }
            }

            // 未添付の所有画像は、打ち切りが発生しなかった場合のみ新しい順に空き容量へ追加
            var orphanImages = ownedImageIds
                .Where(id => !selectedImageIds.Contains(id) && imagesById.ContainsKey(id))
                .Select(id => imagesById[id])
                .OrderByDescending(i => i.CreatedAt)
                .ThenByDescending(i => i.Id)
                .ToList();

            var orphanCutoff = cutoff;
            if (!orphanCutoff) {
                foreach (var img in orphanImages) {
                    var est = Math.Max(0, img.FileSize) + EntryHeaderOverheadBytes;
                    if (est > remainingBytes) {
                        orphanCutoff = true;
                        break;
                    }
                    selectedImageIds.Add(img.Id);
                    remainingBytes -= est;
                }
            }

            var excludedImageIds = new HashSet<long>(
                allowedImageIds.Where(id => !selectedImageIds.Contains(id) && imagesById.ContainsKey(id)));
            var isTruncated = cutoff || orphanCutoff || excludedImageIds.Count > 0;

            var outputDir = Path.GetDirectoryName(outputZipPath);
            if (!string.IsNullOrEmpty(outputDir)) {
                Directory.CreateDirectory(outputDir);
            }

            var storedImageIds = new HashSet<long>();
            var missingImageIds = new HashSet<long>();
            var skippedForActualSizeIds = new HashSet<long>();

            // ZIP 生成（画像 Store 無圧縮、テキスト Fastest 圧縮）
            await using (var zipFileStream = new FileStream(outputZipPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true))
            using (var archive = new ZipArchive(zipFileStream, ZipArchiveMode.Create, leaveOpen: true)) {
                // 画像用の実測予算 = 上限 - テキスト見積もり総量 - 予約枠
                long selectedTextBudget = fixedTextBytes;
                selectedTextBudget += selectedPosts.Sum(EstimatePostBytes);
                selectedTextBudget += selectedComments.Sum(EstimateCommentBytes);
                foreach (var msgList in selectedMessagesByConv.Values) {
                    selectedTextBudget += msgList.Sum(EstimateMessageBytes);
                }

                long imageWriteLimit = Math.Max(0, maxArchiveSizeBytes - reserveBytes - selectedTextBudget);
                long writtenImageBytes = 0;

                var orderedSelectedImages = selectedImageIds
                    .Where(id => imagesById.ContainsKey(id))
                    .Select(id => imagesById[id])
                    .OrderByDescending(i => i.CreatedAt)
                    .ThenByDescending(i => i.Id)
                    .ToList();

                var singleImageTempPath = Path.Combine(
                    outputDir ?? Path.GetTempPath(),
                    $"meguri-img-{Guid.NewGuid():N}.tmp");

                try {
                    foreach (var img in orderedSelectedImages) {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (string.IsNullOrWhiteSpace(img.StorageKey)) {
                            missingImageIds.Add(img.Id);
                            continue;
                        }

                        var availableForThisImage = imageWriteLimit - writtenImageBytes - EntryHeaderOverheadBytes;
                        if (availableForThisImage <= 0) {
                            skippedForActualSizeIds.Add(img.Id);
                            continue;
                        }

                        (bool Found, long BytesWritten, bool ExceededLimit) copyResult;
                        await using (var tempImgStream = new FileStream(singleImageTempPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true)) {
                            copyResult = await _r2StorageService.CopyFileToStreamAsync(
                                img.StorageKey,
                                tempImgStream,
                                maxBytes: availableForThisImage,
                                cancellationToken: cancellationToken);
                        }

                        if (!copyResult.Found) {
                            missingImageIds.Add(img.Id);
                            continue;
                        }

                        if (copyResult.ExceededLimit) {
                            _logger.LogWarning(
                                "Skipping image {ImageId} in backup for user {UserId} because actual R2 size exceeded remaining archive budget.",
                                img.Id, userId);
                            skippedForActualSizeIds.Add(img.Id);
                            continue;
                        }

                        var entry = archive.CreateEntry($"images/{img.Id}.webp", CompressionLevel.NoCompression);
                        await using (var entryStream = entry.Open())
                        await using (var readStream = new FileStream(singleImageTempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true)) {
                            await readStream.CopyToAsync(entryStream, cancellationToken);
                        }

                        writtenImageBytes += copyResult.BytesWritten + EntryHeaderOverheadBytes;
                        storedImageIds.Add(img.Id);
                    }
                } finally {
                    TryDeleteFile(singleImageTempPath);
                }

                if (skippedForActualSizeIds.Count > 0) {
                    isTruncated = true;
                    foreach (var id in skippedForActualSizeIds) {
                        excludedImageIds.Add(id);
                    }
                }

                // プロフィール
                await WriteTextEntryAsync(archive, "profile/profile.json", SerializeProfileJson(user, storedImageIds), CompressionLevel.Fastest, cancellationToken);
                var bioMd = RewriteImageLinks(user.Bio ?? string.Empty, storedImageIds, "../images/");
                await WriteTextEntryAsync(archive, "profile/bio.md", bioMd, CompressionLevel.Fastest, cancellationToken);
                await WriteTextEntryAsync(archive, "profile/fandoms.json", JsonSerializer.Serialize(fandoms, JsonOptions), CompressionLevel.Fastest, cancellationToken);

                // リアクション
                await WriteTextEntryAsync(archive, "reactions/reactions.json", JsonSerializer.Serialize(reactions, JsonOptions), CompressionLevel.Fastest, cancellationToken);

                // 投稿
                var postsExport = selectedPosts
                    .OrderByDescending(p => p.CreatedAt)
                    .ThenByDescending(p => p.Id)
                    .Select(p => new {
                        id = p.Id,
                        fandomId = p.FandomId,
                        fandomName = p.Fandom?.Name ?? string.Empty,
                        subject = p.Subject,
                        body = p.Body,
                        useMarkdown = p.UseMarkdown,
                        isPublic = p.IsPublic,
                        isSexual = p.IsSexual,
                        isViolence = p.IsViolence,
                        isPinned = p.IsPinned,
                        isLocked = p.IsLocked,
                        tags = p.PostTags
                            .OrderBy(pt => pt.DisplayOrder)
                            .Select(pt => pt.Tag?.TagText ?? string.Empty)
                            .Where(t => !string.IsNullOrEmpty(t))
                            .ToList(),
                        images = p.PostImages
                            .OrderBy(pi => pi.DisplayOrder)
                            .Select(pi => new {
                                imageId = pi.ImageId,
                                path = storedImageIds.Contains(pi.ImageId) ? $"images/{pi.ImageId}.webp" : null
                            })
                            .ToList(),
                        createdAt = NormalizeUtc(p.CreatedAt),
                        updatedAt = NormalizeUtc(p.UpdatedAt)
                    })
                    .ToList();
                await WriteTextEntryAsync(archive, "posts/posts.json", JsonSerializer.Serialize(postsExport, JsonOptions), CompressionLevel.Fastest, cancellationToken);

                foreach (var p in selectedPosts) {
                    var datePrefix = NormalizeUtc(p.CreatedAt).ToString("yyyyMMdd_HHmmss");
                    var md = BuildPostMarkdown(p, storedImageIds);
                    await WriteTextEntryAsync(archive, $"posts/{datePrefix}_{p.Id}.md", md, CompressionLevel.Fastest, cancellationToken);
                }

                // コメント
                var commentsExport = selectedComments
                    .OrderByDescending(c => c.CreatedAt)
                    .ThenByDescending(c => c.Id)
                    .Select(c => new {
                        id = c.Id,
                        docId = c.DocId,
                        imageId = c.ImageId,
                        parentId = c.ParentId,
                        number = c.Number,
                        isDeleted = c.IsDeleted,
                        text = c.IsDeleted ? string.Empty : c.Text,
                        useMarkdown = c.UseMarkdown,
                        images = c.IsDeleted
                            ? new List<object>()
                            : c.CommentImages
                                .OrderBy(ci => ci.DisplayOrder)
                                .Select(ci => (object)new {
                                    imageId = ci.ImageId,
                                    path = storedImageIds.Contains(ci.ImageId) ? $"images/{ci.ImageId}.webp" : null
                                })
                                .ToList(),
                        createdAt = NormalizeUtc(c.CreatedAt),
                        updatedAt = NormalizeUtc(c.UpdatedAt)
                    })
                    .ToList();
                await WriteTextEntryAsync(archive, "comments/comments.json", JsonSerializer.Serialize(commentsExport, JsonOptions), CompressionLevel.Fastest, cancellationToken);

                foreach (var c in selectedComments) {
                    var datePrefix = NormalizeUtc(c.CreatedAt).ToString("yyyyMMdd_HHmmss");
                    var md = BuildCommentMarkdown(c, storedImageIds);
                    await WriteTextEntryAsync(archive, $"comments/{datePrefix}_{c.Id}.md", md, CompressionLevel.Fastest, cancellationToken);
                }

                // DM（参加会話全体）
                var exportedConversations = new List<object>();
                var includedMessageCount = 0;

                foreach (var conv in conversations.OrderByDescending(c => c.UpdatedAt).ThenByDescending(c => c.Id)) {
                    if (!selectedMessagesByConv.TryGetValue(conv.Id, out var convMessages) || convMessages.Count == 0) {
                        continue;
                    }

                    var orderedMessages = convMessages
                        .OrderBy(m => m.CreatedAt)
                        .ThenBy(m => m.Id)
                        .ToList();
                    includedMessageCount += orderedMessages.Count;

                    var membersExport = conv.Members
                        .OrderBy(m => m.Id)
                        .Select(m => new {
                            userName = m.User?.IsWithdrawn == true ? "Withdrawn user" : (m.User?.UserName ?? "Unknown"),
                            isSelf = m.UserId == userId,
                            isWithdrawn = m.User?.IsWithdrawn == true
                        })
                        .ToList();

                    var messagesExport = orderedMessages
                        .Select(m => new {
                            id = m.Id,
                            parentMessageId = m.ParentMessageId,
                            senderUserName = m.Sender?.IsWithdrawn == true ? "Withdrawn user" : (m.Sender?.UserName ?? "Unknown"),
                            isSelf = m.SenderId == userId,
                            isSenderWithdrawn = m.Sender?.IsWithdrawn == true,
                            isDeleted = m.IsDeleted,
                            subject = m.IsDeleted ? string.Empty : m.Subject,
                            body = m.IsDeleted ? string.Empty : m.Body,
                            useMarkdown = m.UseMarkdown,
                            images = m.IsDeleted
                                ? new List<object>()
                                : m.MessageImages
                                    .OrderBy(mi => mi.DisplayOrder)
                                    .Select(mi => (object)new {
                                        imageId = mi.ImageId,
                                        path = storedImageIds.Contains(mi.ImageId) ? $"images/{mi.ImageId}.webp" : null
                                    })
                                    .ToList(),
                            createdAt = NormalizeUtc(m.CreatedAt),
                            updatedAt = NormalizeUtc(m.UpdatedAt)
                        })
                        .ToList();

                    exportedConversations.Add(new {
                        conversationId = conv.Id,
                        title = conv.Title,
                        isGroup = conv.IsGroup,
                        createdAt = NormalizeUtc(conv.CreatedAt),
                        updatedAt = NormalizeUtc(conv.UpdatedAt),
                        members = membersExport,
                        messages = messagesExport
                    });

                    var convMd = BuildConversationMarkdown(conv, orderedMessages, userId, storedImageIds);
                    await WriteTextEntryAsync(archive, $"messages/conversations/{conv.Id}.md", convMd, CompressionLevel.Fastest, cancellationToken);
                }

                await WriteTextEntryAsync(archive, "messages/conversations.json", JsonSerializer.Serialize(exportedConversations, JsonOptions), CompressionLevel.Fastest, cancellationToken);

                // 画像メタデータ
                var imagesExport = orderedSelectedImages
                    .Select(img => new {
                        id = img.Id,
                        name = img.Name,
                        contentType = img.ContentType,
                        fileSize = img.FileSize,
                        width = img.Width,
                        height = img.Height,
                        alt = img.Alt,
                        figcaption = img.Figcaption,
                        isOwnedBySelf = img.UserId == userId,
                        path = storedImageIds.Contains(img.Id) ? $"images/{img.Id}.webp" : null,
                        missingFromStorage = missingImageIds.Contains(img.Id),
                        excludedBySizeLimit = skippedForActualSizeIds.Contains(img.Id),
                        createdAt = NormalizeUtc(img.CreatedAt)
                    })
                    .ToList();
                await WriteTextEntryAsync(archive, "images/images.json", JsonSerializer.Serialize(imagesExport, JsonOptions), CompressionLevel.Fastest, cancellationToken);

                // manifest.json / README.txt
                var manifest = new {
                    formatVersion = ArchiveFormatVersion,
                    exportedAt,
                    maxArchiveSizeBytes,
                    counts = new {
                        posts = selectedPosts.Count,
                        comments = selectedComments.Count,
                        messages = includedMessageCount,
                        conversations = exportedConversations.Count,
                        images = storedImageIds.Count,
                        missingImages = missingImageIds.Count
                    },
                    isTruncated,
                    excluded = new {
                        posts = excludedPostCount,
                        comments = excludedCommentCount,
                        messages = excludedMessageCount,
                        images = excludedImageIds.Count
                    },
                    oldestIncludedAt
                };
                await WriteTextEntryAsync(archive, "manifest.json", JsonSerializer.Serialize(manifest, JsonOptions), CompressionLevel.Fastest, cancellationToken);

                var readme = BuildReadme(
                    exportedAt,
                    maxArchiveSizeBytes,
                    selectedPosts.Count,
                    selectedComments.Count,
                    includedMessageCount,
                    storedImageIds.Count,
                    missingImageIds.Count,
                    isTruncated,
                    excludedPostCount,
                    excludedCommentCount,
                    excludedMessageCount,
                    excludedImageIds.Count,
                    oldestIncludedAt);
                await WriteTextEntryAsync(archive, "README.txt", readme, CompressionLevel.Fastest, cancellationToken);
            }

            var finalSize = new FileInfo(outputZipPath).Length;
            return new BackupBuildResult {
                ArchiveSizeBytes = finalSize,
                PostCount = selectedPosts.Count,
                CommentCount = selectedComments.Count,
                MessageCount = selectedMessagesByConv.Values.Sum(l => l.Count),
                ImageCount = storedImageIds.Count,
                IsTruncated = isTruncated,
                ExcludedPostCount = excludedPostCount,
                ExcludedCommentCount = excludedCommentCount,
                ExcludedMessageCount = excludedMessageCount,
                ExcludedImageCount = excludedImageIds.Count,
                MissingImageCount = missingImageIds.Count,
                OldestIncludedAt = oldestIncludedAt
            };
        }

        private static string SerializeProfileJson(UserProfileSnapshot user, HashSet<long> storedImageIds) {
            var dto = new {
                id = user.Id,
                userName = user.UserName,
                dateOfBirth = user.DateOfBirth.ToString("yyyy-MM-dd"),
                bio = user.Bio,
                useMarkdownBio = user.UseMarkdownBio,
                externalUrls = user.ExternalUrls,
                isProfilePublic = user.IsProfilePublic,
                showSexual = user.ShowSexual,
                showViolence = user.ShowViolence,
                notifyMessages = user.NotifyMessages,
                notifyReplies = user.NotifyReplies,
                notifyReactions = user.NotifyReactions,
                activeAvatarImageId = user.ActiveAvatarImageId,
                activeAvatarPath = user.ActiveAvatarImageId.HasValue && storedImageIds.Contains(user.ActiveAvatarImageId.Value)
                    ? $"images/{user.ActiveAvatarImageId.Value}.webp"
                    : null,
                headerImageId = user.HeaderImageId,
                headerPath = user.HeaderImageId.HasValue && storedImageIds.Contains(user.HeaderImageId.Value)
                    ? $"images/{user.HeaderImageId.Value}.webp"
                    : null
            };
            return JsonSerializer.Serialize(dto, JsonOptions);
        }

        private static string BuildPostMarkdown(Post post, HashSet<long> storedImageIds) {
            var sb = new StringBuilder();
            var tags = post.PostTags
                .OrderBy(pt => pt.DisplayOrder)
                .Select(pt => pt.Tag?.TagText)
                .Where(t => !string.IsNullOrEmpty(t))
                .ToList();

            sb.AppendLine("---");
            sb.AppendLine($"id: {post.Id}");
            sb.AppendLine($"title: {YamlQuote(post.Subject)}");
            sb.AppendLine($"fandom: {YamlQuote(post.Fandom?.Name ?? string.Empty)}");
            sb.AppendLine($"createdAt: {NormalizeUtc(post.CreatedAt):O}");
            sb.AppendLine($"updatedAt: {NormalizeUtc(post.UpdatedAt):O}");
            sb.AppendLine($"isPublic: {post.IsPublic.ToString().ToLowerInvariant()}");
            sb.AppendLine($"isSexual: {post.IsSexual.ToString().ToLowerInvariant()}");
            sb.AppendLine($"isViolence: {post.IsViolence.ToString().ToLowerInvariant()}");
            sb.AppendLine($"useMarkdown: {post.UseMarkdown.ToString().ToLowerInvariant()}");
            if (tags.Count > 0) {
                sb.AppendLine("tags:");
                foreach (var tag in tags) {
                    sb.AppendLine($"  - {YamlQuote(tag!)}");
                }
            }
            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine($"# {post.Subject}");
            sb.AppendLine();
            sb.AppendLine(RewriteImageLinks(post.Body, storedImageIds, "../images/"));

            var attached = post.PostImages.OrderBy(pi => pi.DisplayOrder).ToList();
            if (attached.Count > 0) {
                sb.AppendLine();
                sb.AppendLine("## Attachments");
                foreach (var pi in attached) {
                    if (storedImageIds.Contains(pi.ImageId)) {
                        sb.AppendLine($"![{pi.ImageId}](../images/{pi.ImageId}.webp)");
                    } else {
                        sb.AppendLine($"- Image #{pi.ImageId} (not included in archive)");
                    }
                }
            }

            return sb.ToString();
        }

        private static string BuildCommentMarkdown(Comment comment, HashSet<long> storedImageIds) {
            var sb = new StringBuilder();
            sb.AppendLine("---");
            sb.AppendLine($"id: {comment.Id}");
            if (comment.DocId.HasValue) sb.AppendLine($"postId: {comment.DocId.Value}");
            if (comment.ImageId.HasValue) sb.AppendLine($"imageId: {comment.ImageId.Value}");
            if (comment.ParentId.HasValue) sb.AppendLine($"parentId: {comment.ParentId.Value}");
            sb.AppendLine($"number: {comment.Number}");
            sb.AppendLine($"isDeleted: {comment.IsDeleted.ToString().ToLowerInvariant()}");
            sb.AppendLine($"createdAt: {NormalizeUtc(comment.CreatedAt):O}");
            sb.AppendLine("---");
            sb.AppendLine();

            if (comment.IsDeleted) {
                sb.AppendLine("*(Deleted comment)*");
            } else {
                sb.AppendLine(RewriteImageLinks(comment.Text, storedImageIds, "../images/"));
                var attached = comment.CommentImages.OrderBy(ci => ci.DisplayOrder).ToList();
                if (attached.Count > 0) {
                    sb.AppendLine();
                    sb.AppendLine("## Attachments");
                    foreach (var ci in attached) {
                        if (storedImageIds.Contains(ci.ImageId)) {
                            sb.AppendLine($"![{ci.ImageId}](../images/{ci.ImageId}.webp)");
                        } else {
                            sb.AppendLine($"- Image #{ci.ImageId} (not included in archive)");
                        }
                    }
                }
            }

            return sb.ToString();
        }

        private static string BuildConversationMarkdown(
            Conversation conv,
            List<Message> orderedMessages,
            string selfUserId,
            HashSet<long> storedImageIds) {
            var sb = new StringBuilder();
            sb.AppendLine("---");
            sb.AppendLine($"conversationId: {conv.Id}");
            sb.AppendLine($"title: {YamlQuote(conv.Title)}");
            sb.AppendLine($"isGroup: {conv.IsGroup.ToString().ToLowerInvariant()}");
            sb.AppendLine($"createdAt: {NormalizeUtc(conv.CreatedAt):O}");
            sb.AppendLine($"updatedAt: {NormalizeUtc(conv.UpdatedAt):O}");
            sb.AppendLine("---");
            sb.AppendLine();

            var title = string.IsNullOrWhiteSpace(conv.Title) ? $"Conversation #{conv.Id}" : conv.Title;
            sb.AppendLine($"# {title}");
            sb.AppendLine();

            foreach (var msg in orderedMessages) {
                var senderName = msg.Sender?.IsWithdrawn == true
                    ? "Withdrawn user"
                    : (msg.Sender?.UserName ?? "Unknown");
                var roleSuffix = msg.SenderId == selfUserId ? " (self)" : string.Empty;
                sb.AppendLine($"## [{NormalizeUtc(msg.CreatedAt):yyyy-MM-dd HH:mm:ss} UTC] {senderName}{roleSuffix}");
                if (msg.IsDeleted) {
                    sb.AppendLine("*(Deleted message)*");
                } else {
                    if (!string.IsNullOrWhiteSpace(msg.Subject)) {
                        sb.AppendLine($"**Subject:** {msg.Subject}");
                        sb.AppendLine();
                    }
                    sb.AppendLine(RewriteImageLinks(msg.Body, storedImageIds, "../../images/"));
                    var attached = msg.MessageImages.OrderBy(mi => mi.DisplayOrder).ToList();
                    if (attached.Count > 0) {
                        sb.AppendLine();
                        foreach (var mi in attached) {
                            if (storedImageIds.Contains(mi.ImageId)) {
                                sb.AppendLine($"![{mi.ImageId}](../../images/{mi.ImageId}.webp)");
                            } else {
                                sb.AppendLine($"- Image #{mi.ImageId} (not included in archive)");
                            }
                        }
                    }
                }
                sb.AppendLine();
            }

            return sb.ToString();
        }

        private static string BuildReadme(
            DateTime exportedAt,
            long maxArchiveSizeBytes,
            int postCount,
            int commentCount,
            int messageCount,
            int imageCount,
            int missingImageCount,
            bool isTruncated,
            int excludedPostCount,
            int excludedCommentCount,
            int excludedMessageCount,
            int excludedImageCount,
            DateTime? oldestIncludedAt) {
            var sb = new StringBuilder();
            sb.AppendLine("meguri User Data Backup");
            sb.AppendLine("=======================");
            sb.AppendLine($"Exported At (UTC): {exportedAt:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"Format Version: {ArchiveFormatVersion}");
            sb.AppendLine($"Max Archive Size Limit: {maxArchiveSizeBytes / (1024.0 * 1024.0):F0} MB");
            sb.AppendLine();
            sb.AppendLine("Included Counts:");
            sb.AppendLine($"- Posts: {postCount}");
            sb.AppendLine($"- Comments: {commentCount}");
            sb.AppendLine($"- Messages (including other participants in your conversations): {messageCount}");
            sb.AppendLine($"- Images: {imageCount}");
            if (missingImageCount > 0) {
                sb.AppendLine($"- Missing Images (not found in storage): {missingImageCount}");
            }

            if (isTruncated) {
                sb.AppendLine();
                sb.AppendLine("NOTICE: Archive Size Limit Reached");
                sb.AppendLine("Older items were excluded to keep the archive within the size limit.");
                sb.AppendLine($"- Excluded Posts: {excludedPostCount}");
                sb.AppendLine($"- Excluded Comments: {excludedCommentCount}");
                sb.AppendLine($"- Excluded Messages: {excludedMessageCount}");
                sb.AppendLine($"- Excluded Images: {excludedImageCount}");
                if (oldestIncludedAt.HasValue) {
                    sb.AppendLine($"- Oldest Included Item (UTC): {oldestIncludedAt.Value:yyyy-MM-dd HH:mm:ss}");
                }
            }

            sb.AppendLine();
            sb.AppendLine("Directory Structure:");
            sb.AppendLine("- manifest.json            : Export metadata and counts");
            sb.AppendLine("- profile/                 : Profile JSON, bio Markdown, joined fandoms");
            sb.AppendLine("- posts/                   : Posts JSON and Markdown files");
            sb.AppendLine("- comments/                : Your comments JSON and Markdown files");
            sb.AppendLine("- messages/                : Conversations you joined (including others' replies)");
            sb.AppendLine("- reactions/reactions.json : Your reactions");
            sb.AppendLine("- images/                  : WebP images (stored uncompressed) and metadata JSON");
            sb.AppendLine();
            sb.AppendLine("Privacy Notice:");
            sb.AppendLine("This archive includes messages and attached images from other participants in");
            sb.AppendLine("conversations you joined. Please handle this file responsibly.");
            sb.AppendLine("Sensitive account credentials (password hash, security tokens, etc.) are excluded.");
            return sb.ToString();
        }

        private static string RewriteImageLinks(string content, HashSet<long> storedImageIds, string relativePrefix) {
            if (string.IsNullOrEmpty(content) || storedImageIds.Count == 0) {
                return content;
            }
            return ImageReferenceRegex.Replace(content, match => {
                if (long.TryParse(match.Groups["id"].Value, out var id) && storedImageIds.Contains(id)) {
                    return $"{relativePrefix}{id}.webp";
                }
                return match.Value;
            });
        }

        private static IEnumerable<long> ExtractImageIds(string? content) {
            if (string.IsNullOrEmpty(content)) yield break;
            foreach (Match match in ImageReferenceRegex.Matches(content)) {
                if (long.TryParse(match.Groups["id"].Value, out var id)) {
                    yield return id;
                }
            }
        }

        private static long EstimatePostBytes(Post post) {
            long bytes = Utf8NoBom.GetByteCount(post.Subject ?? string.Empty) * 2L
                + Utf8NoBom.GetByteCount(post.Body ?? string.Empty) * 2L
                + 512
                + EntryHeaderOverheadBytes;
            return bytes;
        }

        private static long EstimateCommentBytes(Comment comment) {
            if (comment.IsDeleted) return 256 + EntryHeaderOverheadBytes;
            return Utf8NoBom.GetByteCount(comment.Text ?? string.Empty) * 2L + 384 + EntryHeaderOverheadBytes;
        }

        private static long EstimateMessageBytes(Message msg) {
            if (msg.IsDeleted) return 256;
            return Utf8NoBom.GetByteCount(msg.Subject ?? string.Empty) * 2L
                + Utf8NoBom.GetByteCount(msg.Body ?? string.Empty) * 2L
                + 384;
        }

        private static void CountExcluded(
            TimelineItemKind kind,
            ref int excludedPosts,
            ref int excludedComments,
            ref int excludedMessages) {
            switch (kind) {
                case TimelineItemKind.Post: excludedPosts++; break;
                case TimelineItemKind.Comment: excludedComments++; break;
                case TimelineItemKind.Message: excludedMessages++; break;
            }
        }

        private static async Task WriteTextEntryAsync(
            ZipArchive archive,
            string entryPath,
            string content,
            CompressionLevel level,
            CancellationToken cancellationToken) {
            var entry = archive.CreateEntry(entryPath, level);
            await using var stream = entry.Open();
            var bytes = Utf8NoBom.GetBytes(content);
            await stream.WriteAsync(bytes, cancellationToken);
        }

        private static string YamlQuote(string value) {
            var escaped = (value ?? string.Empty)
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r", " ")
                .Replace("\n", " ");
            return $"\"{escaped}\"";
        }

        private static DateTime NormalizeUtc(DateTime value) =>
            value.Kind == DateTimeKind.Local
                ? value.ToUniversalTime()
                : DateTime.SpecifyKind(value, DateTimeKind.Utc);

        private static void TryDeleteFile(string path) {
            try {
                if (File.Exists(path)) {
                    File.Delete(path);
                }
            } catch {
                // ignore cleanup failures
            }
        }

        private enum TimelineItemKind {
            Post = 0,
            Comment = 1,
            Message = 2
        }

        private sealed class TimelineItem {
            public TimelineItemKind Kind { get; init; }
            public long Id { get; init; }
            public DateTime CreatedAt { get; init; }
            public long EstimatedTextBytes { get; init; }
            public List<long> ImageIds { get; init; } = new();
            public Post? Post { get; init; }
            public Comment? Comment { get; init; }
            public Conversation? Conversation { get; init; }
            public Message? Message { get; init; }
        }

        private sealed class UserProfileSnapshot {
            public string Id { get; init; } = string.Empty;
            public string UserName { get; init; } = string.Empty;
            public bool IsWithdrawn { get; init; }
            public DateOnly DateOfBirth { get; init; }
            public string Bio { get; init; } = string.Empty;
            public bool UseMarkdownBio { get; init; }
            public string ExternalUrls { get; init; } = string.Empty;
            public bool IsProfilePublic { get; init; }
            public bool ShowSexual { get; init; }
            public bool ShowViolence { get; init; }
            public bool NotifyMessages { get; init; }
            public bool NotifyReplies { get; init; }
            public bool NotifyReactions { get; init; }
            public long? ActiveAvatarImageId { get; init; }
            public long? HeaderImageId { get; init; }
        }
    }
}
