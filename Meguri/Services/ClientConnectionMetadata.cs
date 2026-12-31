using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Meguri.Services {
    public readonly record struct ClientEndpointInfo(
        string? RemoteIp,
        int? RemotePort,
        string? Path,
        string? TraceId);

    /// <summary>
    /// リバースプロキシ（Apache2等）連携時のクライアント送信元ポート・IP・TraceId を安全に解決するヘルパー
    /// </summary>
    public static class ClientConnectionMetadata {
        public const string ClientPortHeaderName = "X-Client-Port";
        public const string TraceIdHeaderName = "X-Trace-Id";

        public const string ClientPortItemKey = "Meguri.ClientPort";
        public const string TraceIdItemKey = "Meguri.TraceId";
        public const string ProxyEvaluatedItemKey = "Meguri.ProxyEvaluated";

        /// <summary>
        /// UseForwardedHeaders() の直前で呼び出し、TCP接続元が信頼済みプロキシの場合のみ X-Client-Port を採用する。
        /// 直接接続時は外部からの X-Client-Port 偽装を無視し、TCP実ポートを記録する。
        /// </summary>
        public static void CaptureBeforeForwardedHeaders(HttpContext context, IReadOnlySet<IPAddress> trustedProxies) {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(trustedProxies);

            var traceId = ResolveTraceId(context);
            if (!string.IsNullOrEmpty(traceId)) {
                context.Items[TraceIdItemKey] = traceId;
                context.Response.OnStarting(() => {
                    if (!context.Response.Headers.ContainsKey(TraceIdHeaderName)) {
                        context.Response.Headers[TraceIdHeaderName] = traceId;
                    }
                    return Task.CompletedTask;
                });
            }

            var peerIp = NormalizeIp(context.Connection.RemoteIpAddress);
            int? resolvedPort = null;

            if (peerIp != null && IsTrustedProxy(peerIp, trustedProxies)) {
                if (context.Request.Headers.TryGetValue(ClientPortHeaderName, out var rawPort)
                    && int.TryParse(rawPort.ToString().Trim(), out var forwardedPort)
                    && forwardedPort is >= 1 and <= 65535) {
                    resolvedPort = forwardedPort;
                }
                // 信頼済みプロキシ経由で X-Client-Port が未設定の場合は、プロキシのローカルエフェメラルポートを誤記録しないよう null とする
            } else if (context.Connection.RemotePort is >= 1 and <= 65535) {
                resolvedPort = context.Connection.RemotePort;
            }

            context.Items[ProxyEvaluatedItemKey] = true;
            if (resolvedPort.HasValue) {
                context.Items[ClientPortItemKey] = resolvedPort.Value;
            } else {
                context.Items.Remove(ClientPortItemKey);
            }
        }

        public static HashSet<IPAddress> ParseTrustedProxies(IEnumerable<string>? configuredProxies) {
            var set = new HashSet<IPAddress>();
            if (configuredProxies == null) {
                return set;
            }

            foreach (var entry in configuredProxies) {
                if (!string.IsNullOrWhiteSpace(entry) && IPAddress.TryParse(entry.Trim(), out var ip)) {
                    var normalized = NormalizeIp(ip);
                    if (normalized != null) {
                        set.Add(normalized);
                    }
                }
            }
            return set;
        }

        public static string? ResolveTraceId(HttpContext? context) {
            if (context?.Items.TryGetValue(TraceIdItemKey, out var cached) == true
                && cached is string cachedTraceId
                && !string.IsNullOrEmpty(cachedTraceId)) {
                return cachedTraceId;
            }

            var activity = Activity.Current;
            if (activity != null) {
                var traceId = activity.TraceId.ToString();
                if (!string.IsNullOrEmpty(traceId) && traceId != "00000000000000000000000000000000") {
                    return traceId;
                }
                if (!string.IsNullOrEmpty(activity.Id)) {
                    return activity.Id;
                }
            }

            return string.IsNullOrWhiteSpace(context?.TraceIdentifier) ? null : context!.TraceIdentifier;
        }

        public static ClientEndpointInfo GetEndpointInfo(HttpContext? context) {
            if (context == null) {
                return new ClientEndpointInfo(null, null, null, ResolveTraceId(null));
            }

            var remoteIp = NormalizeIp(context.Connection.RemoteIpAddress)?.ToString();

            int? remotePort = null;
            if (context.Items.ContainsKey(ProxyEvaluatedItemKey)) {
                if (context.Items.TryGetValue(ClientPortItemKey, out var portObj) && portObj is int capturedPort) {
                    remotePort = capturedPort;
                }
            } else if (context.Connection.RemotePort is >= 1 and <= 65535) {
                remotePort = context.Connection.RemotePort;
            }

            // クエリ文字列には確認コードやメールアドレスが含まれ得るため Path のみを取得する
            var path = context.Request.Path.HasValue ? context.Request.Path.Value : null;
            var traceId = ResolveTraceId(context);

            return new ClientEndpointInfo(remoteIp, remotePort, path, traceId);
        }

        private static IPAddress? NormalizeIp(IPAddress? ip) {
            if (ip == null) {
                return null;
            }
            return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
        }

        private static bool IsTrustedProxy(IPAddress normalizedPeerIp, IReadOnlySet<IPAddress> trustedProxies) {
            return trustedProxies.Contains(normalizedPeerIp);
        }
    }
}
