namespace Meguri.Services {
    /// <summary>
    /// セキュリティ・発信者情報監査ログの設定 (appsettings.json の AuditLogging セクション)
    /// </summary>
    public class AuditLogConf {
        /// <summary>監査ログ出力を有効にするか</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// JSONL 監査ログファイルの保存先ディレクトリ（例: /var/log/meguri）。
        /// 空または未指定の場合は ILogger (Meguri.Audit カテゴリ / journald) のみへ出力する。
        /// </summary>
        public string? Directory { get; set; }

        /// <summary>
        /// Directory 指定時に古い audit-YYYYMMDD.jsonl を自動削除する保持日数（0 以下の場合はアプリ側での自動削除を行わない）
        /// </summary>
        public int RetentionDays { get; set; } = 90;

        /// <summary>
        /// 同一ポリシー・同一IPからのレート制限拒否ログを集約・抑制するウィンドウ秒数
        /// </summary>
        public int RateLimitLogWindowSeconds { get; set; } = 60;
    }
}
