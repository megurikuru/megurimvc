using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;

namespace Meguri.Models {
    // Add profile data for application users by adding properties to the ApplicationUser class
    public class ApplicationUser : IdentityUser {
        // 18歳以上判定用の生年月日
        [Required]
        public DateOnly DateOfBirth { get; set; }

        /// 自己紹介文（Bio / Profile description）
        public string Bio { get; set; } = string.Empty;

        /// 自己紹介文にMarkdownを使用するか
        public bool UseMarkdownBio { get; set; } = false;

        /// 退会フラグ（論理削除）
        public bool IsWithdrawn { get; set; } = false;

        /// 運営によるアカウント凍結フラグ（パスワード失敗ロックアウトと分離）
        public bool IsSuspended { get; set; } = false;

        /// アカウント凍結日時（UTC）
        public DateTime? SuspendedAt { get; set; }

        /// 現在選択中のアバター（アイコン）画像ID
        public long? ActiveAvatarImageId { get; set; }
        public Image? ActiveAvatarImage { get; set; }

        /// マイページの外部公開フラグ
        public bool IsProfilePublic { get; set; } = false;

        /// 性的な投稿（R-18）を表示するかどうか
        public bool ShowSexual { get; set; } = false;

        /// 暴力表現を含む投稿（R-18G）を表示するかどうか
        public bool ShowViolence { get; set; } = false;

        /// メッセージ（新着・返信）の通知を受け取るか
        public bool NotifyMessages { get; set; } = true;

        /// 投稿へのコメント・自分のコメントへの返信の通知を受け取るか
        public bool NotifyReplies { get; set; } = true;

        /// リアクションの通知を受け取るか
        public bool NotifyReactions { get; set; } = true;

        /// マイページのヘッダー画像
        public long? HeaderImageId { get; set; }
        public Image? HeaderImage { get; set; }

        /// 外部URL（改行区切り、最大5件）
        public string ExternalUrls { get; set; } = string.Empty;

        /// ユーザーが登録・所持している画像一覧
        public ICollection<UserImage> UserImages { get; set; } = new List<UserImage>();

        /// 登録済みアバター画像一覧へのアクセス用便利プロパティ
        [NotMapped]
        public ICollection<Image> AvatarImages => UserImages.Select(ui => ui.Image).ToList();

        public ICollection<Post> Posts { get; set; } = new List<Post>();
        public ICollection<Fandom> Fandoms { get; set; } = new List<Fandom>();
        public ICollection<FandomUser> FandomUsers { get; set; } = new List<FandomUser>();
        public ICollection<Comment> Comments { get; set; } = new List<Comment>();
        public ICollection<ConversationMember> ConversationMembers { get; set; } = new List<ConversationMember>();
        public ICollection<Message> SentMessages { get; set; } = new List<Message>();
        public ICollection<Reaction> Reactions { get; set; } = new List<Reaction>();
        public ICollection<TagConcept> TagConcepts { get; set; } = new List<TagConcept>();
        public ICollection<Notification> Notifications { get; set; } = new List<Notification>();

        /// 18歳以上かどうかを判定
        public bool IsAdult() => DateOfBirth.AddYears(18) <= DateOnly.FromDateTime(DateTime.UtcNow);
    }
}
