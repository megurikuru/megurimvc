using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Meguri.Data;
using Meguri.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meguri.Services {
    public class BackupWorkerService : BackgroundService {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IOptions<BackupConf> _options;
        private readonly IConfiguration _configuration;
        private readonly ILogger<BackupWorkerService> _logger;

        public BackupWorkerService(
            IServiceScopeFactory scopeFactory,
            IOptions<BackupConf> options,
            IConfiguration configuration,
            ILogger<BackupWorkerService> logger) {
            _scopeFactory = scopeFactory;
            _options = options;
            _configuration = configuration;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
            var conf = _options.Value;
            if (!conf.Enabled) {
                _logger.LogInformation("Backup worker is disabled by configuration.");
                return;
            }

            try {
                await RecoverStaleJobsAsync(stoppingToken);
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                _logger.LogError(ex, "Failed to recover stale backup jobs on startup.");
            }

            var interval = TimeSpan.FromSeconds(Math.Max(5, conf.PollIntervalSeconds));
            while (!stoppingToken.IsCancellationRequested) {
                try {
                    await RunSingleCycleAsync(stoppingToken);
                } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                    break;
                } catch (Exception ex) {
                    _logger.LogError(ex, "Unexpected error in backup worker cycle.");
                }

                try {
                    await Task.Delay(interval, stoppingToken);
                } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                    break;
                }
            }
        }

        public async Task RunSingleCycleAsync(CancellationToken cancellationToken) {
            await CleanupExpiredBackupsAsync(cancellationToken);
            await ProcessNextPendingJobAsync(cancellationToken);
        }

        public async Task RecoverStaleJobsAsync(CancellationToken cancellationToken) {
            var conf = _options.Value;
            var staleThreshold = DateTime.UtcNow.AddMinutes(-Math.Max(1, conf.JobTimeoutMinutes));
            var maxRetries = Math.Max(0, conf.MaxRetryCount);

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var staleJobs = await db.BackupRequests
                .Where(b => b.Status == BackupRequestStatus.Processing
                    && (b.StartedAt == null || b.StartedAt <= staleThreshold))
                .ToListAsync(cancellationToken);

            if (staleJobs.Count == 0) {
                return;
            }

            foreach (var job in staleJobs) {
                if (job.AttemptCount > maxRetries) {
                    job.Status = BackupRequestStatus.Failed;
                    job.ErrorMessage = "Backup_Error_TimedOut";
                } else {
                    job.Status = BackupRequestStatus.Pending;
                    job.StartedAt = null;
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Recovered {Count} stale backup job(s).", staleJobs.Count);
        }

        public async Task<int> CleanupExpiredBackupsAsync(CancellationToken cancellationToken) {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var r2 = scope.ServiceProvider.GetRequiredService<IR2StorageService>();
            var now = DateTime.UtcNow;

            var expiredJobs = await db.BackupRequests
                .Where(b => b.Status == BackupRequestStatus.Completed && b.ExpiresAt != null && b.ExpiresAt <= now)
                .OrderBy(b => b.ExpiresAt)
                .Take(20)
                .ToListAsync(cancellationToken);

            if (expiredJobs.Count == 0) {
                return 0;
            }

            foreach (var job in expiredJobs) {
                if (!string.IsNullOrWhiteSpace(job.ArchiveStorageKey)) {
                    try {
                        await r2.DeleteFileAsync(job.ArchiveStorageKey, cancellationToken);
                    } catch (Exception ex) {
                        _logger.LogWarning(ex, "Failed to delete expired backup archive '{Key}' for job {JobId}.", job.ArchiveStorageKey, job.Id);
                    }
                }

                job.Status = BackupRequestStatus.Expired;
                job.ArchiveStorageKey = null;
            }

            await db.SaveChangesAsync(cancellationToken);
            return expiredJobs.Count;
        }

        public async Task<bool> ProcessNextPendingJobAsync(CancellationToken cancellationToken) {
            var conf = _options.Value;
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var r2 = scope.ServiceProvider.GetRequiredService<IR2StorageService>();
            var builder = scope.ServiceProvider.GetRequiredService<IBackupArchiveBuilder>();
            var emailSender = scope.ServiceProvider.GetRequiredService<IAppEmailSender>();

            var job = await db.BackupRequests
                .Where(b => b.Status == BackupRequestStatus.Pending)
                .OrderBy(b => b.RequestedAt)
                .FirstOrDefaultAsync(cancellationToken);

            if (job == null) {
                return false;
            }

            job.Status = BackupRequestStatus.Processing;
            job.StartedAt = DateTime.UtcNow;
            job.AttemptCount++;
            job.ErrorMessage = null;
            await db.SaveChangesAsync(cancellationToken);

            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == job.UserId, cancellationToken);
            if (user == null || user.IsWithdrawn) {
                job.Status = BackupRequestStatus.Cancelled;
                job.ArchiveStorageKey = null;
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }

            var tempRoot = string.IsNullOrWhiteSpace(conf.TempDirectory) ? Path.GetTempPath() : conf.TempDirectory!;
            Directory.CreateDirectory(tempRoot);
            var tempZipPath = Path.Combine(tempRoot, $"meguri-backup-{job.Id:N}.zip");
            var storageKey = $"backups/{job.UserId}/{job.Id:N}.zip";
            var maxArchiveSize = conf.MaxArchiveSizeBytes > 0
                ? conf.MaxArchiveSizeBytes
                : BackupConf.DefaultMaxArchiveSizeBytes;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(Math.Max(1, conf.JobTimeoutMinutes)));

            var uploaded = false;
            try {
                var result = await builder.BuildArchiveAsync(job.UserId, tempZipPath, maxArchiveSize, timeoutCts.Token);

                // 生成完了後にキャンセル（退会等）されていないか再確認
                var currentStatus = await db.BackupRequests
                    .AsNoTracking()
                    .Where(b => b.Id == job.Id)
                    .Select(b => b.Status)
                    .FirstOrDefaultAsync(cancellationToken);
                var stillActive = await db.Users
                    .AsNoTracking()
                    .AnyAsync(u => u.Id == job.UserId && !u.IsWithdrawn, cancellationToken);

                if (currentStatus == BackupRequestStatus.Cancelled || !stillActive) {
                    job.Status = BackupRequestStatus.Cancelled;
                    job.ArchiveStorageKey = null;
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                }

                await using (var uploadStream = new FileStream(tempZipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true)) {
                    await r2.UploadFileAsync(uploadStream, storageKey, "application/zip", timeoutCts.Token);
                }
                uploaded = true;

                var completedAt = DateTime.UtcNow;
                var expiresAt = completedAt.AddDays(Math.Max(1, conf.RetentionDays));

                job.Status = BackupRequestStatus.Completed;
                job.CompletedAt = completedAt;
                job.ExpiresAt = expiresAt;
                job.ArchiveStorageKey = storageKey;
                job.ArchiveSizeBytes = result.ArchiveSizeBytes;
                job.PostCount = result.PostCount;
                job.CommentCount = result.CommentCount;
                job.MessageCount = result.MessageCount;
                job.ImageCount = result.ImageCount;
                job.IsTruncated = result.IsTruncated;
                job.ExcludedPostCount = result.ExcludedPostCount;
                job.ExcludedCommentCount = result.ExcludedCommentCount;
                job.ExcludedMessageCount = result.ExcludedMessageCount;
                job.ExcludedImageCount = result.ExcludedImageCount;
                job.OldestIncludedAt = result.OldestIncludedAt;
                job.ErrorMessage = null;
                await db.SaveChangesAsync(cancellationToken);

                if (!string.IsNullOrWhiteSpace(user.Email) && user.EmailConfirmed) {
                    try {
                        var backupPageUrl = BuildBackupPageUrl(conf);
                        await emailSender.SendBackupReadyAsync(user, backupPageUrl, expiresAt, result.IsTruncated);
                        job.EmailNotifiedAt = DateTime.UtcNow;
                        await db.SaveChangesAsync(cancellationToken);
                    } catch (Exception ex) {
                        _logger.LogWarning(ex, "Failed to send backup ready notification email for job {JobId}.", job.Id);
                    }
                }

                _logger.LogInformation(
                    "Backup job {JobId} completed for user {UserId} ({Size} bytes, truncated={Truncated}).",
                    job.Id, job.UserId, result.ArchiveSizeBytes, result.IsTruncated);
            } catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                if (uploaded) {
                    try {
                        await r2.DeleteFileAsync(storageKey, CancellationToken.None);
                    } catch (Exception cleanupEx) {
                        _logger.LogWarning(cleanupEx, "Failed to roll back uploaded backup archive '{Key}'.", storageKey);
                    }
                }

                _logger.LogError(ex, "Backup job {JobId} failed (attempt {Attempt}).", job.Id, job.AttemptCount);
                if (job.AttemptCount <= Math.Max(0, conf.MaxRetryCount)) {
                    job.Status = BackupRequestStatus.Pending;
                    job.StartedAt = null;
                } else {
                    job.Status = BackupRequestStatus.Failed;
                    job.ErrorMessage = ex is OperationCanceledException
                        ? "Backup_Error_TimedOut"
                        : "Backup_Error_GenerationFailed";
                }
                await db.SaveChangesAsync(CancellationToken.None);
            } finally {
                try {
                    if (File.Exists(tempZipPath)) {
                        File.Delete(tempZipPath);
                    }
                } catch (Exception ex) {
                    _logger.LogWarning(ex, "Failed to delete temporary backup file '{Path}'.", tempZipPath);
                }
            }

            return true;
        }

        private string BuildBackupPageUrl(BackupConf conf) {
            var rawBase = !string.IsNullOrWhiteSpace(conf.BaseUrl)
                ? conf.BaseUrl
                : _configuration["Site:BaseUrl"];
            var normalizedBase = SitemapGenerator.NormalizeBaseUri(
                string.IsNullOrWhiteSpace(rawBase) ? SitemapGenerator.DefaultBaseUrl : rawBase);
            return new Uri(normalizedBase, "/Manage/Backup").ToString();
        }
    }
}
