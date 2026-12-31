using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meguri.Services {
    public sealed record AuditLogRecord(
        string TimestampUtc,
        int EventId,
        string EventName,
        string Level,
        string Action,
        string? UserId,
        string? TargetType,
        string? TargetId,
        string? Detail,
        string? RemoteIp,
        int? RemotePort,
        string? Path,
        string? TraceId);

    public sealed class AuditLogger : IAuditLogger, IDisposable {
        private const int MaxRateLimitStates = 4096;
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private static readonly JsonSerializerOptions JsonOptions = new() {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false
        };

        private readonly ILogger _auditCategoryLogger;
        private readonly ILogger<AuditLogger> _systemLogger;
        private readonly AuditLogConf _conf;
        private readonly TimeProvider _timeProvider;
        private readonly object _fileLock = new();
        private readonly ConcurrentDictionary<(string Policy, string Ip), RateLimitThrottleEntry> _rateLimitThrottle = new();

        private DateTime _currentFileDateUtc = DateTime.MinValue;
        private StreamWriter? _currentWriter;
        private DateTimeOffset _lastFileErrorLoggedAt = DateTimeOffset.MinValue;
        private bool _disposed;

        public AuditLogger(
            ILoggerFactory loggerFactory,
            IOptions<AuditLogConf>? options = null,
            TimeProvider? timeProvider = null) {
            ArgumentNullException.ThrowIfNull(loggerFactory);
            _auditCategoryLogger = loggerFactory.CreateLogger(AuditEvents.CategoryName);
            _systemLogger = loggerFactory.CreateLogger<AuditLogger>();
            _conf = options?.Value ?? new AuditLogConf();
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        public void Log(
            EventId eventId,
            LogLevel level,
            string action,
            HttpContext? httpContext,
            string? userId = null,
            string? targetType = null,
            string? targetId = null,
            string? detail = null) {
            if (!_conf.Enabled) {
                return;
            }

            var endpoint = ClientConnectionMetadata.GetEndpointInfo(httpContext);
            var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;

            _auditCategoryLogger.Log(
                level,
                eventId,
                "Audit {Action} UserId={UserId} TargetType={TargetType} TargetId={TargetId} RemoteIp={RemoteIp} RemotePort={RemotePort} Path={Path} TraceId={TraceId} Detail={Detail}",
                action,
                userId,
                targetType,
                targetId,
                endpoint.RemoteIp,
                endpoint.RemotePort,
                endpoint.Path,
                endpoint.TraceId,
                detail);

            if (!string.IsNullOrWhiteSpace(_conf.Directory)) {
                var record = new AuditLogRecord(
                    TimestampUtc: nowUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                    EventId: eventId.Id,
                    EventName: eventId.Name ?? string.Empty,
                    Level: level.ToString(),
                    Action: action,
                    UserId: NullIfEmpty(userId),
                    TargetType: NullIfEmpty(targetType),
                    TargetId: NullIfEmpty(targetId),
                    Detail: NullIfEmpty(detail),
                    RemoteIp: NullIfEmpty(endpoint.RemoteIp),
                    RemotePort: endpoint.RemotePort,
                    Path: NullIfEmpty(endpoint.Path),
                    TraceId: NullIfEmpty(endpoint.TraceId));

                WriteRecordToJsonl(record, nowUtc);
            }
        }

        public void LogRateLimitRejected(HttpContext? httpContext, string action, string policy, string? detail = null) {
            if (!_conf.Enabled) {
                return;
            }

            var endpoint = ClientConnectionMetadata.GetEndpointInfo(httpContext);
            var ipKey = endpoint.RemoteIp ?? "unknown";
            var windowSeconds = Math.Max(1, _conf.RateLimitLogWindowSeconds);
            var now = _timeProvider.GetUtcNow();

            if (_rateLimitThrottle.Count >= MaxRateLimitStates) {
                PruneRateLimitThrottle(now);
            }

            var key = (policy, ipKey);
            var entry = _rateLimitThrottle.GetOrAdd(key, _ => new RateLimitThrottleEntry());
            int suppressedBeforeEmit;
            lock (entry) {
                if (now < entry.NextEmitAllowedUtc) {
                    entry.SuppressedCount++;
                    return;
                }
                suppressedBeforeEmit = entry.SuppressedCount;
                entry.SuppressedCount = 0;
                entry.NextEmitAllowedUtc = now.AddSeconds(windowSeconds);
            }

            var combinedDetail = $"Policy={policy}";
            if (!string.IsNullOrWhiteSpace(detail)) {
                combinedDetail += $";{detail}";
            }
            if (suppressedBeforeEmit > 0) {
                combinedDetail += $";SuppressedInPrevWindow={suppressedBeforeEmit}";
            }

            Log(
                AuditEvents.RateLimitRejected,
                LogLevel.Warning,
                action,
                httpContext,
                userId: httpContext?.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
                detail: combinedDetail);
        }

        private void PruneRateLimitThrottle(DateTimeOffset now) {
            foreach (var kvp in _rateLimitThrottle) {
                bool expired;
                lock (kvp.Value) {
                    expired = now >= kvp.Value.NextEmitAllowedUtc && kvp.Value.SuppressedCount == 0;
                }
                if (expired) {
                    _rateLimitThrottle.TryRemove(kvp.Key, out _);
                }
            }

            if (_rateLimitThrottle.Count >= MaxRateLimitStates) {
                _rateLimitThrottle.Clear();
            }
        }

        private void WriteRecordToJsonl(AuditLogRecord record, DateTime nowUtc) {
            var jsonLine = JsonSerializer.Serialize(record, JsonOptions);
            var dateUtc = nowUtc.Date;

            lock (_fileLock) {
                if (_disposed) {
                    return;
                }

                try {
                    if (_currentWriter == null || _currentFileDateUtc != dateUtc) {
                        RotateDailyWriterLocked(dateUtc);
                    }
                    _currentWriter!.WriteLine(jsonLine);
                } catch (Exception ex) {
                    CloseWriterLocked();
                    var nowOffset = _timeProvider.GetUtcNow();
                    if (nowOffset - _lastFileErrorLoggedAt >= TimeSpan.FromMinutes(1)) {
                        _lastFileErrorLoggedAt = nowOffset;
                        _systemLogger.LogError(ex, "Failed to write audit record to JSONL directory '{Directory}'.", _conf.Directory);
                    }
                }
            }
        }

        private void RotateDailyWriterLocked(DateTime dateUtc) {
            CloseWriterLocked();

            var directoryPath = _conf.Directory!.Trim();
            if (!Directory.Exists(directoryPath)) {
                if (OperatingSystem.IsLinux()) {
                    Directory.CreateDirectory(
                        directoryPath,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
                } else {
                    Directory.CreateDirectory(directoryPath);
                }
            }

            var filePath = Path.Combine(directoryPath, $"audit-{dateUtc:yyyyMMdd}.jsonl");
            var streamOptions = new FileStreamOptions {
                Mode = FileMode.Append,
                Access = FileAccess.Write,
                Share = FileShare.Read
            };
            if (OperatingSystem.IsLinux()) {
                streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
            }

            var stream = new FileStream(filePath, streamOptions);
            _currentWriter = new StreamWriter(stream, Utf8NoBom) {
                AutoFlush = true,
                NewLine = "\n"
            };
            _currentFileDateUtc = dateUtc;

            CleanupExpiredAuditFilesLocked(directoryPath, dateUtc);
        }

        private void CleanupExpiredAuditFilesLocked(string directoryPath, DateTime currentDateUtc) {
            if (_conf.RetentionDays <= 0) {
                return;
            }

            var cutoffDateUtc = currentDateUtc.AddDays(-_conf.RetentionDays);
            try {
                foreach (var filePath in Directory.EnumerateFiles(directoryPath, "audit-*")) {
                    var fileName = Path.GetFileName(filePath);
                    // "audit-YYYYMMDD.jsonl" または圧縮済み "audit-YYYYMMDD.jsonl.gz" / ".zst" 等に対応
                    if (fileName.Length >= 14
                        && fileName.StartsWith("audit-", StringComparison.Ordinal)
                        && DateTime.TryParseExact(
                            fileName.AsSpan(6, 8),
                            "yyyyMMdd",
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                            out var fileDateUtc)
                        && fileDateUtc.Date < cutoffDateUtc) {
                        try {
                            File.Delete(filePath);
                        } catch (Exception ex) {
                            _systemLogger.LogWarning(ex, "Failed to delete expired audit log file '{FilePath}'.", filePath);
                        }
                    }
                }
            } catch (Exception ex) {
                _systemLogger.LogWarning(ex, "Failed to enumerate audit log files for retention cleanup in '{Directory}'.", directoryPath);
            }
        }

        private void CloseWriterLocked() {
            if (_currentWriter != null) {
                try {
                    _currentWriter.Dispose();
                } catch {
                    // クローズ時の例外は無視して差し替えを継続する
                }
                _currentWriter = null;
            }
        }

        private static string? NullIfEmpty(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : value;

        public void Dispose() {
            lock (_fileLock) {
                if (_disposed) {
                    return;
                }
                _disposed = true;
                CloseWriterLocked();
            }
        }

        private sealed class RateLimitThrottleEntry {
            public DateTimeOffset NextEmitAllowedUtc;
            public int SuppressedCount;
        }
    }
}
