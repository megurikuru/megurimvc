using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Meguri.Services {
    public static class AuditEvents {
        public const string CategoryName = "Meguri.Audit";

        public static readonly EventId LoginSucceeded = new(1001, nameof(LoginSucceeded));
        public static readonly EventId LoginFailed = new(1002, nameof(LoginFailed));
        public static readonly EventId AccountLifecycle = new(1003, nameof(AccountLifecycle));
        public static readonly EventId ContentMutated = new(2001, nameof(ContentMutated));
        public static readonly EventId ModerationAction = new(3001, nameof(ModerationAction));
        public static readonly EventId RateLimitRejected = new(4001, nameof(RateLimitRejected));
        public static readonly EventId SessionRevoked = new(4002, nameof(SessionRevoked));
    }

    public interface IAuditLogger {
        void Log(
            EventId eventId,
            LogLevel level,
            string action,
            HttpContext? httpContext,
            string? userId = null,
            string? targetType = null,
            string? targetId = null,
            string? detail = null);

        void LogAuthSuccess(HttpContext? httpContext, string action, string userId, string? detail = null) =>
            Log(AuditEvents.LoginSucceeded, LogLevel.Information, action, httpContext, userId: userId, detail: detail);

        void LogAuthFailure(HttpContext? httpContext, string action, string? userId, string reason) =>
            Log(AuditEvents.LoginFailed, LogLevel.Warning, action, httpContext, userId: userId, detail: $"Reason={reason}");

        void LogAccountLifecycle(
            HttpContext? httpContext,
            string action,
            string? userId,
            string? targetType = null,
            string? targetId = null,
            string? detail = null) =>
            Log(AuditEvents.AccountLifecycle, LogLevel.Information, action, httpContext, userId, targetType, targetId, detail);

        void LogContentMutation(
            HttpContext? httpContext,
            string action,
            string? userId,
            string targetType,
            string targetId,
            string? detail = null) =>
            Log(AuditEvents.ContentMutated, LogLevel.Information, action, httpContext, userId, targetType, targetId, detail);

        void LogModeration(
            HttpContext? httpContext,
            string action,
            string? actorUserId,
            string targetType,
            string targetId,
            string? detail = null,
            LogLevel level = LogLevel.Information) =>
            Log(AuditEvents.ModerationAction, level, action, httpContext, actorUserId, targetType, targetId, detail);

        void LogRateLimitRejected(HttpContext? httpContext, string action, string policy, string? detail = null);

        void LogSessionRevoked(HttpContext? httpContext, string userId, string reason, LogLevel level = LogLevel.Warning) =>
            Log(AuditEvents.SessionRevoked, level, "SessionRevoked", httpContext, userId: userId, detail: $"Reason={reason}");
    }

    public sealed class NullAuditLogger : IAuditLogger {
        public static readonly NullAuditLogger Instance = new();

        private NullAuditLogger() { }

        public void Log(
            EventId eventId,
            LogLevel level,
            string action,
            HttpContext? httpContext,
            string? userId = null,
            string? targetType = null,
            string? targetId = null,
            string? detail = null) { }

        public void LogRateLimitRejected(HttpContext? httpContext, string action, string policy, string? detail = null) { }
    }
}
