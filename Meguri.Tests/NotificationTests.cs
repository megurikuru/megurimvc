using System.Security.Claims;
using System.Text.Encodings.Web;
using Meguri.Controllers;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Meguri.ViewModels.Manage;
using Meguri.ViewModels.Message;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meguri.Tests {
    public class NotificationTests {
        [Fact]
        public async Task NotifyMessageSentAsync_CreatesNewMessageOrMessageReplyWithoutDuplicatesOrSelfNotification() {
            await using var db = CreateDatabase();
            var service = new NotificationService(db);

            var alice = CreateUser("alice", "Alice");
            var bob = CreateUser("bob", "Bob");
            var carol = CreateUser("carol", "Carol");
            var withdrawn = CreateUser("dave", "Dave");
            withdrawn.IsWithdrawn = true;
            db.Users.AddRange(alice, bob, carol, withdrawn);

            var conv = new Conversation { Id = 10, Title = "創作雑談", IsGroup = true };
            conv.Members.Add(new ConversationMember { ConversationId = 10, UserId = alice.Id });
            conv.Members.Add(new ConversationMember { ConversationId = 10, UserId = bob.Id });
            conv.Members.Add(new ConversationMember { ConversationId = 10, UserId = carol.Id });
            conv.Members.Add(new ConversationMember { ConversationId = 10, UserId = withdrawn.Id });
            db.Conversations.Add(conv);

            var rootMsg = new Message {
                Id = 100,
                ConversationId = 10,
                SenderId = alice.Id,
                Body = "こんにちは！"
            };
            db.Messages.Add(rootMsg);
            await db.SaveChangesAsync();

            await service.NotifyMessageSentAsync(rootMsg);

            var firstBatch = await db.Notifications.OrderBy(n => n.RecipientUserId).ToListAsync();
            Assert.Equal(2, firstBatch.Count);
            Assert.All(firstBatch, n => {
                Assert.Equal(NotificationType.NewMessage, n.Type);
                Assert.Equal(alice.Id, n.ActorUserId);
                Assert.Equal(10, n.ConversationId);
                Assert.Equal(100, n.MessageId);
                Assert.False(n.IsRead);
            });
            Assert.Equal(["bob", "carol"], firstBatch.Select(n => n.RecipientUserId).ToArray());

            var replyMsg = new Message {
                Id = 101,
                ConversationId = 10,
                SenderId = bob.Id,
                ParentMessageId = rootMsg.Id,
                Body = "返信です！"
            };
            db.Messages.Add(replyMsg);
            await db.SaveChangesAsync();

            await service.NotifyMessageSentAsync(replyMsg);

            var secondBatch = await db.Notifications
                .Where(n => n.MessageId == 101)
                .OrderBy(n => n.RecipientUserId)
                .ToListAsync();

            Assert.Equal(2, secondBatch.Count);
            var aliceNotif = Assert.Single(secondBatch, n => n.RecipientUserId == alice.Id);
            Assert.Equal(NotificationType.MessageReply, aliceNotif.Type);

            var carolNotif = Assert.Single(secondBatch, n => n.RecipientUserId == carol.Id);
            Assert.Equal(NotificationType.NewMessage, carolNotif.Type);

            Assert.DoesNotContain(secondBatch, n => n.RecipientUserId == bob.Id);
            Assert.DoesNotContain(secondBatch, n => n.RecipientUserId == withdrawn.Id);
        }

        [Fact]
        public async Task NotifyCommentCreatedAsync_CreatesPostCommentAndCommentReplyWithoutDuplicatesOrSelfNotification() {
            await using var db = CreateDatabase();
            var service = new NotificationService(db);

            var alice = CreateUser("alice", "Alice");
            var bob = CreateUser("bob", "Bob");
            var carol = CreateUser("carol", "Carol");
            db.Users.AddRange(alice, bob, carol);

            var post = new Post { Id = 1, UserId = alice.Id, FandomId = 1, Subject = "作品A", Body = "本文" };
            db.Posts.Add(post);
            await db.SaveChangesAsync();

            // 自分の投稿への自己コメントは通知しない
            var selfComment = new Comment { Id = 10, DocId = 1, UserId = alice.Id, Text = "補足" };
            db.Comments.Add(selfComment);
            await db.SaveChangesAsync();
            await service.NotifyCommentCreatedAsync(selfComment);
            Assert.Empty(await db.Notifications.ToListAsync());

            // Bob が Alice の投稿にコメント -> Alice に PostComment
            var bobComment = new Comment { Id = 11, DocId = 1, UserId = bob.Id, Text = "素敵です" };
            db.Comments.Add(bobComment);
            await db.SaveChangesAsync();
            await service.NotifyCommentCreatedAsync(bobComment);

            var n1 = Assert.Single(await db.Notifications.Where(n => n.CommentId == 11).ToListAsync());
            Assert.Equal(alice.Id, n1.RecipientUserId);
            Assert.Equal(NotificationType.PostComment, n1.Type);

            // Carol が Bob のコメントに返信 -> Bob に CommentReply、Alice に PostComment
            var carolReply = new Comment { Id = 12, DocId = 1, ParentId = bobComment.Id, UserId = carol.Id, Text = "同感です" };
            db.Comments.Add(carolReply);
            await db.SaveChangesAsync();
            await service.NotifyCommentCreatedAsync(carolReply);

            var n2 = await db.Notifications.Where(n => n.CommentId == 12).ToListAsync();
            Assert.Equal(2, n2.Count);
            Assert.Equal(NotificationType.CommentReply, Assert.Single(n2, n => n.RecipientUserId == bob.Id).Type);
            Assert.Equal(NotificationType.PostComment, Assert.Single(n2, n => n.RecipientUserId == alice.Id).Type);

            // Bob が Alice のコメント(selfComment)に返信 -> Alice は投稿者かつ親コメント作者だが CommentReply 1件のみ（重複なし）
            var bobReplyToAlice = new Comment { Id = 13, DocId = 1, ParentId = selfComment.Id, UserId = bob.Id, Text = "なるほど" };
            db.Comments.Add(bobReplyToAlice);
            await db.SaveChangesAsync();
            await service.NotifyCommentCreatedAsync(bobReplyToAlice);

            var n3 = Assert.Single(await db.Notifications.Where(n => n.CommentId == 13).ToListAsync());
            Assert.Equal(alice.Id, n3.RecipientUserId);
            Assert.Equal(NotificationType.CommentReply, n3.Type);
        }

        [Fact]
        public async Task ReactionController_Toggle_RemovesUnreadOnUntoggleAndPreventsReadRetoggleSpam() {
            await using var db = CreateDatabase();
            var service = new NotificationService(db);

            var alice = CreateUser("alice", "Alice");
            var bob = CreateUser("bob", "Bob");
            db.Users.AddRange(alice, bob);
            db.Posts.Add(new Post { Id = 1, UserId = alice.Id, FandomId = 1, Subject = "Post", Body = "Body" });
            await db.SaveChangesAsync();

            var bobController = CreateReactionController(db, service, bob.Id);

            // 1. Bob がリアクション追加 -> 未読通知が作成される
            await bobController.Toggle("Post", 1, (int)ReactionType.Like);
            Assert.True(await service.HasUnreadAsync(alice.Id));
            Assert.Single(await db.Notifications.ToListAsync());

            // 2. 未読のままリアクション解除 -> 未読通知ごと消える（ゴースト通知防止）
            await bobController.Toggle("Post", 1, (int)ReactionType.Like);
            Assert.False(await service.HasUnreadAsync(alice.Id));
            Assert.Empty(await db.Notifications.ToListAsync());

            // 3. 再度リアクション追加 -> 既読にする -> 解除して再追加しても未読に戻らない（連打スパム防止）
            await bobController.Toggle("Post", 1, (int)ReactionType.Like);
            await service.MarkPostReadAsync(alice.Id, 1);
            Assert.False(await service.HasUnreadAsync(alice.Id));

            await bobController.Toggle("Post", 1, (int)ReactionType.Like); // OFF
            await bobController.Toggle("Post", 1, (int)ReactionType.Like); // ON again

            var notif = Assert.Single(await db.Notifications.ToListAsync());
            Assert.True(notif.IsRead);
            Assert.False(await service.HasUnreadAsync(alice.Id));

            // 4. 自分の投稿へのリアクションは通知されない
            var aliceController = CreateReactionController(db, service, alice.Id);
            await aliceController.Toggle("Post", 1, (int)ReactionType.Bravo);
            Assert.Single(await db.Notifications.ToListAsync());
        }

        [Fact]
        public async Task NotificationPreferences_RespectPerCategoryOptOut() {
            await using var db = CreateDatabase();
            var service = new NotificationService(db);

            var recipient = CreateUser("recipient", "Recipient");
            recipient.NotifyMessages = false;
            recipient.NotifyReplies = false;
            recipient.NotifyReactions = false;
            var actor = CreateUser("actor", "Actor");
            db.Users.AddRange(recipient, actor);

            var conv = new Conversation { Id = 1 };
            conv.Members.Add(new ConversationMember { ConversationId = 1, UserId = recipient.Id });
            conv.Members.Add(new ConversationMember { ConversationId = 1, UserId = actor.Id });
            db.Conversations.Add(conv);

            var post = new Post { Id = 1, UserId = recipient.Id, FandomId = 1, Subject = "S", Body = "B" };
            db.Posts.Add(post);

            var msg = new Message { Id = 1, ConversationId = 1, SenderId = actor.Id, Body = "DM" };
            var comment = new Comment { Id = 1, DocId = 1, UserId = actor.Id, Text = "Comment" };
            db.Messages.Add(msg);
            db.Comments.Add(comment);
            await db.SaveChangesAsync();

            await service.NotifyMessageSentAsync(msg);
            await service.NotifyCommentCreatedAsync(comment);
            await service.NotifyReactionToggledAsync(actor.Id, "Post", 1, ReactionType.Like, isAdded: true);

            Assert.Empty(await db.Notifications.ToListAsync());
        }

        [Fact]
        public async Task SoftDeleteAndZoning_ProtectDeletedAndRestrictedContentAndEnforceTargetAccess() {
            await using var db = CreateDatabase();
            var service = new NotificationService(db);

            var alice = CreateUser("alice", "Alice", new DateOnly(2000, 1, 1));
            alice.ShowSexual = false; // R-18 非表示設定
            var bob = CreateUser("bob", "Bob", new DateOnly(2000, 1, 1));
            var carol = CreateUser("carol", "Carol", new DateOnly(2000, 1, 1));
            db.Users.AddRange(alice, bob, carol);

            // Bob の R-18 投稿上で Alice のコメントに Carol が返信したケース
            var sexualPost = new Post {
                Id = 50,
                UserId = bob.Id,
                FandomId = 1,
                Subject = "SECRET_R18_TITLE",
                Body = "SECRET_R18_BODY",
                IsSexual = true
            };
            var aliceComment = new Comment { Id = 500, DocId = 50, UserId = alice.Id, Text = "Alice comment" };
            var carolReply = new Comment { Id = 501, DocId = 50, ParentId = 500, UserId = carol.Id, Text = "SECRET_R18_REPLY" };
            var unreadReply = new Comment { Id = 502, DocId = 50, ParentId = 500, UserId = carol.Id, Text = "WILL_DELETE" };
            db.Posts.Add(sexualPost);
            db.Comments.AddRange(aliceComment, carolReply, unreadReply);
            await db.SaveChangesAsync();

            await service.NotifyCommentCreatedAsync(carolReply);
            await service.NotifyCommentCreatedAsync(unreadReply);

            // 未読コメントが論理削除されたら未読通知は消える
            unreadReply.IsDeleted = true;
            await db.SaveChangesAsync();
            await service.HandleCommentDeletedAsync(unreadReply.Id);

            var remaining = Assert.Single(await db.Notifications.Where(n => n.RecipientUserId == alice.Id).ToListAsync());
            Assert.Equal(carolReply.Id, remaining.CommentId);

            // R-18 非表示中の Alice が通知一覧を開いたとき、R-18 本文・タイトルが漏洩しないこと
            var manageController = CreateManageController(db, service, alice);
            var viewResult = Assert.IsType<ViewResult>(await manageController.Notifications());
            var vm = Assert.IsType<NotificationsViewModel>(viewResult.Model);
            var item = Assert.Single(vm.Notifications);
            Assert.Equal("Notification_Preview_ZoningHidden", item.PreviewText);
            Assert.DoesNotContain("SECRET_R18", item.SummaryText);
            Assert.DoesNotContain("SECRET_R18", item.PreviewText);
            Assert.False(item.IsTargetAvailable);

            // 他人(Bob)が Alice の通知IDを指定しても null が返り既読化されない
            Assert.Null(await service.MarkReadAndResolveTargetUrlAsync(remaining.Id, bob.Id));
            Assert.False((await db.Notifications.FindAsync(remaining.Id))!.IsRead);

            // Alice 本人がクリックすると既読にはなるが、ゾーニング制限のため遷移URLは null（安全に通知一覧へフォールバック）
            Assert.Null(await service.MarkReadAndResolveTargetUrlAsync(remaining.Id, alice.Id));
            Assert.True((await db.Notifications.FindAsync(remaining.Id))!.IsRead);

            // Alice が R-18 表示を ON にすれば対象コメントへの URL が解決される
            alice.ShowSexual = true;
            await db.SaveChangesAsync();
            var resolvedUrl = await service.MarkReadAndResolveTargetUrlAsync(remaining.Id, alice.Id);
            Assert.Equal("/Post/Details/50#comment-501", resolvedUrl);
        }

        [Fact]
        public async Task MessageController_Details_WithMessageId_ResolvesPageSkipAndMarksConversationRead() {
            await using var db = CreateDatabase();
            var service = new NotificationService(db);

            var alice = CreateUser("alice", "Alice");
            var bob = CreateUser("bob", "Bob");
            db.Users.AddRange(alice, bob);

            var conv = new Conversation { Id = 77, Title = "Long Thread" };
            conv.Members.Add(new ConversationMember { ConversationId = 77, UserId = alice.Id });
            conv.Members.Add(new ConversationMember { ConversationId = 77, UserId = bob.Id });
            db.Conversations.Add(conv);

            var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            // 最古のルートメッセージ(Id=1)とその返信を先に保存し、過去日時を設定した上で新しいスレッド14件を作成する
            // (ApplyAuditFields は Added 時に CreatedAt を現在時刻にするため、保存後に過去日時へ更新する)
            var oldestRoot = new Message {
                Id = 1,
                ConversationId = 77,
                SenderId = alice.Id,
                Body = "Root 1"
            };
            var replyToOldest = new Message {
                Id = 999,
                ConversationId = 77,
                SenderId = bob.Id,
                ParentMessageId = 1,
                Body = "Reply to oldest thread"
            };
            db.Messages.AddRange(oldestRoot, replyToOldest);
            await db.SaveChangesAsync();

            oldestRoot.CreatedAt = baseTime.AddMinutes(1);
            replyToOldest.CreatedAt = baseTime.AddMinutes(1).AddSeconds(30);
            await db.SaveChangesAsync();

            for (int i = 2; i <= 15; i++) {
                db.Messages.Add(new Message {
                    Id = i,
                    ConversationId = 77,
                    SenderId = bob.Id,
                    Body = $"Root {i}"
                });
            }
            await db.SaveChangesAsync();

            await service.NotifyMessageSentAsync(replyToOldest);
            Assert.True(await service.HasUnreadAsync(alice.Id));

            var controller = CreateMessageController(db, service, alice);
            var result = Assert.IsType<ViewResult>(await controller.Details(77, date: null, skip: null, messageId: 999));
            var detailVm = Assert.IsType<MessageRoomViewModel>(result.Model);

            // Id=1 のルートスレッドが含まれる2ページ目(skip=10)が自動選択され、通知が既読になること
            Assert.Equal(10, detailVm.Skip);
            Assert.Contains(detailVm.Messages, m => m.Id == 1);
            Assert.Contains(detailVm.Messages, m => m.Id == 999);
            Assert.False(await service.HasUnreadAsync(alice.Id));
        }

        [Fact]
        public async Task ManageController_OptionsAndNotifications_PersistSettingsFilterUnreadAndMarkAllRead() {
            await using var db = CreateDatabase();
            var service = new NotificationService(db);

            var alice = CreateUser("alice", "Alice");
            var bob = CreateUser("bob", "Bob");
            db.Users.AddRange(alice, bob);

            db.Notifications.AddRange(
                new Notification {
                    Id = 1,
                    RecipientUserId = alice.Id,
                    ActorUserId = bob.Id,
                    Type = NotificationType.NewMessage,
                    IsRead = false,
                    CreatedAt = DateTime.UtcNow.AddMinutes(-5),
                    UpdatedAt = DateTime.UtcNow.AddMinutes(-5)
                },
                new Notification {
                    Id = 2,
                    RecipientUserId = alice.Id,
                    ActorUserId = bob.Id,
                    Type = NotificationType.PostComment,
                    IsRead = true,
                    ReadAt = DateTime.UtcNow.AddMinutes(-1),
                    CreatedAt = DateTime.UtcNow.AddMinutes(-10),
                    UpdatedAt = DateTime.UtcNow.AddMinutes(-10)
                });
            await db.SaveChangesAsync();

            var controller = CreateManageController(db, service, alice);

            // 未読のみフィルタでは 1件だけ返る
            var unreadView = Assert.IsType<ViewResult>(await controller.Notifications(unreadOnly: true));
            var unreadVm = Assert.IsType<NotificationsViewModel>(unreadView.Model);
            Assert.Single(unreadVm.Notifications);
            Assert.Equal(1, unreadVm.UnreadCount);

            // すべて既読にする
            await controller.MarkAllNotificationsRead(unreadOnly: true);
            Assert.False(await service.HasUnreadAsync(alice.Id));
            Assert.Equal(0, await db.Notifications.CountAsync(n => n.RecipientUserId == alice.Id && !n.IsRead));

            // オプション保存で通知カテゴリ設定が更新される
            await controller.Options(new OptionsViewModel {
                Culture = "ja",
                ColorMode = "auto",
                NotifyMessages = true,
                NotifyReplies = false,
                NotifyReactions = false
            });

            Assert.True(alice.NotifyMessages);
            Assert.False(alice.NotifyReplies);
            Assert.False(alice.NotifyReactions);
        }

        [Fact]
        public async Task PruneAndOpenNotification_ExpireOldReadItemsKeepUnreadAndRedirectSafely() {
            await using var db = CreateDatabase();
            var service = new NotificationService(db);

            var alice = CreateUser("alice", "Alice");
            var bob = CreateUser("bob", "Bob");
            db.Users.AddRange(alice, bob);

            var post = new Post { Id = 88, UserId = alice.Id, FandomId = 1, Subject = "Post 88", Body = "Body" };
            var comment = new Comment { Id = 880, DocId = 88, UserId = bob.Id, Text = "Nice!" };
            db.Posts.Add(post);
            db.Comments.Add(comment);

            var oldRead = new Notification {
                Id = 1,
                RecipientUserId = alice.Id,
                ActorUserId = bob.Id,
                Type = NotificationType.PostComment,
                PostId = 88,
                IsRead = true,
                ReadAt = DateTime.UtcNow.AddDays(-95)
            };
            var oldUnread = new Notification {
                Id = 2,
                RecipientUserId = alice.Id,
                ActorUserId = bob.Id,
                Type = NotificationType.PostComment,
                PostId = 88,
                CommentId = 880,
                IsRead = false
            };
            var orphanTarget = new Notification {
                Id = 3,
                RecipientUserId = alice.Id,
                ActorUserId = bob.Id,
                Type = NotificationType.PostReaction,
                PostId = null,
                IsRead = false
            };
            db.Notifications.AddRange(oldRead, oldUnread, orphanTarget);
            await db.SaveChangesAsync();

            oldRead.CreatedAt = DateTime.UtcNow.AddDays(-95);
            oldUnread.CreatedAt = DateTime.UtcNow.AddDays(-95);
            await db.SaveChangesAsync();

            await service.PruneOldNotificationsAsync(alice.Id);

            // 90日超の既読は削除され、90日超でも未読は保護される
            var remainingIds = await db.Notifications.Select(n => n.Id).OrderBy(id => id).ToListAsync();
            Assert.Equal([2L, 3L], remainingIds);

            var controller = CreateManageController(db, service, alice);

            // 有効な通知を開くと既読化されて対象コメントアンカーへ LocalRedirect される
            var redirect = Assert.IsType<LocalRedirectResult>(await controller.OpenNotification(2));
            Assert.Equal("/Post/Details/88#comment-880", redirect.Url);
            Assert.True((await db.Notifications.FindAsync(2L))!.IsRead);

            // 対象削除済みの通知を開くと既読化された上で通知一覧へ安全にリダイレクトされる
            var fallback = Assert.IsType<RedirectToActionResult>(await controller.OpenNotification(3));
            Assert.Equal(nameof(ManageController.Notifications), fallback.ActionName);
            Assert.True((await db.Notifications.FindAsync(3L))!.IsRead);
        }

        private static ApplicationDbContext CreateDatabase() =>
            new(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options);

        private static ApplicationUser CreateUser(string id, string userName, DateOnly? dob = null) =>
            new() {
                Id = id,
                UserName = userName,
                NormalizedUserName = userName.ToUpperInvariant(),
                Email = $"{id}@example.com",
                NormalizedEmail = $"{id}@example.com".ToUpperInvariant(),
                DateOfBirth = dob ?? new DateOnly(1995, 5, 5)
            };

        private static ReactionController CreateReactionController(
            ApplicationDbContext db,
            INotificationService notificationService,
            string userId) {
            var httpContext = new DefaultHttpContext {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId)], "Test"))
            };
            var actionContext = new ActionContext(httpContext, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor());
            return new ReactionController(db, new PassThroughLocalizer(), notificationService) {
                ControllerContext = new ControllerContext(actionContext)
            };
        }

        private static MessageController CreateMessageController(
            ApplicationDbContext db,
            INotificationService notificationService,
            ApplicationUser currentUser) {
            var userManager = new StubUserManager(currentUser);
            var httpContext = new DefaultHttpContext {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, currentUser.Id)], "Test"))
            };
            var controller = new MessageController(
                db,
                userManager,
                new NoOpR2StorageService(),
                new NoOpImageProcessingService(),
                new MarkdownService(),
                new PassThroughLocalizer(),
                notificationService) {
                ControllerContext = new ControllerContext { HttpContext = httpContext },
                TempData = new TempDataDictionary(httpContext, new DictionaryTempDataProvider())
            };
            return controller;
        }

        private static ManageController CreateManageController(
            ApplicationDbContext db,
            INotificationService notificationService,
            ApplicationUser currentUser) {
            var userManager = new StubUserManager(currentUser);
            var httpContext = new DefaultHttpContext {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, currentUser.Id)], "Test"))
            };
            var signInManager = new StubSignInManager(userManager, httpContext);
            var actionContext = new ActionContext(httpContext, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor());
            var controller = new ManageController(
                userManager,
                signInManager,
                new NoOpEmailSender(),
                NullLogger<ManageController>.Instance,
                UrlEncoder.Default,
                new PassThroughLocalizer(),
                db,
                new NoOpR2StorageService(),
                new NoOpImageProcessingService(),
                Options.Create(new BackupConf()),
                new MarkdownService(),
                notificationService) {
                ControllerContext = new ControllerContext(actionContext),
                TempData = new TempDataDictionary(httpContext, new DictionaryTempDataProvider()),
                Url = new SimpleUrlHelper(actionContext)
            };
            return controller;
        }

        private sealed class SimpleUrlHelper(ActionContext context) : IUrlHelper {
            public ActionContext ActionContext => context;
            public string? Action(UrlActionContext actionContext) => $"/{actionContext.Controller}/{actionContext.Action}";
            public string? Content(string? contentPath) => contentPath;
            public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith('/') && !url.StartsWith("//");
            public string? Link(string? routeName, object? values) => null;
            public string? RouteUrl(UrlRouteContext routeContext) => null;
        }

        private sealed class PassThroughLocalizer : IStringLocalizer<SharedResource> {
            public LocalizedString this[string name] => name switch {
                "Notification_Summary_PostCommentWithTitle" => new(name, "{0}:{1}"),
                "Notification_Summary_CommentReply" => new(name, "{0}"),
                _ => new(name, name)
            };
            public LocalizedString this[string name, params object[] arguments] => new(name, string.Format(this[name].Value, arguments));
            public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
        }

        private sealed class DictionaryTempDataProvider : ITempDataProvider {
            private readonly Dictionary<string, object> _data = new();
            public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>(_data);
            public void SaveTempData(HttpContext context, IDictionary<string, object> values) {
                _data.Clear();
                foreach (var kv in values) {
                    _data[kv.Key] = kv.Value;
                }
            }
        }

        private sealed class NoOpR2StorageService : IR2StorageService {
            public Task<string> UploadFileAsync(Stream stream, string key, string contentType = "image/webp", CancellationToken cancellationToken = default) => Task.FromResult(key);
            public Task<(Stream Stream, string ContentType)?> GetFileAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult<(Stream, string)?>(null);
            public Task<(bool Found, long BytesWritten, bool ExceededLimit)> CopyFileToStreamAsync(string key, Stream destination, long? maxBytes = null, CancellationToken cancellationToken = default) => Task.FromResult((false, 0L, false));
            public Task<string> GetPreSignedDownloadUrlAsync(string key, TimeSpan expiry, string? downloadFileName = null, CancellationToken cancellationToken = default) => Task.FromResult(key);
            public Task<bool> DeleteFileAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(true);
            public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default) => Task.CompletedTask;
        }

        private sealed class NoOpImageProcessingService : IImageProcessingService {
            public Task<ProcessedImageResult> ProcessAndOptimizeImageAsync(IFormFile file, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
            public Task<ProcessedImageResult> ProcessAndOptimizeImageAsync(Stream inputStream, string contentType, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
        }

        private sealed class NoOpEmailSender : IAppEmailSender {
            public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink) => Task.CompletedTask;
            public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink) => Task.CompletedTask;
            public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode) => Task.CompletedTask;
            public Task SendAlreadyRegisteredNoticeAsync(string email, string loginLink, string forgotPasswordLink) => Task.CompletedTask;
            public Task SendEmailChangeConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink) => Task.CompletedTask;
            public Task SendBackupReadyAsync(ApplicationUser user, string backupPageUrl, DateTime expiresAt, bool isTruncated = false) => Task.CompletedTask;
        }

        private sealed class StubUserManager : UserManager<ApplicationUser> {
            private readonly ApplicationUser _user;
            public StubUserManager(ApplicationUser user)
                : base(new StubUserStore(), null!, null!, null!, null!, null!, null!, null!, NullLogger<UserManager<ApplicationUser>>.Instance) {
                _user = user;
            }
            public override Task<ApplicationUser?> GetUserAsync(ClaimsPrincipal principal) => Task.FromResult<ApplicationUser?>(_user);
            public override string? GetUserId(ClaimsPrincipal principal) => principal.FindFirstValue(ClaimTypes.NameIdentifier);
            public override Task<IdentityResult> UpdateAsync(ApplicationUser user) => Task.FromResult(IdentityResult.Success);
        }

        private sealed class StubUserStore : IUserStore<ApplicationUser> {
            public void Dispose() { }
            public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(user.Id);
            public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(user.UserName);
            public Task SetUserNameAsync(ApplicationUser user, string? userName, CancellationToken cancellationToken) => Task.CompletedTask;
            public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(user.NormalizedUserName);
            public Task SetNormalizedUserNameAsync(ApplicationUser user, string? normalizedName, CancellationToken cancellationToken) => Task.CompletedTask;
            public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);
            public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);
            public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);
            public Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken cancellationToken) => Task.FromResult<ApplicationUser?>(null);
            public Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) => Task.FromResult<ApplicationUser?>(null);
        }

        private sealed class StubSignInManager : SignInManager<ApplicationUser> {
            public StubSignInManager(UserManager<ApplicationUser> userManager, HttpContext httpContext)
                : base(
                    userManager,
                    new HttpContextAccessor { HttpContext = httpContext },
                    new StubClaimsPrincipalFactory(),
                    Microsoft.Extensions.Options.Options.Create(new IdentityOptions()),
                    NullLogger<SignInManager<ApplicationUser>>.Instance,
                    new AuthenticationSchemeProvider(Microsoft.Extensions.Options.Options.Create(new AuthenticationOptions())),
                    new DefaultUserConfirmation<ApplicationUser>()) { }

            public override Task SignOutAsync() => Task.CompletedTask;
        }

        private sealed class StubClaimsPrincipalFactory : IUserClaimsPrincipalFactory<ApplicationUser> {
            public Task<ClaimsPrincipal> CreateAsync(ApplicationUser user) =>
                Task.FromResult(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id)], "Test")));
        }
    }
}
