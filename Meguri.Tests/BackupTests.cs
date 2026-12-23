using System.IO.Compression;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Meguri.Controllers;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Meguri.ViewModels.Manage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meguri.Tests {
    public class BackupTests {
        [Fact]
        public async Task BuildArchive_IncludesJoinedConversationAndExcludesPrivateData() {
            await using var db = CreateDatabase();
            var r2 = new FakeR2StorageService();

            var self = CreateUser("self", "SelfUser", "self@example.com", "SECRET_HASH");
            var other = CreateUser("other", "OtherUser", "other@example.com", "OTHER_HASH", new DateOnly(1985, 5, 20));
            var stranger = CreateUser("stranger", "StrangerUser", "stranger@example.com", "STRANGER_HASH");
            db.Users.AddRange(self, other, stranger);

            var fandom = new Fandom { Id = 1, Name = "創作" };
            db.Fandoms.Add(fandom);
            db.FandomUsers.Add(new FandomUser { FandomId = 1, UserId = self.Id });

            var selfImgData = MakePseudoWebp(1024, 0x11);
            var otherConvImgData = MakePseudoWebp(2048, 0x22);
            var strangerImgData = MakePseudoWebp(1024, 0x33);

            var selfImg = CreateImage(1, self.Id, "self/1.webp", selfImgData.Length, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
            var otherConvImg = CreateImage(2, other.Id, "other/2.webp", otherConvImgData.Length, new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc));
            var strangerImg = CreateImage(3, stranger.Id, "stranger/3.webp", strangerImgData.Length, new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc));
            db.Images.AddRange(selfImg, otherConvImg, strangerImg);

            r2.Files[selfImg.StorageKey] = selfImgData;
            r2.Files[otherConvImg.StorageKey] = otherConvImgData;
            r2.Files[strangerImg.StorageKey] = strangerImgData;

            var post = new Post {
                Id = 10,
                UserId = self.Id,
                FandomId = 1,
                Subject = "Hello Post",
                Body = "See ![pic](/Image/File/1) and unauthorized ![nope](/Image/File/3)",
                UseMarkdown = true,
                IsPublic = true,
                CreatedAt = new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc),
                UpdatedAt = new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc)
            };
            post.PostImages.Add(new PostImage { PostId = 10, ImageId = 1, DisplayOrder = 0 });
            db.Posts.Add(post);

            var joinedConv = new Conversation {
                Id = 100,
                Title = "DM with Other",
                CreatedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
                UpdatedAt = new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc)
            };
            joinedConv.Members.Add(new ConversationMember { ConversationId = 100, UserId = self.Id });
            joinedConv.Members.Add(new ConversationMember { ConversationId = 100, UserId = other.Id });
            var selfMsg = new Message {
                Id = 201,
                ConversationId = 100,
                SenderId = self.Id,
                Subject = "Hi",
                Body = "Self DM body",
                UseMarkdown = true,
                CreatedAt = new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc),
                UpdatedAt = new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc)
            };
            selfMsg.MessageImages.Add(new MessageImage { MessageId = 201, ImageId = 1, DisplayOrder = 0 });
            var otherMsg = new Message {
                Id = 202,
                ConversationId = 100,
                SenderId = other.Id,
                Subject = "Re: Hi",
                Body = "Other reply with ![img](/Image/File/2)",
                UseMarkdown = true,
                CreatedAt = new DateTime(2026, 12, 6, 1, 0, 0, DateTimeKind.Utc),
                UpdatedAt = new DateTime(2026, 12, 6, 1, 0, 0, DateTimeKind.Utc)
            };
            otherMsg.MessageImages.Add(new MessageImage { MessageId = 202, ImageId = 2, DisplayOrder = 0 });
            var deletedMsg = new Message {
                Id = 203,
                ConversationId = 100,
                SenderId = other.Id,
                Subject = "DELETED_SUBJECT_SECRET",
                Body = "DELETED_BODY_SECRET",
                IsDeleted = true,
                CreatedAt = new DateTime(2026, 12, 6, 2, 0, 0, DateTimeKind.Utc),
                UpdatedAt = new DateTime(2026, 12, 6, 2, 0, 0, DateTimeKind.Utc)
            };
            joinedConv.Messages.Add(selfMsg);
            joinedConv.Messages.Add(otherMsg);
            joinedConv.Messages.Add(deletedMsg);

            var unjoinedConv = new Conversation {
                Id = 101,
                Title = "Secret Conv",
                CreatedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
                UpdatedAt = new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc)
            };
            unjoinedConv.Members.Add(new ConversationMember { ConversationId = 101, UserId = other.Id });
            unjoinedConv.Members.Add(new ConversationMember { ConversationId = 101, UserId = stranger.Id });
            var secretMsg = new Message {
                Id = 204,
                ConversationId = 101,
                SenderId = stranger.Id,
                Subject = "UNJOINED_SUBJECT",
                Body = "UNJOINED_SECRET_BODY",
                CreatedAt = new DateTime(2026, 12, 6, 3, 0, 0, DateTimeKind.Utc),
                UpdatedAt = new DateTime(2026, 12, 6, 3, 0, 0, DateTimeKind.Utc)
            };
            secretMsg.MessageImages.Add(new MessageImage { MessageId = 204, ImageId = 3, DisplayOrder = 0 });
            unjoinedConv.Messages.Add(secretMsg);

            db.Conversations.AddRange(joinedConv, unjoinedConv);
            await db.SaveChangesAsync();

            var zipPath = Path.Combine(Path.GetTempPath(), $"meguri-test-{Guid.NewGuid():N}.zip");
            try {
                var builder = new BackupArchiveBuilder(db, r2, NullLogger<BackupArchiveBuilder>.Instance);
                var result = await builder.BuildArchiveAsync(self.Id, zipPath, BackupConf.DefaultMaxArchiveSizeBytes);

                Assert.Equal(1, result.PostCount);
                Assert.Equal(3, result.MessageCount);
                Assert.Equal(2, result.ImageCount); // selfImg(1) + otherConvImg(2), duplicated selfImg counted once
                Assert.False(result.IsTruncated);

                using var zip = ZipFile.OpenRead(zipPath);

                // 画像は無圧縮（Store: 圧縮前と圧縮後のサイズが同じ）
                var img1Entry = zip.GetEntry("images/1.webp");
                var img2Entry = zip.GetEntry("images/2.webp");
                Assert.NotNull(img1Entry);
                Assert.NotNull(img2Entry);
                Assert.Null(zip.GetEntry("images/3.webp"));
                Assert.Equal(img1Entry!.Length, img1Entry.CompressedLength);
                Assert.Equal(img2Entry!.Length, img2Entry.CompressedLength);
                Assert.Equal(1, zip.Entries.Count(e => e.FullName == "images/1.webp"));

                // プロフィールに機密項目が含まれない
                var profileJson = ReadEntryText(zip, "profile/profile.json");
                Assert.DoesNotContain("SECRET_HASH", profileJson);
                Assert.DoesNotContain("passwordHash", profileJson, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("securityStamp", profileJson, StringComparison.OrdinalIgnoreCase);

                // 投稿 Markdown の画像リンク相対パス変換（無関係な他人画像は変換されない）
                var postMdPath = zip.Entries.Single(e => e.FullName.StartsWith("posts/") && e.FullName.EndsWith("_10.md")).FullName;
                var postMd = ReadEntryText(zip, postMdPath);
                Assert.Contains("../images/1.webp", postMd);
                Assert.Contains("/Image/File/3", postMd);

                // 会話ログ: 参加会話の相手返信は含み、未参加会話・論理削除本文・相手個人情報は含まない
                var convJson = ReadEntryText(zip, "messages/conversations.json");
                Assert.Contains("Self DM body", convJson);
                Assert.Contains("Other reply", convJson);
                Assert.Contains("OtherUser", convJson);
                Assert.DoesNotContain("UNJOINED_SECRET_BODY", convJson);
                Assert.DoesNotContain("DELETED_BODY_SECRET", convJson);
                Assert.DoesNotContain("DELETED_SUBJECT_SECRET", convJson);
                Assert.DoesNotContain("other@example.com", convJson);
                Assert.DoesNotContain("1985-05-20", convJson);
                Assert.DoesNotContain("OTHER_HASH", convJson);

                var convMd = ReadEntryText(zip, "messages/conversations/100.md");
                Assert.Contains("../../images/2.webp", convMd);
                Assert.Null(zip.GetEntry("messages/conversations/101.md"));
            } finally {
                if (File.Exists(zipPath)) File.Delete(zipPath);
            }
        }

        [Fact]
        public async Task BuildArchive_EnforcesSizeLimit_PrioritizesNewerItemsAndExcludesOlder() {
            await using var db = CreateDatabase();
            var r2 = new FakeR2StorageService();

            var user = CreateUser("u1", "Alice", "alice@example.com", "HASH");
            db.Users.Add(user);
            db.Fandoms.Add(new Fandom { Id = 1, Name = "創作" });

            var oldImgData = MakePseudoWebp(20 * 1024, 0x01);
            var midImgData = MakePseudoWebp(20 * 1024, 0x02);
            var newImgData = MakePseudoWebp(20 * 1024, 0x03);

            db.Images.AddRange(
                CreateImage(1, user.Id, "u1/1.webp", oldImgData.Length, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                CreateImage(2, user.Id, "u1/2.webp", midImgData.Length, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc)),
                CreateImage(3, user.Id, "u1/3.webp", newImgData.Length, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

            r2.Files["u1/1.webp"] = oldImgData;
            r2.Files["u1/2.webp"] = midImgData;
            r2.Files["u1/3.webp"] = newImgData;

            var oldPost = new Post { Id = 30, UserId = user.Id, FandomId = 1, Subject = "Old Post", Body = "old" };
            oldPost.PostImages.Add(new PostImage { PostId = 30, ImageId = 1 });
            db.Posts.Add(oldPost);
            await db.SaveChangesAsync();
            await Task.Delay(25);

            var midPost = new Post { Id = 20, UserId = user.Id, FandomId = 1, Subject = "Mid Post", Body = "mid" };
            midPost.PostImages.Add(new PostImage { PostId = 20, ImageId = 2 });
            db.Posts.Add(midPost);
            await db.SaveChangesAsync();
            await Task.Delay(25);

            var newPost = new Post { Id = 10, UserId = user.Id, FandomId = 1, Subject = "New Post", Body = "new" };
            newPost.PostImages.Add(new PostImage { PostId = 10, ImageId = 3 });
            db.Posts.Add(newPost);
            await db.SaveChangesAsync();

            const long limitBytes = 60 * 1024; // 60KB: 最新2件(約40KB+テキスト+予約)または最新1件のみ収まる
            var zipPath = Path.Combine(Path.GetTempPath(), $"meguri-limit-{Guid.NewGuid():N}.zip");
            try {
                var builder = new BackupArchiveBuilder(db, r2, NullLogger<BackupArchiveBuilder>.Instance);
                var result = await builder.BuildArchiveAsync(user.Id, zipPath, limitBytes);

                Assert.True(result.IsTruncated);
                Assert.True(result.ArchiveSizeBytes <= limitBytes, $"Archive size {result.ArchiveSizeBytes} exceeded {limitBytes}");
                Assert.True(result.PostCount >= 1);
                Assert.True(result.ExcludedPostCount >= 1);

                using var zip = ZipFile.OpenRead(zipPath);
                var postsJson = ReadEntryText(zip, "posts/posts.json");
                Assert.Contains("New Post", postsJson);
                Assert.DoesNotContain("Old Post", postsJson);
                Assert.NotNull(zip.GetEntry("images/3.webp"));
                Assert.Null(zip.GetEntry("images/1.webp"));

                var readme = ReadEntryText(zip, "README.txt");
                Assert.Contains("Archive Size Limit Reached", readme);
            } finally {
                if (File.Exists(zipPath)) File.Delete(zipPath);
            }
        }

        [Fact]
        public async Task BuildArchive_SkipsMissingR2ImageWithoutFailing() {
            await using var db = CreateDatabase();
            var r2 = new FakeR2StorageService();
            var user = CreateUser("u2", "Bob", "bob@example.com", "HASH");
            db.Users.Add(user);
            db.Images.Add(CreateImage(50, user.Id, "u2/missing.webp", 5000, DateTime.UtcNow));
            await db.SaveChangesAsync();

            var zipPath = Path.Combine(Path.GetTempPath(), $"meguri-miss-{Guid.NewGuid():N}.zip");
            try {
                var builder = new BackupArchiveBuilder(db, r2, NullLogger<BackupArchiveBuilder>.Instance);
                var result = await builder.BuildArchiveAsync(user.Id, zipPath, BackupConf.DefaultMaxArchiveSizeBytes);

                Assert.Equal(0, result.ImageCount);
                Assert.Equal(1, result.MissingImageCount);

                using var zip = ZipFile.OpenRead(zipPath);
                var imagesJson = ReadEntryText(zip, "images/images.json");
                Assert.Contains("\"missingFromStorage\": true", imagesJson);
            } finally {
                if (File.Exists(zipPath)) File.Delete(zipPath);
            }
        }

        [Fact]
        public async Task Worker_ProcessesPendingJobAndCleansExpiredBackup() {
            var dbName = Guid.NewGuid().ToString();
            var r2 = new FakeR2StorageService();
            var emailSender = new FakeEmailSender();
            var services = new ServiceCollection();
            services.AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(dbName));
            services.AddSingleton<IR2StorageService>(r2);
            services.AddSingleton<IAppEmailSender>(emailSender);
            services.AddScoped<IBackupArchiveBuilder, BackupArchiveBuilder>();
            services.AddLogging();
            var sp = services.BuildServiceProvider();

            using (var scope = sp.CreateScope()) {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var user = CreateUser("u3", "Carol", "carol@example.com", "HASH");
                user.EmailConfirmed = true;
                db.Users.Add(user);
                db.BackupRequests.Add(new BackupRequest {
                    Id = Guid.NewGuid(),
                    UserId = user.Id,
                    Status = BackupRequestStatus.Pending,
                    RequestedAt = DateTime.UtcNow
                });
                var expired = new BackupRequest {
                    Id = Guid.NewGuid(),
                    UserId = user.Id,
                    Status = BackupRequestStatus.Completed,
                    RequestedAt = DateTime.UtcNow.AddDays(-10),
                    CompletedAt = DateTime.UtcNow.AddDays(-10),
                    ExpiresAt = DateTime.UtcNow.AddDays(-1),
                    ArchiveStorageKey = "backups/u3/old.zip"
                };
                r2.Files["backups/u3/old.zip"] = new byte[] { 1, 2, 3 };
                db.BackupRequests.Add(expired);
                await db.SaveChangesAsync();
            }

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> {
                    ["Site:BaseUrl"] = "https://meguri.fans"
                })
                .Build();
            var options = Options.Create(new BackupConf {
                Enabled = true,
                RetentionDays = 7,
                MaxArchiveSizeBytes = BackupConf.DefaultMaxArchiveSizeBytes
            });

            var worker = new BackupWorkerService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                options,
                config,
                NullLogger<BackupWorkerService>.Instance);

            await worker.RunSingleCycleAsync(CancellationToken.None);

            Assert.DoesNotContain("backups/u3/old.zip", r2.Files.Keys);
            Assert.Single(emailSender.SentBackups);
            Assert.Equal("https://meguri.fans/Manage/Backup", emailSender.SentBackups[0].PageUrl);

            using (var scope = sp.CreateScope()) {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var jobs = await db.BackupRequests.ToListAsync();
                var expiredJob = jobs.Single(j => j.RequestedAt < DateTime.UtcNow.AddDays(-5));
                var newJob = jobs.Single(j => j.RequestedAt >= DateTime.UtcNow.AddDays(-5));

                Assert.Equal(BackupRequestStatus.Expired, expiredJob.Status);
                Assert.Null(expiredJob.ArchiveStorageKey);
                Assert.Equal(BackupRequestStatus.Completed, newJob.Status);
                Assert.NotNull(newJob.ArchiveStorageKey);
                Assert.True(r2.Files.ContainsKey(newJob.ArchiveStorageKey!));
                Assert.NotNull(newJob.EmailNotifiedAt);
            }
        }

        [Fact]
        public async Task ManageController_EnforcesCooldownAndDownloadAuthorization() {
            await using var db = CreateDatabase();
            var r2 = new FakeR2StorageService();
            var user = CreateUser("owner", "Owner", "owner@example.com", "HASH");
            user.EmailConfirmed = true;
            var other = CreateUser("other", "Other", "other@example.com", "HASH");
            other.EmailConfirmed = true;
            db.Users.AddRange(user, other);

            var validBackup = new BackupRequest {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                Status = BackupRequestStatus.Completed,
                RequestedAt = DateTime.UtcNow.AddDays(-2),
                CompletedAt = DateTime.UtcNow.AddDays(-2),
                ExpiresAt = DateTime.UtcNow.AddDays(5),
                ArchiveStorageKey = "backups/owner/valid.zip"
            };
            var expiredBackup = new BackupRequest {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                Status = BackupRequestStatus.Completed,
                RequestedAt = DateTime.UtcNow.AddDays(-10),
                CompletedAt = DateTime.UtcNow.AddDays(-10),
                ExpiresAt = DateTime.UtcNow.AddDays(-1),
                ArchiveStorageKey = "backups/owner/expired.zip"
            };
            var otherBackup = new BackupRequest {
                Id = Guid.NewGuid(),
                UserId = other.Id,
                Status = BackupRequestStatus.Completed,
                RequestedAt = DateTime.UtcNow.AddDays(-1),
                CompletedAt = DateTime.UtcNow.AddDays(-1),
                ExpiresAt = DateTime.UtcNow.AddDays(6),
                ArchiveStorageKey = "backups/other/secret.zip"
            };
            db.BackupRequests.AddRange(validBackup, expiredBackup, otherBackup);
            await db.SaveChangesAsync();

            var controller = CreateManageController(db, r2, user);

            // クールダウン期間中なので新規リクエストは登録されない
            await controller.RequestBackup();
            Assert.Equal(2, await db.BackupRequests.CountAsync(b => b.UserId == user.Id));

            // 他人のバックアップIDは NotFound
            Assert.IsType<NotFoundResult>(await controller.DownloadBackup(otherBackup.Id));

            // 期限切れはリダイレクト拒否
            var expiredResult = Assert.IsType<RedirectToActionResult>(await controller.DownloadBackup(expiredBackup.Id));
            Assert.Equal(nameof(ManageController.Backup), expiredResult.ActionName);

            // 有効な本人バックアップは署名付き URL へリダイレクト
            var okResult = Assert.IsType<RedirectResult>(await controller.DownloadBackup(validBackup.Id));
            Assert.StartsWith("https://r2.test/", okResult.Url);
            Assert.Contains("backups/owner/valid.zip", okResult.Url);
        }

        [Fact]
        public async Task ManageController_Withdraw_CancelsBackupsAndDeletesBackupPrefix() {
            await using var db = CreateDatabase();
            var r2 = new FakeR2StorageService();
            var user = CreateUser("w1", "WillLeave", "w1@example.com", "HASH");
            db.Users.Add(user);
            db.BackupRequests.Add(new BackupRequest {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                Status = BackupRequestStatus.Completed,
                RequestedAt = DateTime.UtcNow.AddDays(-1),
                ExpiresAt = DateTime.UtcNow.AddDays(6),
                ArchiveStorageKey = "backups/w1/a.zip"
            });
            r2.Files["backups/w1/a.zip"] = new byte[] { 1, 2, 3 };
            r2.Files["w1/img.webp"] = new byte[] { 4, 5, 6 };
            await db.SaveChangesAsync();

            var controller = CreateManageController(db, r2, user);
            await controller.Withdraw(new WithdrawViewModel { HasPassword = false });

            var backup = await db.BackupRequests.SingleAsync();
            Assert.Equal(BackupRequestStatus.Cancelled, backup.Status);
            Assert.Null(backup.ArchiveStorageKey);
            Assert.Contains("w1/", r2.DeletedPrefixes);
            Assert.Contains("backups/w1/", r2.DeletedPrefixes);
        }

        private static ManageController CreateManageController(ApplicationDbContext db, FakeR2StorageService r2, ApplicationUser currentUser) {
            var userManager = new FakeUserManager(currentUser);
            var httpContext = new DefaultHttpContext();
            httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
                new Claim(ClaimTypes.NameIdentifier, currentUser.Id)
            }, "Test"));
            var signInManager = new FakeSignInManager(userManager, httpContext);

            var controller = new ManageController(
                userManager,
                signInManager,
                new FakeEmailSender(),
                NullLogger<ManageController>.Instance,
                UrlEncoder.Default,
                new PassThroughLocalizer(),
                db,
                r2,
                new StubImageProcessingService(),
                Options.Create(new BackupConf { CooldownDays = 7, RetentionDays = 7, PresignedUrlExpiryMinutes = 15 }));

            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
            controller.TempData = new TempDataDictionary(httpContext, new FakeTempDataProvider());
            return controller;
        }

        private static ApplicationDbContext CreateDatabase() =>
            new(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options);

        private static ApplicationUser CreateUser(string id, string userName, string email, string hash, DateOnly? dob = null) =>
            new() {
                Id = id,
                UserName = userName,
                NormalizedUserName = userName.ToUpperInvariant(),
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                PasswordHash = hash,
                DateOfBirth = dob ?? new DateOnly(1990, 1, 1)
            };

        private static Image CreateImage(long id, string userId, string storageKey, long size, DateTime createdAt) =>
            new() {
                Id = id,
                UserId = userId,
                Name = $"{id}.webp",
                StorageKey = storageKey,
                ContentType = "image/webp",
                FileSize = size,
                CreatedAt = createdAt,
                UpdatedAt = createdAt
            };

        private static byte[] MakePseudoWebp(int size, byte seed) {
            var data = new byte[size];
            var rng = new Random(seed);
            rng.NextBytes(data);
            return data;
        }

        private static string ReadEntryText(ZipArchive zip, string path) {
            var entry = zip.GetEntry(path);
            Assert.NotNull(entry);
            using var reader = new StreamReader(entry!.Open(), Encoding.UTF8);
            return reader.ReadToEnd();
        }

        private sealed class FakeR2StorageService : IR2StorageService {
            public Dictionary<string, byte[]> Files { get; } = new();
            public List<string> DeletedPrefixes { get; } = new();

            public async Task<string> UploadFileAsync(Stream stream, string key, string contentType = "image/webp", CancellationToken cancellationToken = default) {
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms, cancellationToken);
                Files[key] = ms.ToArray();
                return key;
            }

            public Task<(Stream Stream, string ContentType)?> GetFileAsync(string key, CancellationToken cancellationToken = default) {
                if (!Files.TryGetValue(key, out var data)) return Task.FromResult<(Stream, string)?>(null);
                return Task.FromResult<(Stream, string)?>((new MemoryStream(data), "image/webp"));
            }

            public async Task<(bool Found, long BytesWritten, bool ExceededLimit)> CopyFileToStreamAsync(string key, Stream destination, long? maxBytes = null, CancellationToken cancellationToken = default) {
                if (!Files.TryGetValue(key, out var data)) return (false, 0, false);
                if (maxBytes.HasValue && data.Length > maxBytes.Value) return (true, 0, true);
                await destination.WriteAsync(data, cancellationToken);
                return (true, data.Length, false);
            }

            public Task<string> GetPreSignedDownloadUrlAsync(string key, TimeSpan expiry, string? downloadFileName = null, CancellationToken cancellationToken = default) =>
                Task.FromResult($"https://r2.test/{key}?exp={(int)expiry.TotalMinutes}&fn={downloadFileName}");

            public Task<bool> DeleteFileAsync(string key, CancellationToken cancellationToken = default) =>
                Task.FromResult(Files.Remove(key));

            public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default) {
                DeletedPrefixes.Add(prefix);
                foreach (var k in Files.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList()) {
                    Files.Remove(k);
                }
                return Task.CompletedTask;
            }
        }

        private sealed class FakeEmailSender : IAppEmailSender {
            public List<(string Email, string PageUrl, bool IsTruncated)> SentBackups { get; } = new();

            public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink) => Task.CompletedTask;
            public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink) => Task.CompletedTask;
            public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode) => Task.CompletedTask;
            public Task SendAlreadyRegisteredNoticeAsync(string email, string loginLink, string forgotPasswordLink) => Task.CompletedTask;
            public Task SendEmailChangeConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink) => Task.CompletedTask;
            public Task SendBackupReadyAsync(ApplicationUser user, string backupPageUrl, DateTime expiresAt, bool isTruncated = false) {
                SentBackups.Add((user.Email ?? string.Empty, backupPageUrl, isTruncated));
                return Task.CompletedTask;
            }
        }

        private sealed class FakeUserManager : UserManager<ApplicationUser> {
            private readonly ApplicationUser _user;
            public FakeUserManager(ApplicationUser user)
                : base(new StubUserStore(), null!, null!, null!, null!, null!, null!, null!, NullLogger<UserManager<ApplicationUser>>.Instance) {
                _user = user;
            }
            public override Task<ApplicationUser?> GetUserAsync(ClaimsPrincipal principal) => Task.FromResult<ApplicationUser?>(_user);
            public override Task<bool> HasPasswordAsync(ApplicationUser user) => Task.FromResult(false);
            public override Task<IdentityResult> UpdateAsync(ApplicationUser user) => Task.FromResult(IdentityResult.Success);
            public override Task<IList<UserLoginInfo>> GetLoginsAsync(ApplicationUser user) => Task.FromResult<IList<UserLoginInfo>>(new List<UserLoginInfo>());
            public override Task<IList<Claim>> GetClaimsAsync(ApplicationUser user) => Task.FromResult<IList<Claim>>(new List<Claim>());
            public override Task<IList<string>> GetRolesAsync(ApplicationUser user) => Task.FromResult<IList<string>>(new List<string>());
            public override Task<IdentityResult> RemoveAuthenticationTokenAsync(ApplicationUser user, string loginProvider, string tokenName) => Task.FromResult(IdentityResult.Success);
            public override Task<IdentityResult> UpdateSecurityStampAsync(ApplicationUser user) => Task.FromResult(IdentityResult.Success);
        }

        private sealed class FakeSignInManager : SignInManager<ApplicationUser> {
            public FakeSignInManager(UserManager<ApplicationUser> userManager, HttpContext httpContext)
                : base(userManager, new HttpContextAccessor { HttpContext = httpContext }, new StubClaimsFactory(), null!, NullLogger<SignInManager<ApplicationUser>>.Instance, null!, null!) {
            }
            public override Task SignOutAsync() => Task.CompletedTask;
        }

        private sealed class StubClaimsFactory : IUserClaimsPrincipalFactory<ApplicationUser> {
            public Task<ClaimsPrincipal> CreateAsync(ApplicationUser user) => Task.FromResult(new ClaimsPrincipal());
        }

        private sealed class StubUserStore : IUserStore<ApplicationUser> {
            public void Dispose() { }
            public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);
            public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);
            public Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken cancellationToken) => Task.FromResult<ApplicationUser?>(null);
            public Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) => Task.FromResult<ApplicationUser?>(null);
            public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(user.NormalizedUserName);
            public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(user.Id);
            public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(user.UserName);
            public Task SetNormalizedUserNameAsync(ApplicationUser user, string? normalizedName, CancellationToken cancellationToken) => Task.CompletedTask;
            public Task SetUserNameAsync(ApplicationUser user, string? userName, CancellationToken cancellationToken) => Task.CompletedTask;
            public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);
        }

        private sealed class StubImageProcessingService : IImageProcessingService {
            public Task<ProcessedImageResult> ProcessAndOptimizeImageAsync(IFormFile file, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task<ProcessedImageResult> ProcessAndOptimizeImageAsync(Stream inputStream, string fileName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        }

        private sealed class PassThroughLocalizer : IStringLocalizer<SharedResource> {
            public LocalizedString this[string name] => new(name, name);
            public LocalizedString this[string name, params object[] arguments] => new(name, name);
            public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => Enumerable.Empty<LocalizedString>();
        }

        private sealed class FakeTempDataProvider : ITempDataProvider {
            public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
            public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
        }
    }
}
