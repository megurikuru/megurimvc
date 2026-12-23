namespace Meguri.Services {
    public class BackupConf {
        public const long DefaultMaxArchiveSizeBytes = 100L * 1024 * 1024; // 100MB

        public bool Enabled { get; set; } = true;
        public int CooldownDays { get; set; } = 7;
        public int RetentionDays { get; set; } = 7;
        public int PresignedUrlExpiryMinutes { get; set; } = 15;
        public long MaxArchiveSizeBytes { get; set; } = DefaultMaxArchiveSizeBytes;
        public int PollIntervalSeconds { get; set; } = 15;
        public int MaxRetryCount { get; set; } = 2;
        public int JobTimeoutMinutes { get; set; } = 30;
        public string? BaseUrl { get; set; }
        public string? TempDirectory { get; set; }
    }
}
