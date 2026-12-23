using System;
using System.Threading;
using System.Threading.Tasks;

namespace Meguri.Services {
    public sealed class BackupBuildResult {
        public long ArchiveSizeBytes { get; init; }
        public int PostCount { get; init; }
        public int CommentCount { get; init; }
        public int MessageCount { get; init; }
        public int ImageCount { get; init; }
        public bool IsTruncated { get; init; }
        public int ExcludedPostCount { get; init; }
        public int ExcludedCommentCount { get; init; }
        public int ExcludedMessageCount { get; init; }
        public int ExcludedImageCount { get; init; }
        public int MissingImageCount { get; init; }
        public DateTime? OldestIncludedAt { get; init; }
    }

    public interface IBackupArchiveBuilder {
        Task<BackupBuildResult> BuildArchiveAsync(
            string userId,
            string outputZipPath,
            long maxArchiveSizeBytes,
            CancellationToken cancellationToken = default);
    }
}
