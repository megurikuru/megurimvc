namespace Meguri.Models {
    /// <summary>
    /// ユーザー宛て通知の種別
    /// </summary>
    public enum NotificationType {
        /// <summary>新しいメッセージの受信</summary>
        NewMessage = 1,

        /// <summary>自分のメッセージへの返信</summary>
        MessageReply = 2,

        /// <summary>自分の投稿へのコメント</summary>
        PostComment = 3,

        /// <summary>自分のコメントへの返信</summary>
        CommentReply = 4,

        /// <summary>自分の投稿へのリアクション</summary>
        PostReaction = 5,

        /// <summary>自分のコメントへのリアクション</summary>
        CommentReaction = 6,

        /// <summary>自分のメッセージへのリアクション</summary>
        MessageReaction = 7
    }
}
