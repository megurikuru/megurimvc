using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Meguri.Models;

namespace Meguri.Data {

    // データベースの全データ削除と初期データ登録（シード）処理を提供するクラス
    public static class DbInitializer {

        // ユーザー・認証情報を含む全管理テーブルのデータを削除し、連番をリセットします。
        // テーブル構造とマイグレーション履歴は保持します。
        public static async Task DeleteAllDataAsync(ApplicationDbContext context) {
            if (!context.Database.IsNpgsql()) {
                throw new NotSupportedException("全データ削除はPostgreSQLのみ対応しています。");
            }

            var sqlHelper = context.GetService<ISqlGenerationHelper>();
            var tableNames = context.Model.GetRelationalModel().Tables
                .Select(table => sqlHelper.DelimitIdentifier(table.Name, table.Schema))
                .ToArray();

            if (tableNames.Length == 0) {
                return;
            }

            var sql = "TRUNCATE TABLE " + string.Join(", ", tableNames) + " RESTART IDENTITY;";
            await context.Database.ExecuteSqlRawAsync(sql);
            context.ChangeTracker.Clear();
        }

        // 設定で有効な場合のみ、既存データを削除せずに初期データを登録します。
        public static async Task InitializeAsync(ApplicationDbContext context, IConfiguration configuration, Meguri.Services.IR2StorageService? storage = null, string? contentRootPath = null) {
            if (!configuration.GetValue<bool>("DatabaseInitialization:Enabled")) {
                return;
            }

            await InitializeAsync(context);

            if (configuration.GetValue<bool>("DatabaseInitialization:SeedTestData")) {
                if (storage == null || contentRootPath == null) {
                    throw new InvalidOperationException("テストデータの登録には画像ストレージとコンテンツルートのパスが必要です。");
                }
                await TestDataSeeder.SeedAsync(context, storage, contentRootPath);
            }
        }

        // Fandomモデルなどのマスター初期データを登録します。
        public static async Task InitializeAsync(ApplicationDbContext context) {
            await InitializeFandomsAsync(context);
            await InitializeTagsAsync(context);
        }

        // 界隈の初期データを登録・更新します。
        private static async Task InitializeFandomsAsync(ApplicationDbContext context) {
            const int rootFandomId = 1;
            // 初期登録するFandom一覧（日本語名・英語名・親FandomId）
            var initialFandoms = new (int Id, string JaName, string EnName, int? ParentFandomId)[] {
                (rootFandomId, "ルート", "Root", null),
                (2, "創作（イラスト・漫画等）", "Creative Works (Illustration, Manga, etc.)", rootFandomId),
                (3, "イラスト", "Illustration", 2),
                (4, "漫画", "Manga", 2),
                (5, "小説", "Novels", 2),
                (6, "見る・読む（アニメ・漫画等）", "Watch & Read (Anime, Manga, etc.)", rootFandomId),
                (7, "アニメ", "Anime", 6),
                (8, "漫画", "Manga", 6),
                (9, "ゲーム", "Games", rootFandomId),
                (10, "コスプレ", "Cosplay", rootFandomId),
                (11, "音楽", "Music", rootFandomId),
                (12, "アイドル", "Idols", rootFandomId),
                (13, "自動車", "Automobiles", rootFandomId),
                (14, "国産車", "Domestic Cars", 13),
                (15, "トヨタ", "Toyota", 14),
                (16, "日産", "Nissan", 14),
                (17, "ホンダ", "Honda", 14),
                (18, "マツダ", "Mazda", 14),
                (19, "スバル", "Subaru", 14),
                (20, "スズキ", "Suzuki", 14),
                (21, "ダイハツ", "Daihatsu", 14),
                (22, "輸入車", "Imported Cars", 14),
                (23, "メルセデス・ベンツ", "Mercedes-Benz", 22),
                (24, "BMW", "BMW", 22),
                (25, "フォルクスワーゲン", "Volkswagen", 22),
                (26, "ポルシェ", "Porsche", 22),
                (27, "IT", "IT", rootFandomId),
                (28, "社会", "Society", rootFandomId),
                (29, "なんでも", "Anything", rootFandomId),
                (30, "運営", "Administration", rootFandomId)
            };

            foreach (var item in initialFandoms) {
                // 親側を先に確定させてから子を処理する必要があるため、1件ごとに保存する
                if (item.ParentFandomId.HasValue) {
                    var parentExists = await context.Set<Fandom>().AnyAsync(f => f.Id == item.ParentFandomId.Value);
                    if (!parentExists) {
                        // 親がまだ存在しない場合はデータ不整合なのでスキップする
                        continue;
                    }
                }

                var existing = await context.Set<Fandom>()
                    .Include(f => f.Translations)
                    .FirstOrDefaultAsync(f => f.Id == item.Id || (f.Name == item.JaName && f.ParentFandomId == item.ParentFandomId));

                if (existing == null) {
                    existing = new Fandom {
                        Id = item.Id,
                        Name = item.JaName,
                        ParentFandomId = item.ParentFandomId
                    };
                    await context.Set<Fandom>().AddAsync(existing);
                    await context.SaveChangesAsync();
                } else {
                    existing.Name = item.JaName;
                    existing.ParentFandomId = item.ParentFandomId;
                    await context.SaveChangesAsync();
                }

                // 日本語・英語の翻訳データを登録・更新
                var translations = new (string Culture, string Name)[] {
                    ("ja", item.JaName),
                    ("en", item.EnName)
                };

                foreach (var (culture, name) in translations) {
                    var existingTranslation = await context.FandomTranslations
                        .FirstOrDefaultAsync(ft => ft.FandomId == existing.Id && ft.Culture == culture);

                    if (existingTranslation == null) {
                        await context.FandomTranslations.AddAsync(new FandomTranslation {
                            FandomId = existing.Id,
                            Culture = culture,
                            Name = name
                        });
                    } else if (existingTranslation.Name != name) {
                        existingTranslation.Name = name;
                    }
                }

                await context.SaveChangesAsync();
            }
        }

        /// <summary>
        /// 未登録のタグと対応するタグ概念を登録します（日本語・英語）。
        /// </summary>
        private static async Task InitializeTagsAsync(ApplicationDbContext context) {
            // 初期登録するTag一覧（日本語・英語ペア）
            var initialTagPairs = new (string JaText, string EnText)[] {
// イラスト・漫画・小説（創作）
("オリジナル", "Original"),
("創作", "Creative Works"),
("オリキャラ", "Original Character"),
("二次創作", "Derivative Work"),
("ファンアート", "Fan Art"),
("落書き", "Doodle"),
("水彩", "Watercolor"),
("デジタル絵", "Digital Art"),
("ネーム", "Storyboard"),
("4コマ漫画", "4-Panel Manga"),
("web漫画", "Web Manga"),
("同人誌", "Doujinshi"),
("連載", "Serialized"),
("短編小説", "Short Story"),
("長編小説", "Novel"),
("ファンタジー小説", "Fantasy Novel"),
("ミステリー", "Mystery"),
("ライトノベル", "Light Novel"),
("プロット", "Plot"),
("なろう系", "Isekai Web Novel"),
("絵描き", "Illustrator"),
("厚塗り", "Impasto"),
("線画", "Line Art"),
("ラフ", "Rough Sketch"),
("模写", "Study Drawing"),
("キャラクターデザイン", "Character Design"),
("背景イラスト", "Background Art"),
("立ち絵", "Character Sprite"),
("アイコン", "Avatar Icon"),
("スケッチ", "Sketch"),
("漫画制作", "Manga Creation"),
("商業漫画", "Commercial Manga"),
("創作男女", "Original M/F"),
("創作BL", "Original BL"),
("創作GL", "Original GL"),
("百合", "Yuri"),
("夢小説", "Reader Insert"),
("詩", "Poetry"),
("エッセイ", "Essay"),
("設定資料", "Design Sheet"),
("3Dモデリング", "3D Modeling"),
("Blender", "Blender"),
("ピクセルアート", "Pixel Art"),
("クリップスタジオ", "Clip Studio Paint"),
("メイキング", "Art Process"),

// アニメ・漫画（見る・読む）
("鬼滅の刃", "Demon Slayer"),
("呪術廻戦", "Jujutsu Kaisen"),
("推しの子", "Oshi no Ko"),
("フリーレン", "Frieren"),
("チェンソーマン", "Chainsaw Man"),
("ぼっち・ざ・ろっく", "Bocchi the Rock!"),
("SPY_FAMILY", "SPY x FAMILY"),
("名探偵コナン", "Detective Conan"),
("ワンピース", "One Piece"),
("葬送のフリーレン", "Frieren: Beyond Journey's End"),
("ちいかわ", "Chiikawa"),
("リコリコ", "Lycoris Recoil"),
("ガンダム", "Gundam"),
("進撃の巨人", "Attack on Titan"),
("ブルーロック", "Blue Lock"),
("今期アニメ", "Seasonal Anime"),
("神作画", "Sakuga"),
("原作漫画", "Original Manga"),
("単行本", "Manga Volume"),
("アニメ化", "Anime Adaptation"),
("聖地巡礼", "Anime Pilgrimage"),
("考察", "Theory"),
("ネタバレ", "Spoiler"),
("感想", "Review"),
("声優", "Voice Actor"),
("アニメ映画", "Anime Movie"),
("劇場版", "Theatrical Film"),
("青春", "Youth"),
("日常系", "Slice of Life"),
("異世界", "Isekai"),
("ラブコメ", "Rom-Com"),
("ホラー", "Horror"),
("SF", "Sci-Fi"),
("サスペンス", "Suspense"),
("週刊少年ジャンプ", "Weekly Shonen Jump"),
("少年マガジン", "Shonen Magazine"),
("ヤングジャンプ", "Young Jump"),
("推し", "Favorite"),
("神回", "Peak Episode"),
("最終回", "Final Episode"),

// ゲーム
("スーパーマリオブラザーズ", "Super Mario Bros."),
("マリオカート", "Mario Kart"),
("ドラゴンクエスト", "Dragon Quest"),
("ファイナルファンタジー", "Final Fantasy"),
("ポケットモンスター", "Pokemon"),
("ゼルダの伝説", "The Legend of Zelda"),
("Minecraft", "Minecraft"),
("Apex Legends", "Apex Legends"),
("原神", "Genshin Impact"),
("モンスターハンター", "Monster Hunter"),
("大乱闘スマッシュブラザーズ", "Super Smash Bros."),
("スプラトゥーン", "Splatoon"),
("どうぶつの森", "Animal Crossing"),
("ウマ娘 プリティーダービー", "Uma Musume"),
("エルデンリング", "Elden Ring"),
("積みゲー", "Game Backlog"),
("ゲーム実況", "Let's Play"),
("RPG", "RPG"),
("FPS", "FPS"),
("インディーゲーム", "Indie Game"),
("Valorant", "Valorant"),
("Fortnite", "Fortnite"),
("崩壊スターレイル", "Honkai: Star Rail"),
("ゼンレスゾーンゼロ", "Zenless Zone Zero"),
("ブルーアーカイブ", "Blue Archive"),
("Fate/Grand Order", "Fate/Grand Order"),
("アークナイツ", "Arknights"),
("FF14", "FFXIV"),
("Nintendo Switch", "Nintendo Switch"),
("PS5", "PS5"),
("Steam", "Steam"),
("レトロゲーム", "Retro Games"),
("RTA", "Speedrun"),
("音ゲー", "Rhythm Game"),
("ボドゲ", "Board Game"),
("TRPG", "Tabletop RPG"),
("ポケカ", "Pokemon TCG"),
("対戦", "PvP"),
("協力プレイ", "Co-op"),
("攻略", "Walkthrough"),
("縛りプレイ", "Challenge Run"),
("ゲームスクショ", "Game Screenshot"),
("eスポーツ", "Esports"),
("ストリーマー", "Streamer"),
("ゲーム好きと繋がりたい", "Gamers"),

// コスプレ
("コスプレ", "Cosplay"),
("コスプレイヤー", "Cosplayer"),
("撮影会", "Photo Session"),
("コミケ", "Comiket"),
("レイヤー", "Cosplay Community"),
("衣装制作", "Costume Making"),
("ウィッグ", "Wig Styling"),
("ロケ撮影", "Location Shoot"),
("コスプレイベント", "Cosplay Event"),
("合わせ", "Group Cosplay"),
("宅コス", "Home Cosplay"),
("男装", "Crossplay (Male)"),
("女装", "Crossplay (Female)"),
("創作コスプレ", "Original Cosplay"),
("カラコン", "Colored Contacts"),
("メイク", "Makeup"),
("小道具", "Cosplay Props"),
("スタジオ撮影", "Studio Shoot"),
("イベントレポ", "Event Report"),
("速報", "Preview Shot"),

// 音楽
("ボカロ", "Vocaloid"),
("歌ってみた", "Vocal Cover"),
("弾いてみた", "Instrumental Cover"),
("作業用BGM", "Study/Work BGM"),
("ライブ", "Live Concert"),
("バンド", "Band"),
("作曲", "Music Composition"),
("DTM", "Desktop Music"),
("アニソン", "Anime Song"),
("J-POP", "J-POP"),
("邦ロック", "J-Rock"),
("洋楽", "Western Music"),
("クラシック", "Classical Music"),
("ジャズ", "Jazz"),
("ピアノ", "Piano"),
("ギター", "Guitar"),
("ベース", "Bass"),
("ドラム", "Drums"),
("ボーカル", "Vocals"),
("カバー", "Cover"),
("オリジナル曲", "Original Song"),
("MV", "Music Video"),
("フェス", "Music Festival"),
("弾き語り", "Acoustic Cover"),
("音楽制作", "Music Production"),

// アイドル・推し活
("Snow Man", "Snow Man"),
("SixTONES", "SixTONES"),
("なにわ男子", "Naniwa Danshi"),
("King & Prince", "King & Prince"),
("乃木坂46", "Nogizaka46"),
("櫻坂46", "Sakurazaka46"),
("日向坂46", "Hinatazaka46"),
("AKB48", "AKB48"),
("FRUITS ZIPPER", "FRUITS ZIPPER"),
("＝LOVE", "=LOVE"),
("NiziU", "NiziU"),
("JO1", "JO1"),
("BTS", "BTS"),
("SEVENTEEN", "SEVENTEEN"),
("Stray Kids", "Stray Kids"),
("TWICE", "TWICE"),
("推し活", "Oshikatsu"),
("ライブ遠征", "Concert Trip"),
("ファンクラブ", "Fan Club"),
("グッズ", "Merch"),
("VTuber", "VTuber"),
("ホロライブ", "Hololive"),
("にじさんじ", "Nijisanji"),
("配信", "Livestream"),
("切り抜き", "Stream Clip"),
("痛バ", "Ita-bag"),
("うちわ", "Concert Fan"),
("アクスタ", "Acrylic Stand"),
("ぬい撮り", "Plushie Photo"),
("生誕祭", "Birthday Celebration"),
("コンサート", "Concert"),
("握手会", "Meet & Greet"),
("チェキ", "Instax Photo"),
("沼", "Rabbit Hole"),
("尊い", "Precious"),

// 自動車・乗り物
("ドライブ", "Drive"),
("愛車", "My Car"),
("洗車", "Car Wash"),
("カスタム", "Car Mod"),
("ツーリング", "Touring"),
("車検", "Vehicle Inspection"),
("中古車", "Used Car"),
("新型車", "New Model"),
("試乗", "Test Drive"),
("サーキット", "Track Day"),
("トヨタ", "Toyota"),
("プリウス", "Prius"),
("カローラ", "Corolla"),
("クラウン", "Crown"),
("アルファード", "Alphard"),
("ヤリス", "Yaris"),
("GR86", "GR86"),
("スープラ", "Supra"),
("日産", "Nissan"),
("スカイライン", "Skyline"),
("GT-R", "GT-R"),
("ノート", "Note"),
("セレナ", "Serena"),
("フェアレディZ", "Fairlady Z"),
("ホンダ", "Honda"),
("N-BOX", "N-BOX"),
("フィット", "Fit"),
("シビック", "Civic"),
("ヴェゼル", "Vezel"),
("NSX", "NSX"),
("マツダ", "Mazda"),
("CX-5", "CX-5"),
("ロードスター", "MX-5 Miata"),
("MAZDA3", "Mazda3"),
("スバル", "Subaru"),
("フォレスター", "Forester"),
("レヴォーグ", "Levorg"),
("WRX", "WRX"),
("スズキ", "Suzuki"),
("ジムニー", "Jimny"),
("スイフト", "Swift"),
("スペーシア", "Spacia"),
("アルト", "Alto"),
("ダイハツ", "Daihatsu"),
("タント", "Tanto"),
("ムーヴ", "Move"),
("コペン", "Copen"),
("メルセデス・ベンツ", "Mercedes-Benz"),
("Gクラス", "G-Class"),
("Cクラス", "C-Class"),
("BMW", "BMW"),
("M3", "M3"),
("3シリーズ", "3 Series"),
("フォルクスワーゲン", "Volkswagen"),
("ゴルフ", "Golf"),
("ポロ", "Polo"),
("ポルシェ", "Porsche"),
("911", "911"),
("カイエン", "Cayenne"),
("スポーツカー", "Sports Car"),
("軽自動車", "Kei Car"),
("SUV", "SUV"),
("ミニバン", "Minivan"),
("セダン", "Sedan"),
("EV", "EV"),
("ハイブリッド", "Hybrid"),
("マニュアル車", "Manual Transmission"),
("旧車", "Classic Car"),
("ドライブ動画", "Driving Video"),
("夜景ドライブ", "Night Drive"),
("道の駅", "Roadside Station"),
("峠", "Mountain Pass"),
("洗車好き", "Car Detailing"),
("オフ会", "Car Meet"),
("バイク", "Motorcycle"),
("ツーリング仲間", "Riding Buddies"),
("鉄道", "Railways"),
("電車", "Trains"),
("飛行機", "Airplanes"),

// IT・テクノロジー
("プログラミング", "Programming"),
("C#", "C#"),
("Python", "Python"),
("JavaScript", "JavaScript"),
("生成AI", "Generative AI"),
("ChatGPT", "ChatGPT"),
("個人開発", "Indie Dev"),
("Web開発", "Web Dev"),
("Linux", "Linux"),
("自作PC", "Custom PC"),
("TypeScript", "TypeScript"),
("React", "React"),
("Next.js", "Next.js"),
("Rust", "Rust"),
("Go", "Go"),
("Docker", "Docker"),
("Kubernetes", "Kubernetes"),
("AWS", "AWS"),
("Azure", "Azure"),
("GitHub", "GitHub"),
("AIイラスト", "AI Art"),
("プロンプト", "Prompts"),
("機械学習", "Machine Learning"),
("セキュリティ", "Cybersecurity"),
("ガジェット", "Gadgets"),
("キーボード", "Keyboards"),
("デスク周り", "Desk Setup"),
("スマホ", "Smartphone"),
("iPhone", "iPhone"),
("Android", "Android"),

// 社会・日常・写真・グルメ・ペット・運営
("ニュース", "News"),
("経済", "Economy"),
("働き方", "Work Style"),
("雑談", "Chat"),
("日常", "Daily Life"),
("ひとりごと", "Thoughts"),
("初投稿", "First Post"),
("お知らせ", "Announcement"),
("不具合報告", "Bug Report"),
("要望", "Feature Request"),
("おはよう", "Good Morning"),
("おやすみ", "Good Night"),
("疲れた", "Tired"),
("仕事", "Work"),
("副業", "Side Hustle"),
("投資", "Investing"),
("勉強", "Study"),
("読書", "Reading"),
("映画", "Movies"),
("ドラマ", "TV Drama"),
("写真", "Photography"),
("カメラ", "Camera"),
("一眼レフ", "DSLR"),
("風景写真", "Landscape Photo"),
("夜景", "Night View"),
("グルメ", "Gourmet"),
("ランチ", "Lunch"),
("カフェ", "Cafe"),
("ラーメン", "Ramen"),
("スイーツ", "Sweets"),
("自炊", "Home Cooking"),
("お弁当", "Bento"),
("猫", "Cats"),
("犬", "Dogs"),
("ペット", "Pets"),
("旅行", "Travel"),
("温泉", "Hot Springs"),
("筋トレ", "Workout"),
("ダイエット", "Diet"),
("ファッション", "Fashion"),
("コスメ", "Cosmetics"),
("質問", "Question"),
("拡散希望", "Please Share"),
("相互フォロー", "Follow Back"),
("自己紹介", "Self-Intro")
            };

            var seenJa = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (rawJa, rawEn) in initialTagPairs) {
                var jaText = rawJa.Trim();
                var enText = rawEn.Trim();
                if (string.IsNullOrWhiteSpace(jaText) || !seenJa.Add(jaText)) {
                    continue;
                }

                var jaNormalized = jaText.ToLowerInvariant();
                var enNormalized = enText.ToLowerInvariant();

                var existingJa = await context.Set<Tag>()
                    .Include(t => t.TagConcept)
                    .ThenInclude(tc => tc.Tags)
                    .FirstOrDefaultAsync(t => t.NormalizedText == jaNormalized);

                if (existingJa == null) {
                    var tagsToAdd = new List<Tag> {
                        new Tag {
                            TagText = jaText,
                            NormalizedText = jaNormalized,
                            LanguageCode = "ja",
                            IsCanonical = true
                        }
                    };

                    if (!string.IsNullOrWhiteSpace(enText) && !string.Equals(jaText, enText, StringComparison.OrdinalIgnoreCase)) {
                        var enExists = await context.Set<Tag>().AnyAsync(t => t.NormalizedText == enNormalized);
                        if (!enExists) {
                            tagsToAdd.Add(new Tag {
                                TagText = enText,
                                NormalizedText = enNormalized,
                                LanguageCode = "en",
                                IsCanonical = true
                            });
                        }
                    }

                    var concept = new TagConcept {
                        Category = "general",
                        CreatedAt = DateTimeOffset.UtcNow,
                        Tags = tagsToAdd
                    };
                    await context.Set<TagConcept>().AddAsync(concept);
                    await context.SaveChangesAsync();
                } else if (!string.IsNullOrWhiteSpace(enText) && !string.Equals(jaText, enText, StringComparison.OrdinalIgnoreCase)) {
                    var hasEnInConcept = existingJa.TagConcept.Tags.Any(t =>
                        string.Equals(t.LanguageCode, "en", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(t.NormalizedText, enNormalized, StringComparison.OrdinalIgnoreCase));

                    if (!hasEnInConcept) {
                        var enExistsElsewhere = await context.Set<Tag>().AnyAsync(t => t.NormalizedText == enNormalized);
                        if (!enExistsElsewhere) {
                            await context.Set<Tag>().AddAsync(new Tag {
                                TagConceptId = existingJa.TagConceptId,
                                TagText = enText,
                                NormalizedText = enNormalized,
                                LanguageCode = "en",
                                IsCanonical = true
                            });
                            await context.SaveChangesAsync();
                        }
                    }
                }
            }
        }
    }

}
