using System;
using System.Collections.Generic;
using Meguri.Models;

namespace Meguri.ViewModels.Manage {
    public class BackupViewModel {
        public bool BackupEnabled { get; set; }
        public bool IsEmailConfirmed { get; set; }
        public bool CanRequestBackup { get; set; }
        public bool HasActiveRequest { get; set; }
        public DateTime? NextAvailableAt { get; set; }
        public int CooldownDays { get; set; }
        public int RetentionDays { get; set; }
        public int MaxArchiveSizeMb { get; set; }
        public BackupRequest? LatestRequest { get; set; }
        public List<BackupRequest> RecentRequests { get; set; } = new();
        public string? StatusMessage { get; set; }
    }
}
