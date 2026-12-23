using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Meguri.Services {
    /// <summary>
    /// Cloudflare R2 ストレージ操作用インターフェース
    /// </summary>
    public interface IR2StorageService {
        /// <summary>
        /// R2バケットにファイルをアップロード
        /// </summary>
        /// <param name="stream">ファイルデータストリーム</param>
        /// <param name="key">保存先キー (例: {userId}/{filename}.webp)</param>
        /// <param name="contentType">MIMEタイプ (例: image/webp)</param>
        /// <param name="cancellationToken">キャンセレーショントークン</param>
        /// <returns>保存されたキー</returns>
        Task<string> UploadFileAsync(Stream stream, string key, string contentType = "image/webp", CancellationToken cancellationToken = default);

        /// <summary>
        /// R2バケットからファイルデータを取得
        /// </summary>
        /// <param name="key">ファイルキー</param>
        /// <param name="cancellationToken">キャンセレーショントークン</param>
        /// <returns>ストリームとContentType、存在しない場合はnull</returns>
        Task<(Stream Stream, string ContentType)?> GetFileAsync(string key, CancellationToken cancellationToken = default);

        /// <summary>
        /// R2バケットのファイルをストリームへ直接コピーする（大容量ファイルでも全量をメモリに保持しない）
        /// </summary>
        /// <param name="key">ファイルキー</param>
        /// <param name="destination">書き込み先ストリーム</param>
        /// <param name="maxBytes">最大書き込みバイト数（超過時は中断し ExceededLimit=true を返す）</param>
        /// <param name="cancellationToken">キャンセレーショントークン</param>
        Task<(bool Found, long BytesWritten, bool ExceededLimit)> CopyFileToStreamAsync(string key, Stream destination, long? maxBytes = null, CancellationToken cancellationToken = default);

        /// <summary>
        /// R2バケットのファイルを一時ダウンロードするための署名付きURLを発行する
        /// </summary>
        /// <param name="key">ファイルキー</param>
        /// <param name="expiry">有効期間</param>
        /// <param name="downloadFileName">Content-Disposition に設定するダウンロードファイル名</param>
        /// <param name="cancellationToken">キャンセレーショントークン</param>
        Task<string> GetPreSignedDownloadUrlAsync(string key, System.TimeSpan expiry, string? downloadFileName = null, CancellationToken cancellationToken = default);

        /// <summary>
        /// R2バケットからファイルを削除
        /// </summary>
        /// <param name="key">ファイルキー</param>
        /// <param name="cancellationToken">キャンセレーショントークン</param>
        /// <returns>成功したかどうか</returns>
        Task<bool> DeleteFileAsync(string key, CancellationToken cancellationToken = default);

        /// <summary>
        /// 指定プレフィックス配下のファイルをすべて削除
        /// </summary>
        /// <param name="prefix">キーのプレフィックス (例: {userId}/)</param>
        /// <param name="cancellationToken">キャンセレーショントークン</param>
        Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default);
    }
}
