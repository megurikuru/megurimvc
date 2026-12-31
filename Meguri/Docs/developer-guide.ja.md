# 開発者・運用担当者向けガイド

meguri のコード修正を初めて行う開発者と、アプリケーションを運用・デプロイする担当者向けの実践ガイドです。まずはこのガイドで作業の流れと関連ファイルをつかみ、環境構築や設計思想の詳細は既存資料を参照してください。

- 開発環境の前提条件と基本的な起動手順: [README.ja.md](../../README.ja.md)
- 設計背景とサービスの考え方: [C109 設計資料](c109-meguri-design.md)
- 本番環境の構築: [C104 環境構築資料](c104-meguri-setup.pdf)

## 1. このガイドの読み方

- **初めて変更する方**: 第2章でローカル環境を準備し、第3〜7章を順に参照してください。
- **特定機能を直す方**: 第4章の機能別ファイル一覧から入り、第5章の変更手順と第6章の注意点を確認してください。
- **運用・デプロイ担当者**: 第2章の設定上の注意と第8章を参照してください。実際の本番作業は環境固有の手順書と承認フローを優先してください。

このガイドはコード変更の手引きです。README のセットアップ手順や C109 の背景説明を置き換えるものではありません。

## 2. 開発を始める

### 前提と起動

必要な .NET SDK、PostgreSQL、設定ファイルの作り方は[README のローカル開発・セットアップ](../../README.ja.md#ローカル開発セットアップ)を参照してください。Visual Studio から実行する場合は `Meguri` プロジェクトを起動対象にします。`Meguri/Properties/launchSettings.json` の開発プロファイルは `http://localhost:5000` を使います。

PowerShell での基本コマンドは次のとおりです（DB接続やユーザー設定は先に済ませてください）。

```powershell
dotnet restore Meguri.sln
dotnet ef database update --project Meguri
dotnet run --project Meguri
```

停止するには実行中のターミナルで `Ctrl+C` を押します。既定の `appsettings.json` の Kestrel 設定では `http://127.0.0.1:5000` を使います。実際に有効な URL は実行環境の設定も確認してください。

### 設定と秘密情報

- `Meguri/appsettings.json.sample` は設定項目を確認するためのサンプルです。実際の接続先や認証情報をコミットしないでください。
- 開発用の値は `dotnet user-secrets`、環境変数、または Git 管理外の開発設定ファイルで管理します。例: `dotnet user-secrets set "ConnectionStrings:DefaultConnection" "<ローカルDB接続文字列>" --project Meguri`。
- ASP.NET Core の環境変数では `ConnectionStrings__DefaultConnection` のように `:` を `__` に置き換えます。
- 起動には `ConnectionStrings:DefaultConnection` と `Identity` 設定が必要です。メール送信、画像ストレージ、Turnstile などは使用する機能に応じて設定します。
- 本番用の鍵、接続文字列、ユーザー情報をチャット・ログ・Pull Request に貼らないでください。共有された可能性がある認証情報は、管理者と連携してローテーションします。

### 初期データとテストデータ

`DatabaseInitialization:Enabled` が有効な場合に `DbInitializer` が界隈・タグの初期データを登録し、`SeedTestData` も有効ならテストデータの投入を試みます。画像を含むテストデータはストレージ設定にも依存します。初期化設定は隔離された使い捨ての開発DBでのみ使い、本番DBや共有DBでは有効にしないでください。

`DatabaseInitialization:DeleteAllData` は起動時に全テーブルのデータを削除する危険な設定です。使い捨ての開発DB以外では絶対に有効にせず、試した後は直ちに無効にしてください。スキーマの作成・更新はこの初期データ登録とは別に、EF Core マイグレーションで行います。

### よくある起動時の確認

1. 接続先ホスト、ポート、DB名、ユーザーを含む PostgreSQL 接続文字列が正しいか確認します。
2. DBが起動していて、指定ユーザーに対象DBへの接続権限があるか確認します。
3. `dotnet ef database update --project Meguri` が正常終了するか確認します。
4. 起動ログに不足設定や外部サービス接続のエラーがないか確認します。エラーを隠すために必須設定を空値で代用しないでください。
5. 起動ポートが他のプロセスと競合していないか確認します。

## 3. アプリケーションの全体像

meguri は .NET 10 / ASP.NET Core MVC の単一アプリケーションです。ブラウザーからの URL は `Program.cs` のルート設定を通り、該当する Controller の Action に届きます。Action は必要に応じて認証・入力検証を行い、DbContext や Service を使って処理し、ViewModel を View に渡して HTML を返します。フォームの送信も同じ Controller に入り、処理結果に応じて再表示・リダイレクト・エラー応答を返します。

| 部品 | 主な責務 | 代表的な場所 |
| --- | --- | --- |
| Controller | HTTP Action、権限、入力処理、画面遷移 | `Meguri/Controllers/` |
| ViewModel | 画面表示・フォーム入出力用のデータ | `Meguri/ViewModels/` |
| Model | DBエンティティとドメイン状態 | `Meguri/Models/` |
| DbContext | EF Core のエンティティ、関連、インデックス | `Meguri/Data/ApplicationDbContext.cs` |
| Service | 複数画面で使う処理・外部サービス連携 | `Meguri/Services/` |
| View | Razor の HTML とパーシャル | `Meguri/Views/` |
| 静的ファイル | コンポーネント単位の CSS、Vanilla JavaScript | `Meguri/wwwroot/` |

`Program.cs` では設定の読み込み、DI 登録、認証・ローカライズ・レート制限などのミドルウェア、既定ルート、起動時の初期化を組み立てています。ミドルウェアの順序変更やサービス登録の変更はアプリ全体に影響するため、局所的な画面変更では触らずに済むか検討してください。

## 4. 変更したい機能からコードを探す

| 機能 | まず見る場所 | 関連する画面・データ・サービス |
| --- | --- | --- |
| 投稿 | `Controllers/PostController.cs` | `Views/Post/`、`ViewModels/Post/`、`Models/Post.cs`、`PostImage.cs`、`PostTag.cs`、`wwwroot/js/meguri/`、`wwwroot/css/meguri/components/post-card.css` |
| コメント | `Controllers/CommentController.cs` | `Views/Comment/`、`Views/Shared/_CommentThread.cshtml`、`ViewModels/Comment/`、`Models/Comment.cs`、`CommentImage.cs`、`wwwroot/js/meguri/comment-reply.js` |
| 界隈 | `Controllers/FandomController.cs` | `Views/Fandom/`、`ViewModels/Fandom/`、`Models/Fandom.cs`、`FandomTranslation.cs`、`FandomUser.cs` |
| タグ・シソーラス | `Controllers/TagController.cs`、`Services/TagService.cs` | `Views/Tag/`、`ViewModels/Tag/`、`Models/Tag.cs`、`TagConcept.cs`、`TagRelationship.cs` |
| 画像 | `Controllers/ImageController.cs` | `Services/ImageProcessingService.cs`、`R2StorageService.cs`、各 `*Image.cs` 関連、`wwwroot/js/meguri/image-*.js` |
| メッセージ | `Controllers/MessageController.cs` | `Views/Message/`、`ViewModels/Message/`、`Models/Conversation.cs`、`Message.cs`、`ConversationMember.cs`、`MessageImage.cs` |
| アカウント・認証 | `Controllers/AccountController.cs`、`Controllers/ManageController.cs` | `Views/Account/`、`Views/Manage/`、`Models/ApplicationUser.cs`、`Validation/`、`wwwroot/js/passkey.js` |
| プロフィール | `Controllers/ProfileController.cs` | `Views/Profile/`、`ViewModels/Profile/`、`Models/ApplicationUser.cs`、プロフィール用画像・Markdown 処理 |
| リアクション | `Controllers/ReactionController.cs` | `Models/Reaction.cs`、`ReactionType.cs`、`Extensions/ReactionTypeExtensions.cs`、`wwwroot/js/meguri/reactions.js` |
| 通知 | `Controllers/ManageController.cs`、`Services/NotificationService.cs` | `Views/Manage/Notifications.cshtml`、`Views/Shared/_Header.cshtml`、`ViewModels/Manage/NotificationsViewModel.cs`、`Models/Notification.cs`、`NotificationType.cs`、`wwwroot/css/meguri/components/notification.css` |

機能をまたぐ共通 UI は `Views/Shared/`、共通の表示用データは `ViewModels/Shared/`、日本語・英語の画面文言は `Resources/SharedResource.ja.resx` と `SharedResource.en.resx` を確認します。CSS は `wwwroot/css/meguri/` 配下に `@layer`（`tokens.css`、`base.css`、`layout.css`、`components/*.css`、`utilities.css`）で部品単位に整理されており、JavaScript は `wwwroot/js/meguri/` を起点に探します。フロントエンドのビルド工程はなく、これらの静的ファイルを直接編集します。

**調査のコツ:** View のフォームやリンクから `asp-controller` / `asp-action` を探し、該当 Controller の Action、ViewModel、DbContext / Service、対応する View と静的ファイルの順に追います。新しい画面の変更では GET 表示だけでなく、POST 成功・入力エラー・権限不足時の経路も確認します。

## 5. よくある変更の進め方

### 画面や入力項目を変更する

1. Controller の Action と ViewModel で、画面表示値・入力値・検証属性を確認します。
2. 対応する Razor View と共通パーシャルを変更します。
3. クライアント側の入力補助に依存せず、サーバー側でも入力を検証します。認証必須の Action、POST の Anti-forgery、所有者確認など、既存の権限制御を維持します。
4. 正常値、空値・境界値、不正値、未ログイン、権限のないユーザーで確認します。

### DBモデルを変更する

1. `Models/` のエンティティと `Data/ApplicationDbContext.cs` の `DbSet`・関連設定を確認します。
2. モデルを変更し、必要なら次のようにマイグレーションを作成します。

   ```powershell
   dotnet ef migrations add DescriptiveMigrationName --project Meguri
   ```

3. `Meguri/Migrations/` に生成されたスキーマ差分を読み、意図しない列削除・データ損失がないか確認します。マイグレーションファイルを手で直す必要がある場合も、モデルスナップショットと整合させます。
4. 開発DBに適用し、既存データを含む読み書きとロールバック方針を確認します。

   ```powershell
   dotnet ef database update --project Meguri
   ```

本番DBへ適用する前にバックアップ、適用順序、停止・復旧手順を運用担当者と確認してください。Migration をアプリ起動時の全データ削除設定と混同しないでください。

### 日本語・英語の文言を変更する

共有 UI 文言は `Resources/SharedResource.ja.resx` と `SharedResource.en.resx` の同一キーを更新します。片方だけにキーを追加すると、言語を切り替えたときに文言が欠落することがあります。画面固有文言の既存パターンも確認し、コードに表示文言を直接埋め込む前にリソース利用箇所を検索してください。

### CSS・JavaScript を変更する

パネル・余白・フォームなどの共通部品クラス（`.panel`、`.panel-title`、`.panel-body`、`.stack`、`.form-field` など）を優先して再利用し、変更が必要な場合は `wwwroot/css/meguri/` 配下のどのレイヤー・コンポーネント CSS が責務を持つか確認して編集します。JavaScript が有効な場合と無効な場合の基本操作、モバイル／PC 表示、画像添付・並べ替え、Markdown プレビューなど関連 UI も確認します。ライブラリ配下の `wwwroot/lib/` はベンダー資産なので、meguri 固有の処理は `wwwroot/js/meguri/` や `wwwroot/css/meguri/` に置きます。`wwwroot/js/` 配下の ES Module は `Views/Shared/_Head.cshtml`（`Helpers/JsImportMapHelper.cs`）が出力する `<script type="importmap">` によってファイルハッシュ付き URL（`?v=...`）へ自動解決されます。

### 画像・Markdown・外部連携を変更する

画像のアップロード・変換・R2保存は `ImageController` と `IImageProcessingService` / `IR2StorageService` の実装を追います。Markdown は `IMarkdownService` が変換と HTML サニタイズを担います。ユーザー入力を生の HTML として信頼せず、保存・表示・画像参照権限がどこで検証されるか確認してください。外部連携の認証情報は設定として注入し、ソースコードやログに出力しません。

## 6. 変更時に確認する設計・振る舞い

- **公開範囲・ゾーニング:** 投稿やプロフィールの公開設定、R-18 / R-18G の表示設定は一覧表示だけでなく詳細画面、画像配信、Markdown 内画像参照でも一貫させます。オーナーや管理者の例外も既存のアクセス判定に沿って確認します。
- **認証と認可:** UI でボタンを隠すだけではアクセス制御になりません。Controller の `[Authorize]`、対象データの所有者・会話参加者チェック、投稿先界隈の参加条件をサーバー側で確認します。
- **画像配信:** 画像は添付先やプロフィールの公開・閲覧権限に従います。画像 URL を知っていれば誰でも見られる設計に変えないでください。
- **タグ:** `TagConcept` は概念（任意の補足説明 `Description` を保持）、`Tag` は概念内の言語ごとの表記（`(TagConceptId, NormalizedText)` 単位で一意）、`TagRelationship` は概念間の関係を表します。同表記別概念（ホモグラフ）の選択・新規作成や同義語束ねが壊れないよう、`TagService`・`TagController` の既存処理を確認します。
- **界隈:** `Fandom` は親子階層を持ち、`FandomTranslation` は言語別名称を持ちます。親子関係の循環・削除、所属ユーザー、投稿の参照を考慮します。
- **ユーザー体験:** 数字の競争を抑え、利用者自身が閲覧範囲を選べる設計など、変更の背景は [C109 設計資料](c109-meguri-design.md) を確認します。

## 7. 変更の検証と提出

変更したプロジェクトのビルド・単体テスト（`Meguri.Tests`）の実行と、影響範囲に応じたローカル確認を行います。

```powershell
dotnet build Meguri.sln
dotnet test Meguri.sln
```

自動テストだけで動作確認を終えず、影響する画面や権限制御もローカルで操作して確認してください。新たな機能や認可境界を追加・変更した場合は `Meguri.Tests` にもテストを追加します。

最低限の確認項目:

- 変更した画面が表示され、正常な入力で期待どおり保存・表示される。
- 入力エラー、未ログイン、権限不足、公開範囲の違いで適切な結果になる。
- DB変更がある場合、マイグレーション適用後に既存データと新規データの両方を確認する。
- 文言変更がある場合、日本語と英語の両方で表示を確認する。
- 画像や Markdown の変更がある場合、権限の異なる利用者でも表示制御を確認する。
- 差分に秘密情報、ローカル設定、意図しない生成物が入っていない。

Pull Request には目的、変更内容、DBマイグレーションの有無、手動で確認したケース、必要に応じて画面キャプチャを記載します。未確認事項や運用上の影響も明示してください。

## 8. 運用・デプロイ

### 構成と本番設定

アプリは Kestrel で動作し、想定構成では Apache2 / Nginx 等のリバースプロキシ、PostgreSQL、画像用 Cloudflare R2、メール送信用 SMTP、必要に応じて Turnstile と連携します。具体的なホスト構成は [C104 環境構築資料](c104-meguri-setup.pdf) と環境固有の運用手順書を確認してください。

本番の接続文字列、R2・SMTP・Turnstile の秘密鍵は、ホスト側の安全な設定機構で管理します。`ForwardedHeaders:KnownProxies` には実際に信頼するプロキシだけを設定します。信頼されていない転送ヘッダーを許可したり、制限を緩めるためにプロキシ全体を信頼したりしないでください。また、再起動・再デプロイ時に認証 Cookie や CSRF トークンが失効しないよう `DataProtection:KeysDirectory` に永続ディレクトリ（アプリ実行ユーザーのみ読み書き可能なパス）を指定し、運営アカウントには `Moderation:AdminUserNames` で `Admin` ロールを付与します。

### デプロイとDB変更

[`Meguri/publish.sh`](../publish.sh) は `dotnet publish` の事前実行、systemd サービス停止、旧ディレクトリの `.prev` 退避と配置、サービス再開および `/healthz` による疎通確認を行う**環境依存の例**です。サービス名や絶対パスが固定されているため、実行前に対象環境、パス、サービス名、権限、バックアップ、復旧手順を担当者が確認し、承認されたリリース手順に合わせます。

サイトマップと robots.txt は静的ファイルとして配信します。サイトマップ（`wwwroot/sitemap.xml`）はリクエストごとに生成せず、`appsettings.json` の `Sitemap:GenerateOnStartup` を `true`（既定値 `false`）に設定した場合に、Web アプリケーション起動時（`DbInitializer.InitializeAsync` の直後）に `Meguri/Services/SitemapGenerator.cs` が DB から公開投稿・公開プロフィールを取得し、同一ディレクトリ内の一時ファイル経由で原子的に置き換えます。ベースURLは `Site:BaseUrl`（未設定時は `https://meguri.fans`）を使用します。ドメインを変える場合は `Site:BaseUrl` と `Meguri/wwwroot/robots.txt` の Sitemap URL を更新してください。1ファイルのURL上限 50,000 件を超える場合や書き込み失敗時はエラーをログに記録し、アプリ起動自体は継続します。

DBスキーマ変更はアプリのファイル配置とは別の運用作業です。マイグレーション内容と互換性を確認し、DBバックアップと復旧可能性、適用タイミングを確かめたうえで、環境ごとの承認済み手順で適用してください。C104 資料やスクリプトがカバーしていないバックアップ・復旧手順は、インフラの正式なランブックに従います。

### ログ設計と監査ログ（Debian 12 運用）

- **Kestrel 構造化ログ（`journald`）:** `Development` 以外の環境では Kestrel 標準出力が 1 行 UTC JSON 形式（`AddJsonConsole`、`IncludeScopes = true`）に切り替わり、`appsettings.Production.json` によりフレームワークや EF Core SQL ログが `Warning` 以上に絞られます。全応答に `X-Trace-Id` ヘッダーが付与され、エラー画面の `RequestId` および Apache2 アクセスログと突合できます。
- **監査ログ（`Meguri.Audit` / JSONL）:** `IAuditLogger`（`Meguri/Services/AuditLogger.cs`）が認証成功・失敗（`1001` / `1002`）、アカウント変更（`1003`）、投稿・コメント・メッセージ・画像・界隈作成削除（`2001`）、通報・モデレーション操作（`3001`）、レート制限拒否（`4001`、同一ポリシー・IP 単位で集約）、停止・退会セッション失効（`4002`）を記録します。`AuditLogging:Directory`（例: `/var/log/meguri`）を設定すると、デプロイディレクトリ外に UTC 日次ローテーションの `audit-YYYYMMDD.jsonl` を出力し、`RetentionDays`（既定 90 日）を超えた `audit-*` ファイルを自動削除します。
- **送信元ポートとプロキシ信頼境界:** CGNAT 環境での発信者情報開示請求に備え、信頼済みプロキシ（`ForwardedHeaders:KnownProxies`）からの接続時に限り `X-Client-Port` ヘッダーを採用します。信頼外接続からの `X-Client-Port` は偽装防止のため破棄されます。
- **PII 非記録の原則:** パスワード、認証コード、メールアドレス、クエリ文字列内の確認トークン、投稿・メッセージ・通報の本文はログに出力せず、`UserId` やエンティティ ID のみを記録します。新しいログを追加する際もこの原則を守ってください。
- **Debian 12 設定テンプレート:** `systemd`・`journald`・`Apache2`・`logrotate`・`PostgreSQL` の設定例は [`Meguri/Deploy/debian12/`](../Deploy/debian12/) を参照してください。

### 起動確認と障害時の初動

1. デプロイしたバージョン、サービス状態、待受ポート、`/healthz` エンドポイント（DB疎通確認）およびリバースプロキシの応答を確認します。
2. サービスが起動しない場合は、設定値の不足・形式、DB接続、ファイル権限、ポート競合を切り分けます。
3. `publish.sh` の例で使われる systemd サービス名は `kestrel-meguri-fans.service` です。実環境で同じ名前か確認したうえで、次のように状態や直近ログ・エラーログを確認できます。

   ```sh
   systemctl status kestrel-meguri-fans.service
   journalctl -u kestrel-meguri-fans.service -n 100 --no-pager
   journalctl -u kestrel-meguri-fans.service -p warning --since "1 hour ago" --no-pager
   ```

4. エラー時刻や `X-Trace-Id`（エラー画面の `RequestId`）を手がかりにアプリ・監査 JSONL（`/var/log/meguri/audit-YYYYMMDD.jsonl`）・DB・プロキシのログを確認し、秘密情報や個人情報をマスキングしてから共有します。
5. DB、認証、画像ストレージに影響する障害やデータ損失の恐れがある場合は、独断で削除・初期化・再試行を繰り返さず、運用責任者へ連絡します。

## 9. 用語集・参照先

- **界隈（Fandom）**: 投稿や交流の場を表す親子階層付きのカテゴリ。
- **タグ概念（TagConcept）**: 同じ意味を表す言語別タグ表記を束ねる概念。同一表記でも作品・対象が異なる場合は別の `TagConcept` として区別でき、任意の補足説明（`Description`）を持てる。
- **タグ（Tag）**: タグ概念に属する具体的な文字列・言語表記。
- **ゾーニング**: 年齢・表示設定や公開範囲に応じてコンテンツの閲覧を制御する考え方。
- [ローカル開発・機能概要](../../README.ja.md)
- [C109 設計思想](c109-meguri-design.md)
- [C104 本番環境構築](c104-meguri-setup.pdf)
- [設定サンプル](../appsettings.json.sample)
- [デプロイ例](../publish.sh)
- [Debian 12 ログ・運用設定例](../Deploy/debian12/)
