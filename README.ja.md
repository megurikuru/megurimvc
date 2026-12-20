# meguri（めぐり）

同人活動・趣味に優しい「好きがめぐる」SNS、**[meguri](https://meguri.fans/)** のソースコードリポジトリです。  
.NET 10 / ASP.NET Core MVC を基盤とし、単一アプリケーションで完結するシンプルさと個人開発・運用のしやすさを重視して構築されています。

<p align="center">
  <img src="Meguri/Docs/images/fig1-1-home.png" alt="meguri トップ画面" width="40%">
</p>
<!-- 
![meguri home screen](Meguri/Docs/images/fig1-1-home.png)
-->

## コンセプト

1. **規制よりもゾーニング** — 見たい情報をユーザー自身が選び、見たくないものから守られる設計
2. **オールジャンル対応** — イラスト・漫画・小説・短文など媒体で分断せず、同じ「好き」をひとつの場で共有
3. **数字の競争より交流主体** — フォロワー数やいいね数を煽らず、穏やかなやり取りや「見る・読む・語る」参加を大切にする

---

## 主な機能

- **界隈（Fandom）**
  - 親子階層を持つツリー構造と、パンくずリスト・ファインダー風 UI による探索
  - 創作系だけでなく、アニメ・ゲーム・音楽・IT・自動車・雑談など幅広い入り口を用意
- **タグ・シソーラス**
  - 「概念（Concept）」「各言語の表記（Tag）」「概念間の関係（上位語／下位語／関連語）」を分離したシソーラス構造
  - 表記ゆれや日英の違いを吸収し、同音異義語向けの曖昧さ回避ページを提供
- **投稿・コメント・リアクション**
  - タイトルのみ・本文のみ・画像のみでも投稿可能（画像は最大16枚まで添付可能）
  - **オプトイン方式の Markdown 対応**（投稿・コメント・メッセージ・自己紹介で利用可。編集ツールバー、プレビュー、アップロード済み画像ピッカー、サーバー側 HTML サニタイズ付き）
  - 通し番号（`>>1`, `>>2`...）とツリー返信、画像添付に対応したコメント機能
  - 強い否定的リアクションを置かない 7 種類のリアクション（`Like`, `Emotional`, `Bravo`, `Impressed`, `Seen`, `Thinking`, `Lol`）
- **メッセージ**
  - 1対1および複数人でのダイレクトメッセージ（画像添付・Markdown 対応）
- **ゾーニングと公開範囲制御**
  - 生年月日による年齢判定と明示的なオプトインによる R-18 / R-18G 表示制御（既定は非表示）
  - 投稿ごとの「外部公開 / 界隈内限定」切り替え、プロフィールの初期非公開設定
- **画像処理と配信**
  - ファイルヘッダ検証と `SkiaSharp` による WebP 自動変換・圧縮（250KB 目標）
  - Cloudflare R2 へバイナリを保存し、アプリ経由（`/Image/File/{id}`）でゾーニング・キャッシュ制御を伴って配信
- **自前認証とセキュリティ**
  - ASP.NET Core Identity による認証（パスキー推奨、12〜128文字のパスフレーズ重視パスワード設計、認証アプリによる 2 要素認証）。外部ログインは利用できません。
  - ユーザーIDは半角英数字・アンダースコアの1〜15文字で、プロフィール機能に予約された名前は使用できません。プロフィールURLは `/Profile/{ユーザーID}` です。従来の `/Profile/Details/{ユーザーID}` も利用できます。ID変更後、以前のIDのURLは引き継がれず、再利用された場合は別のユーザーを指す可能性があります。
  - `Profile` 配下に機能を追加する際は、`UserNamePolicy` の予約語と既存ユーザーのID・URLへの影響を確認してください。
  - Cloudflare Turnstile によるボット対策、用途別レート制限（通常アクセス・パスワードログイン・パスキー認証）、アカウント列挙対策
- **多言語対応**
  - 日本語 / 英語の表示切り替え（`.resx` リソース）

---

## 技術スタック

| 領域 | 技術・ライブラリ |
| --- | --- |
| フレームワーク | .NET 10 / ASP.NET Core MVC |
| 認証 | ASP.NET Core Identity（Passkey / 2FA 対応） |
| データベース | PostgreSQL（Entity Framework Core / `Npgsql.EntityFrameworkCore.PostgreSQL`） |
| フロントエンド | Razor Views / Vanilla JavaScript / Vanilla CSS（ビルドツール不要） |
| オブジェクトストレージ | Cloudflare R2（`AWSSDK.S3`） |
| 画像処理 | `SkiaSharp` |
| Markdown / サニタイズ | `Markdig` / `HtmlSanitizer` |
| メール送信 | `MailKit`（SMTP・プレーンテキスト送信） |
| ボット対策 | Cloudflare Turnstile |

---

## ディレクトリ構成

```text
megurimvc/
├── Meguri.sln                  # ソリューションファイル
├── Meguri.SitemapGenerator/    # 公開URLから静的 sitemap.xml を生成する CLI (meguri-sitemap)
└── Meguri/
    ├── Controllers/            # 各機能・画面のコントローラー
    ├── Models/                 # エンティティモデル（User, Fandom, Post, Comment, TagConcept 等）
    ├── ViewModels/             # 画面入力・表示用 ViewModel
    ├── Services/               # 画像処理, R2 連携, Markdown 変換, タグ処理, メール, Turnstile
    ├── Validation/             # パスワード関連のカスタムバリデーター
    ├── Resources/              # 日本語・英語リソースファイル (.resx)
    ├── Data/                   # DbContext, 初期データ投入 (DbInitializer, TestDataSeeder)
    ├── Migrations/             # EF Core マイグレーション
    ├── Views/                  # Razor ビュー・パーシャルビュー
    ├── wwwroot/                # 静的ファイル（CSS / JS / SVG / robots.txt / sitemap.xml）
    ├── Docs/                   # 設計思想ドキュメント等（C104 / C109）
    ├── appsettings.json.sample # 設定ファイルのサンプル
    └── publish.sh              # 本番環境（systemd + Kestrel）向けデプロイスクリプト例
```

---

## ローカル開発・セットアップ

### 前提条件

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- PostgreSQL
- （任意）Cloudflare R2 バケット（画像アップロード機能を利用する場合）
- （任意）SMTP サーバー（メール確認・パスワード再設定を利用する場合）
- （任意）Cloudflare Turnstile（CAPTCHA を有効化する場合）

### 手順

1. **リポジトリをクローン**

   ```sh
   git clone https://github.com/megurikuru/megurimvc.git
   cd megurimvc
   ```

2. **設定ファイルの作成**

   `Meguri/appsettings.json.sample` をコピーして `Meguri/appsettings.json`（または開発環境用の `Meguri/appsettings.Development.json` / `dotnet user-secrets`）を作成し、環境に合わせて設定します。

   ```sh
   cp Meguri/appsettings.json.sample Meguri/appsettings.json
   ```

   最低限、以下の項目を確認・設定してください：
   - `ConnectionStrings:DefaultConnection`: PostgreSQL の接続文字列
   - `Identity`: パスワード要件・ロックアウト設定（サンプルに含まれています）
   - `R2Storage`: 画像アップロードを試す場合は Cloudflare R2 の認証情報を設定
   - `Turnstile:Enabled`: ローカル検証で不要な場合は `false`

   公開中の投稿・プロフィールを反映したサイトマップは、`Meguri.SitemapGenerator` を Debian 向け単独コマンド（`meguri-sitemap`）としてビルドし、`appsettings.json` の `ConnectionStrings:DefaultConnection` を使って生成します。出力先の既定値は `appsettings.json` と同じ階層の `wwwroot/sitemap.xml` です。

   ```sh
   dotnet publish Meguri.SitemapGenerator -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o ./publish-sitemap
   ./publish-sitemap/meguri-sitemap --appsettings Meguri/appsettings.json --output Meguri/wwwroot/sitemap.xml --base-url https://meguri.fans
   ```

3. **データベースマイグレーションの適用**

   ```sh
   dotnet ef database update --project Meguri
   ```

   ※ 初期データ（界隈・タグ等）やテスト用ユーザー・投稿を投入したい場合は、`appsettings.json` の `DatabaseInitialization:Enabled` や `DatabaseInitialization:SeedTestData` を `true` に設定して起動してください（テストユーザーのパスワードは `appsettings.json.sample` 内のコメントに記載されています）。

4. **アプリケーションの起動**

   ```sh
   dotnet run --project Meguri
   ```

   既定の設定（`Kestrel:Endpoints:MyHttpEndpoint:Url`）では `http://127.0.0.1:5000` で待ち受けます。

---

## デプロイ・ドキュメント

- **開発者・運用担当者向けガイド**: コード変更、ローカル検証、運用の手引きは[日本語版](Meguri/Docs/developer-guide.ja.md)と[英語版](Meguri/Docs/developer-guide.en.md)をご覧ください。
- **デプロイ例**: Debian 上で Apache2 / Nginx 等のリバースプロキシ配下に Kestrel サービスとして配置する運用を想定しています。更新手順の例は [`Meguri/publish.sh`](Meguri/publish.sh) を参照してください。
- **設計ドキュメント**: 開発背景や設計思想の詳細については [`Meguri/Docs/c109-meguri-design.md`](Meguri/Docs/c109-meguri-design.md) をご覧ください。
- **環境構築ドキュメント**: AWS EC2 Debian 12での運用環境構築については [`Meguri/Docs/c104-meguri-setup.pdf`](Meguri/Docs/c104-meguri-setup.pdf) をご覧ください。