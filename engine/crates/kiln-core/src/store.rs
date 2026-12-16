//! 保存（SQLite 1ファイル）。画像そのものはファイルとして置き、DB にはパスと判定・設定を持つ。

use rusqlite::{Connection, OptionalExtension, params};
use serde::{Deserialize, Serialize};
use thiserror::Error;

#[derive(Debug, Error)]
pub enum StoreError {
    #[error("データベースの操作に失敗しました: {0}")]
    Sql(#[from] rusqlite::Error),
    #[error("ファイルを書き出せませんでした: {0}")]
    Io(#[from] std::io::Error),
    #[error("データベースが、この版より新しい形（{0}）です。MediaShelf と生成エンジンを新しい版にしてください")]
    Newer(i64),
    #[error("設定を読めません（初期値で上書きしないように止めました）: {0}")]
    BrokenSettings(String),
}

pub type Result<T> = std::result::Result<T, StoreError>;

use crate::{prompt::BaseModel, settings::Settings};

/// 最新のスキーマの版（MIGRATIONS の最後の番号）
pub const SCHEMA_VERSION: i64 = 15;

/// まだ見ていない夜なべの回（★を付けた画像も、判定を直した（棄却した・戻した）画像も 1 枚もない回）の id を返す SQL。
/// その回の★のない焼き上がりは、良いとも悪いとも分からないので、夜なべの見込みと分析に数えない。
/// 回の status は見ない（焼いている途中で Kiln を終えると running のまま残るため）
pub const UNSEEN_RUNS: &str = "SELECT r.id FROM runs r WHERE r.explore IS NOT NULL AND NOT EXISTS (
    SELECT 1 FROM images j WHERE j.run_id = r.id AND (j.rating > 0 OR j.marks IS NOT NULL OR (j.auto_verdict IS NOT NULL AND j.verdict <> j.auto_verdict)))";

/// 分析で数えない画像（まだ見ていない夜なべの、★のない焼き上がり）の条件。images は i と呼ぶ。
/// 2026-11-20 に「飽きた」をなくし、★を付けずに「飽きた」を付けた画像も数えるようにした（前に付けた印は [`marks_of`] で読まない）
const UNSEEN_IMAGE: &str = "(i.combo IS NOT NULL AND i.rating = 0 AND i.verdict = 'fired' AND COALESCE(i.run_id IN (SELECT r.id FROM runs r WHERE r.explore IS NOT NULL AND NOT EXISTS (
    SELECT 1 FROM images j WHERE j.run_id = r.id AND (j.rating > 0 OR j.marks IS NOT NULL OR (j.auto_verdict IS NOT NULL AND j.verdict <> j.auto_verdict)))), 0))";

/// 作例: サイトの画面で保存した画像（いまは Civitai だけ）と、その生成情報。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RefImage {
    pub id: i64,
    /// 取ってきたサイト（"civitai"）
    pub source: String,
    /// サイトでの画像の id
    pub source_id: String,
    /// 画像が入っていた投稿の id
    pub post_id: Option<String>,
    /// 元のページ
    pub page_url: String,
    /// 画像フォルダからの場所（例: "refs/civitai/28128026/128374653.png"）
    pub file: String,
    /// 一覧に出す小さい版（画像フォルダからの場所）
    pub thumb: Option<String>,
    pub width: u32,
    pub height: u32,
    pub nsfw_level: String,
    pub author: Option<String>,
    pub base_model: String,
    pub prompt: String,
    pub negative: String,
    /// サイトから読んだ生成情報（シード・サンプラー・使ったモデルなど）
    pub generation: Option<crate::civitai_page::ImageGen>,
    pub saved_at: i64,
    /// お気に入りにした日時（お気に入りでなければ None）
    #[serde(default)]
    pub favorite_at: Option<i64>,
}

/// 作例を足すときの中身。
pub struct NewRef<'a> {
    pub source: &'a str,
    pub source_id: &'a str,
    pub post_id: Option<&'a str>,
    pub page_url: &'a str,
    pub file: &'a str,
    pub thumb: Option<&'a str>,
    pub generation: &'a crate::civitai_page::ImageGen,
    pub saved_at: i64,
}

/// 作例の探し方。
#[derive(Debug, Clone, Default, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct RefQuery {
    /// プロンプト・ネガティブ・作者・生成情報・投稿の題名・説明・タグに含まれる語。空白で区切ると、すべてを含むもの
    pub text: String,
    /// この投稿の画像だけ
    pub post_id: Option<String>,
    /// この投稿者（作例に書かれた名前）の画像だけ
    pub author: Option<String>,
    /// "old" なら保存の古い順。ほかは新しい順
    pub sort: String,
    /// お気に入りだけ
    pub favorite: bool,
}

/// 作例の投稿（Civitai の投稿の題名・説明・タグ・投稿者）。作例を保存したときに取る。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RefPost {
    pub source: String,
    pub post_id: String,
    pub title: String,
    /// 説明（HTML を文字にしたもの）
    pub detail: String,
    pub tags: Vec<String>,
    /// 公開した日時（ISO 8601）
    pub published_at: Option<String>,
    /// 投稿先のモデルの版（モデルの作例として投稿されたとき）
    pub model_version_id: Option<String>,
    /// 投稿者（サイトでのユーザーの id と名前）
    pub author_id: Option<String>,
    pub author: Option<String>,
    /// 情報を取った日時（秒）
    pub fetched_at: i64,
}

/// 作例の投稿者（サイトのアカウント）。作例を保存したときに取る。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RefAccount {
    pub source: String,
    pub user_id: String,
    pub username: String,
    /// アイコンの画像（画像フォルダからの場所）。取れなかった・設定していなければ None
    pub avatar: Option<String>,
    /// サイトでのアイコンの画像のキー（変わったら取り直す）
    pub avatar_key: Option<String>,
    /// 情報を取った日時（秒）
    pub fetched_at: i64,
}

/// 作例の投稿者ごとの数（レシピ帳の作例で、投稿者で絞る）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RefAuthor {
    /// 作例に書かれた名前
    pub author: String,
    pub count: u32,
    /// 最後に保存した日時（秒）
    pub last_saved_at: i64,
    /// 覚えているアカウント（id・アイコン）。まだ取っていなければ None
    pub user_id: Option<String>,
    pub avatar: Option<String>,
}

/// レシピ帳の1件（保存したプロンプト）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Recipe {
    pub id: i64,
    pub name: String,
    /// 本文（品質タグを除いたもの）。`{変数}` や `__ワイルドカード__` を含んでよい
    pub body: String,
    pub base_model: BaseModel,
    pub tags: Vec<String>,
    pub note: String,
    pub rating: u8,
    pub uses: u32,
    pub updated_at: i64,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RecipeInput {
    pub name: String,
    pub body: String,
    pub base_model: BaseModel,
    #[serde(default)]
    pub tags: Vec<String>,
    #[serde(default)]
    pub note: String,
    #[serde(default)]
    pub rating: u8,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Wildcard {
    pub name: String,
    pub items: Vec<String>,
}

fn base_to_str(b: BaseModel) -> String {
    serde_json::to_value(b)
        .ok()
        .and_then(|v| v.as_str().map(str::to_string))
        .unwrap_or_default()
}

fn base_from_str(s: &str) -> BaseModel {
    serde_json::from_value(serde_json::Value::String(s.to_string())).unwrap_or(BaseModel::Sdxl)
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ImageRecord {
    pub id: i64,
    pub run_id: Option<i64>,
    pub path: String,
    /// fired（焼き上がり）/ cracked（ひび割れ）/ bisque（素焼き）
    pub verdict: String,
    pub reasons: Vec<String>,
    pub seed: Option<u64>,
    pub positive: String,
    pub negative: String,
    pub checkpoint: Option<String>,
    pub width: u32,
    pub height: u32,
    pub rating: u8,
    pub created_at: i64,
    /// タガーが推定したタグ（タグ判定を使っていなければ空）
    pub tags: Vec<String>,
    /// アップスケールした画像のパス（していなければ None）
    pub upscaled: Option<String>,
    /// サンプリングの設定（スキーマ v5 より前に焼いた画像では None）
    pub steps: Option<u32>,
    pub cfg: Option<f32>,
    pub sampler: Option<String>,
    pub scheduler: Option<String>,
    /// 使った LoRA の名前
    pub loras: Vec<String>,
    /// 画像を読める LLM によるレビュー（していなければ None）
    pub review: Option<crate::llm::Review>,
    /// img2img で焼いたときの、もとの画像のパスと強さ（txt2img と、スキーマ v12 より前に焼いた画像では None）
    #[serde(default)]
    pub init_image: Option<String>,
    #[serde(default)]
    pub init_denoise: Option<f32>,
    /// 自分で付けた印（★の理由。スキーマ v15 より前・付けていなければ空）
    #[serde(default)]
    pub marks: Vec<String>,
}

/// 素材（モデル・LoRA）を使った回数
#[derive(Debug, Clone, Default, PartialEq, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct MaterialUse {
    /// `usage_key` で作ったキー
    pub key: String,
    /// 焼いた枚数（焼き上がり・ひび割れ・素焼きのすべて）
    pub images: u32,
    /// そのうち焼き上がり
    pub fired: u32,
    /// ろくろの動画の本数
    pub clips: u32,
    /// 最後に使った時刻（UNIX 秒）
    pub last_used: i64,
}

/// 素材の名前から、使った回数のキーを作る（フォルダーと拡張子を除いたファイル名の小文字。区切りは / と \ のどちらでも）
pub fn usage_key(name: &str) -> String {
    let file = name.rsplit(['/', '\\']).next().unwrap_or(name).trim();
    let stem = match file.rfind('.') {
        Some(i) if i > 0 => &file[..i],
        _ => file,
    };
    stem.to_lowercase()
}

#[derive(Debug, Clone, PartialEq)]
pub struct NewImage<'a> {
    pub run_id: Option<i64>,
    pub path: &'a str,
    pub verdict: &'a str,
    pub reasons: &'a [String],
    pub seed: Option<u64>,
    pub positive: &'a str,
    pub negative: &'a str,
    pub checkpoint: Option<&'a str>,
    pub width: u32,
    pub height: u32,
    pub created_at: i64,
    pub tags: Option<&'a [String]>,
    pub steps: Option<u32>,
    pub cfg: Option<f32>,
    pub sampler: Option<&'a str>,
    pub scheduler: Option<&'a str>,
    /// 使った LoRA の名前
    pub loras: &'a [String],
    /// img2img のもとの画像のパスと強さ（txt2img なら None）
    pub init_image: Option<(&'a str, f32)>,
}

/// キャラクターシート: 同じキャラクターを焼くときに毎回使う見た目のタグと LoRA。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Character {
    pub id: i64,
    pub name: String,
    pub base_model: BaseModel,
    /// 見た目のタグ（髪・目・服など）。本文の先頭に足す
    pub tags: String,
    pub loras: Vec<crate::workflow::LoraSpec>,
    /// 決まったモデルがあれば
    pub checkpoint: Option<String>,
    pub note: String,
    pub updated_at: i64,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CharacterInput {
    pub name: String,
    pub base_model: BaseModel,
    pub tags: String,
    #[serde(default)]
    pub loras: Vec<crate::workflow::LoraSpec>,
    #[serde(default)]
    pub checkpoint: Option<String>,
    #[serde(default)]
    pub note: String,
}

/// 焼成キューの1件。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QueueItem {
    pub id: i64,
    pub label: String,
    pub target: u32,
    /// pending（待ち）/ running / done / gave_up / cancelled / error
    pub status: String,
    /// この時刻（UNIX 秒）より前には始めない。None なら順番が来しだい
    pub scheduled_at: Option<i64>,
    pub run_id: Option<i64>,
    pub message: Option<String>,
    pub created_at: i64,
    /// fire（焼成）/ rokuro（ろくろ。run_id はろくろの仕事の id）
    #[serde(default = "fire_kind")]
    pub kind: String,
}

fn fire_kind() -> String {
    "fire".into()
}

/// 試し焼き（X/Y 比較）の1回分。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct XyRecord {
    pub id: i64,
    pub plan: crate::xy::XyPlan,
    /// running / done / cancelled / error
    pub status: String,
    pub created_at: i64,
    pub cells: Vec<XyCellRecord>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct XyCellRecord {
    pub xi: usize,
    pub yi: usize,
    pub path: Option<String>,
    pub error: Option<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "snake_case")]
pub enum ImageFilter {
    #[default]
    All,
    Fired,
    Rejected,
}

impl ImageFilter {
    /// 判定で絞る SQL 片（固定の文字列。利用者の入力は入れない）。
    fn sql(self) -> &'static str {
        match self {
            ImageFilter::All => "file_deleted = 0",
            ImageFilter::Fired => "file_deleted = 0 AND verdict = 'fired'",
            ImageFilter::Rejected => "file_deleted = 0 AND verdict IN ('cracked', 'bisque')",
        }
    }
}

/// 窯出しのタブ: 焼いた画像（判定ごと）と作例（保存した Civitai の画像）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "snake_case")]
pub enum OutFilter {
    /// 焼き上がり
    #[default]
    Fired,
    /// ひび割れ・素焼き
    Rejected,
    /// 作例
    Refs,
    /// 焼き上がりと作例（ひび割れ・素焼きは入れない）
    All,
}

impl OutFilter {
    /// 並べる焼いた画像（作例だけなら None）。
    pub fn images(self) -> Option<ImageFilter> {
        match self {
            OutFilter::Fired | OutFilter::All => Some(ImageFilter::Fired),
            OutFilter::Rejected => Some(ImageFilter::Rejected),
            OutFilter::Refs => None,
        }
    }

    /// 作例も並べるか。
    pub fn refs(self) -> bool {
        matches!(self, OutFilter::Refs | OutFilter::All)
    }
}

/// 窯出しの絞り込み（作例も入れたもの）: タブ、タグ（すべて含むもの）、日（焼いた日・保存した日。この PC の時刻）。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct OutQuery {
    pub filter: OutFilter,
    pub tags: Vec<String>,
    pub day: Option<String>,
    /// ★で絞る（[`stars_sql`]。いくつでも選べ、空ならすべて）。絞るときは作例（★がない）を並べない
    #[serde(deserialize_with = "de_stars")]
    pub stars: Vec<i64>,
}

/// 分析の LoRA の、★ごとの画像の 1 段（2026-11-20）。
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LoraShotRow {
    /// 6 = 神、1〜5 = その★、0 = ★なし（焼き上がり）、-1 = 棄却（ひび割れ・素焼きで★なし）
    pub star: i64,
    /// その★の枚数（画像のファイルがあるもの）
    pub count: u32,
    /// 新しい順に、頼まれた位置から頼まれた枚数
    pub images: Vec<ImageRecord>,
}

/// 分析の LoRA の、★ごとの画像（`Store::lora_shots`）。
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LoraShots {
    /// 神・★5〜★1・★なし・棄却の順（画像のない★は入れない）
    pub rows: Vec<LoraShotRow>,
    /// その LoRA で焼いたが、画像のファイルを消したもの（並べない。傾向の枚数には入っている）
    pub missing: u32,
}

/// 窯出しに並べる 1 件（焼いた画像か作例）。
#[derive(Debug, Clone, Serialize)]
#[serde(tag = "kind", rename_all = "camelCase")]
pub enum OutItem {
    Image(ImageRecord),
    Ref(RefImage),
}

impl OutItem {
    /// 並べる日時（焼いた画像は焼いた日時、作例は保存した日時）。
    pub fn at(&self) -> i64 {
        match self {
            OutItem::Image(i) => i.created_at,
            OutItem::Ref(r) => r.saved_at,
        }
    }
}

/// 窯出しの絞り込み: 判定、タグ（すべて含むもの）、焼いた日（この PC の時刻で "YYYY-MM-DD"）。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct ImageQuery {
    pub filter: ImageFilter,
    pub tags: Vec<String>,
    pub day: Option<String>,
    /// ★で絞る（[`stars_sql`]。いくつでも選べ、空ならすべて）
    #[serde(deserialize_with = "de_stars")]
    pub stars: Vec<i64>,
}

/// ★の絞り込みを読む: 並び（いくつでも。2026-11-20 から）・数 1 つ（前の形）・null（すべて）のどれでも受ける
fn de_stars<'de, D: serde::Deserializer<'de>>(d: D) -> std::result::Result<Vec<i64>, D::Error> {
    #[derive(Deserialize)]
    #[serde(untagged)]
    enum Stars {
        Many(Vec<i64>),
        One(i64),
    }
    Ok(match Option::<Stars>::deserialize(d)? {
        None => Vec::new(),
        Some(Stars::One(n)) => vec![n],
        Some(Stars::Many(v)) => v,
    })
}

/// ★で絞る SQL 片（数だけを入れる。利用者の文字は入れない）。選んだ★のどれかに当たるもの（いくつでも）。
/// 空: すべて、0: ★なし、1〜5: ★n のみ（ほかの★と神は入らない）、6 以上: 神のみ
fn stars_sql(stars: &[i64]) -> String {
    use crate::explore::GOD;
    let mut conds: Vec<String> = Vec::new();
    for &n in stars {
        let c = if n <= 0 {
            "rating = 0".to_string()
        } else if n >= GOD {
            format!("rating >= {GOD}")
        } else {
            format!("rating = {n}")
        };
        if !conds.contains(&c) {
            conds.push(c);
        }
    }
    if conds.is_empty() { String::new() } else { format!(" AND ({})", conds.join(" OR ")) }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TagCount {
    pub tag: String,
    pub count: u32,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DayCount {
    /// "YYYY-MM-DD"（この PC の時刻）
    pub day: String,
    pub count: u32,
}

/// 絞り込みの候補: 今の条件で多いタグと、画像のある日。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ImageFacets {
    /// 今の条件（判定・日・選んだタグ）の画像に多いタグ。選んだタグは除く。多い順
    pub tags: Vec<TagCount>,
    /// 今の条件（判定・選んだタグ）の画像がある日。新しい順
    pub days: Vec<DayCount>,
}

/// 画像のタグ: 焼いたときのプロンプトのタグと、タガーが推定したタグ。品質タグ（masterpiece など）は除く。
pub fn image_tag_set(positive: &str, tagger: &[String]) -> Vec<String> {
    let positive = break_as_comma(positive);
    let mut out: Vec<String> = Vec::new();
    for t in crate::prompt::split_tags(&positive)
        .into_iter()
        .chain(tagger.iter().map(|t| crate::prompt::normalize_tag(t)))
    {
        // BREAK は A1111 の区切り（タグではない）
        if !t.is_empty() && t != "break" && !crate::llm::is_quality_tag(&t) && !out.contains(&t) {
            out.push(t);
        }
    }
    out
}

/// A1111 の BREAK（大文字の単語。プロンプトの区切り）をカンマにする（「rain BREAK umbrella」を 2 つのタグにする）。
fn break_as_comma(s: &str) -> std::borrow::Cow<'_, str> {
    if !s.contains("BREAK") {
        return std::borrow::Cow::Borrowed(s);
    }
    let b = s.as_bytes();
    let edge = |c: u8| matches!(c, b' ' | b'\t' | b'\n' | b'\r' | b',');
    let mut out = String::with_capacity(s.len());
    let (mut from, mut last) = (0, 0);
    while let Some(pos) = s[from..].find("BREAK") {
        let start = from + pos;
        let end = start + "BREAK".len();
        if (start == 0 || edge(b[start - 1])) && (end == b.len() || edge(b[end])) {
            out.push_str(&s[last..start]);
            out.push(',');
            last = end;
        }
        from = end;
    }
    out.push_str(&s[last..]);
    std::borrow::Cow::Owned(out)
}

/// 絞り込みに使うタグ（書き方をそろえ、空のものは除く）。
fn wanted_tags(tags: &[String]) -> Vec<String> {
    tags.iter()
        .map(|t| crate::prompt::normalize_tag(t))
        .filter(|t| !t.is_empty())
        .collect()
}

/// 1 件ごとの（タグ, 日）から、絞り込みの候補を数える。選んだタグをすべて含むものだけを数え、
/// 日の一覧は日で絞る前のもの、タグの一覧は日でも絞ったもの（選んだタグは除く）。
fn facets_of(rows: &[(Vec<String>, String)], tags: &[String], day: Option<&str>, max_tags: usize) -> ImageFacets {
    let want = wanted_tags(tags);
    let day = day.filter(|d| valid_day(d));
    let mut tag_counts: std::collections::HashMap<String, u32> = std::collections::HashMap::new();
    let mut day_counts: std::collections::BTreeMap<String, u32> = std::collections::BTreeMap::new();
    for (tags, d) in rows {
        if !want.iter().all(|w| tags.contains(w)) {
            continue;
        }
        *day_counts.entry(d.clone()).or_default() += 1;
        if day.is_none_or(|x| x == d) {
            for t in tags.iter().filter(|t| !want.contains(t)) {
                *tag_counts.entry(t.clone()).or_default() += 1;
            }
        }
    }
    let mut tags: Vec<TagCount> = tag_counts
        .into_iter()
        .map(|(tag, count)| TagCount { tag, count })
        .collect();
    tags.sort_by(|a, b| b.count.cmp(&a.count).then_with(|| a.tag.cmp(&b.tag)));
    tags.truncate(max_tags);
    let days = day_counts
        .into_iter()
        .rev()
        .map(|(day, count)| DayCount { day, count })
        .collect();
    ImageFacets { tags, days }
}

/// "YYYY-MM-DD" の形か（SQL に渡す前に確かめる）。
fn valid_day(d: &str) -> bool {
    d.len() == 10
        && d.chars().enumerate().all(|(i, c)| {
            if i == 4 || i == 7 {
                c == '-'
            } else {
                c.is_ascii_digit()
            }
        })
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Counts {
    pub fired: u32,
    pub cracked: u32,
    pub bisque: u32,
}

/// スキーマの変更。番号の順に当て、1つずつ（変更とバージョンの書き換えを同じトランザクションで）確定させる。
/// 途中で失敗しても、次の起動ではその続きからやり直せる（同じ列を二重に足そうとして起動できなくなることがない）。
const MIGRATIONS: &[(i64, &str)] = &[
    // v1: 画像と焼成の記録
    (
        1,
        "CREATE TABLE runs (
    id INTEGER PRIMARY KEY,
    prompt TEXT NOT NULL,
    target INTEGER NOT NULL,
    max_attempts INTEGER NOT NULL,
    status TEXT NOT NULL DEFAULT 'running',
    fired INTEGER NOT NULL DEFAULT 0,
    cracked INTEGER NOT NULL DEFAULT 0,
    bisque INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL,
    finished_at INTEGER
    );
    CREATE TABLE images (
    id INTEGER PRIMARY KEY,
    run_id INTEGER REFERENCES runs(id),
    path TEXT NOT NULL UNIQUE,
    verdict TEXT NOT NULL,
    reasons TEXT NOT NULL DEFAULT '[]',
    seed INTEGER,
    positive TEXT NOT NULL DEFAULT '',
    negative TEXT NOT NULL DEFAULT '',
    checkpoint TEXT,
    width INTEGER NOT NULL DEFAULT 0,
    height INTEGER NOT NULL DEFAULT 0,
    rating INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL
    );
    CREATE INDEX images_verdict ON images(verdict, created_at);",
    ),
    // v2: 設定・レシピ帳・ワイルドカード
    (
        2,
        "CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
    CREATE TABLE recipes (
    id INTEGER PRIMARY KEY,
    name TEXT NOT NULL,
    body TEXT NOT NULL,
    base_model TEXT NOT NULL,
    tags TEXT NOT NULL DEFAULT '[]',
    note TEXT NOT NULL DEFAULT '',
    rating INTEGER NOT NULL DEFAULT 0,
    uses INTEGER NOT NULL DEFAULT 0,
    updated_at INTEGER NOT NULL
    );
    CREATE TABLE wildcards (name TEXT PRIMARY KEY, items TEXT NOT NULL);",
    ),
    // v3: 品質ゲートが最初に出した判定。手で直した結果との違いが、破綻判定の学習データになる
    (
        3,
        "ALTER TABLE images ADD COLUMN auto_verdict TEXT;
    UPDATE images SET auto_verdict = verdict;",
    ),
    // v4: タガーが推定したタグ。破綻スコアの学習と、あとからの検索に使う
    (4, "ALTER TABLE images ADD COLUMN tags TEXT;"),
    // v5: 傾向分析のためのサンプリング設定、アップスケール結果、試し焼き（X/Y 比較）
    (
        5,
        "ALTER TABLE images ADD COLUMN steps INTEGER;
    ALTER TABLE images ADD COLUMN cfg REAL;
    ALTER TABLE images ADD COLUMN sampler TEXT;
    ALTER TABLE images ADD COLUMN scheduler TEXT;
    ALTER TABLE images ADD COLUMN loras TEXT;
    ALTER TABLE images ADD COLUMN upscaled TEXT;
    CREATE TABLE xy_runs (
    id INTEGER PRIMARY KEY,
    plan TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'running',
    created_at INTEGER NOT NULL
    );
    CREATE TABLE xy_cells (
    xy_id INTEGER NOT NULL REFERENCES xy_runs(id) ON DELETE CASCADE,
    xi INTEGER NOT NULL,
    yi INTEGER NOT NULL,
    path TEXT,
    error TEXT,
    PRIMARY KEY (xy_id, xi, yi)
    );",
    ),
    // v6: 読み込んだ自作ワークフロー（API 形式の JSON）
    (
        6,
        "CREATE TABLE IF NOT EXISTS workflows (
    id INTEGER PRIMARY KEY,
    name TEXT NOT NULL UNIQUE,
    json TEXT NOT NULL,
    created_at INTEGER NOT NULL
    );",
    ),
    // v7: 画像を読める LLM によるレビュー
    (7, "ALTER TABLE images ADD COLUMN review TEXT;"),
    // v8: 焼成キュー（予約焼成を含む）。request は焼成の依頼（JSON）をそのまま持つ
    (
        8,
        "CREATE TABLE queue (
    id INTEGER PRIMARY KEY,
    position INTEGER NOT NULL,
    label TEXT NOT NULL,
    target INTEGER NOT NULL,
    request TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'pending',
    scheduled_at INTEGER,
    run_id INTEGER,
    message TEXT,
    created_at INTEGER NOT NULL
    );",
    ),
    // v9: ファイルを消した画像（記録は破綻判定の学習と傾向分析のために残す）と、キャラクターシート
    (
        9,
        "ALTER TABLE images ADD COLUMN file_deleted INTEGER NOT NULL DEFAULT 0;
    CREATE TABLE characters (
    id INTEGER PRIMARY KEY,
    name TEXT NOT NULL,
    base_model TEXT NOT NULL,
    tags TEXT NOT NULL,
    loras TEXT NOT NULL DEFAULT '[]',
    checkpoint TEXT,
    note TEXT NOT NULL DEFAULT '',
    updated_at INTEGER NOT NULL
    );",
    ),
    // v10: 作例（サイトの画面で保存した Civitai の画像と、その生成情報）。file・thumb は画像フォルダからの場所
    (
        10,
        "CREATE TABLE refs (
    id INTEGER PRIMARY KEY,
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    post_id TEXT,
    page_url TEXT NOT NULL,
    file TEXT NOT NULL,
    thumb TEXT,
    width INTEGER NOT NULL DEFAULT 0,
    height INTEGER NOT NULL DEFAULT 0,
    nsfw_level TEXT NOT NULL DEFAULT '',
    author TEXT,
    base_model TEXT NOT NULL DEFAULT '',
    prompt TEXT NOT NULL DEFAULT '',
    negative TEXT NOT NULL DEFAULT '',
    gen TEXT NOT NULL DEFAULT 'null',
    saved_at INTEGER NOT NULL,
    UNIQUE (source, source_id)
    );
    CREATE INDEX refs_post ON refs(source, post_id);
    CREATE INDEX refs_saved ON refs(saved_at);",
    ),
    // v11: 作例の投稿（題名・説明・タグ・投稿者）と投稿者のアカウント（名前・アイコン）、作例のお気に入り。avatar は画像フォルダからの場所
    (
        11,
        "CREATE TABLE ref_posts (
    source TEXT NOT NULL,
    post_id TEXT NOT NULL,
    title TEXT NOT NULL DEFAULT '',
    detail TEXT NOT NULL DEFAULT '',
    tags TEXT NOT NULL DEFAULT '[]',
    published_at TEXT,
    model_version_id TEXT,
    author_id TEXT,
    author TEXT,
    fetched_at INTEGER NOT NULL,
    PRIMARY KEY (source, post_id)
    );
    CREATE TABLE ref_accounts (
    source TEXT NOT NULL,
    user_id TEXT NOT NULL,
    username TEXT NOT NULL,
    avatar TEXT,
    avatar_key TEXT,
    fetched_at INTEGER NOT NULL,
    PRIMARY KEY (source, user_id)
    );
    CREATE INDEX ref_accounts_name ON ref_accounts(source, username);
    CREATE INDEX refs_author ON refs(source, author);
    ALTER TABLE refs ADD COLUMN favorite_at INTEGER;",
    ),
    // v12: img2img で焼いた画像の、もとの画像と強さ（「同じ設定で再生成」で同じ画像から焼くため）
    (
        12,
        "ALTER TABLE images ADD COLUMN init_image TEXT;
    ALTER TABLE images ADD COLUMN init_denoise REAL;",
    ),
    // v13: ろくろ（画像から動画）。キューの種類（fire・rokuro）、ろくろの仕事、挽いた動画
    (
        13,
        "ALTER TABLE queue ADD COLUMN kind TEXT NOT NULL DEFAULT 'fire';
    CREATE TABLE rokuro_jobs (
    id INTEGER PRIMARY KEY,
    label TEXT NOT NULL,
    request TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'running',
    shaped INTEGER NOT NULL DEFAULT 0,
    slumped INTEGER NOT NULL DEFAULT 0,
    failed INTEGER NOT NULL DEFAULT 0,
    message TEXT,
    created_at INTEGER NOT NULL,
    finished_at INTEGER
    );
    CREATE TABLE clips (
    id INTEGER PRIMARY KEY,
    job_id INTEGER,
    source_kind TEXT NOT NULL,
    source_id INTEGER,
    source_path TEXT,
    parent_clip_id INTEGER,
    path TEXT NOT NULL,
    thumb_path TEXT,
    last_frame_path TEXT,
    width INTEGER NOT NULL,
    height INTEGER NOT NULL,
    frames INTEGER NOT NULL,
    fps INTEGER NOT NULL,
    tier TEXT NOT NULL,
    model TEXT,
    motion TEXT NOT NULL,
    negative TEXT,
    seed INTEGER,
    steps INTEGER,
    cfg REAL,
    fast INTEGER NOT NULL DEFAULT 0,
    segments INTEGER NOT NULL DEFAULT 1,
    verdict TEXT NOT NULL,
    reasons TEXT NOT NULL DEFAULT '[]',
    metrics TEXT,
    gate_verdict TEXT NOT NULL,
    adopted INTEGER NOT NULL DEFAULT 0,
    rating INTEGER NOT NULL DEFAULT 0,
    elapsed_ms INTEGER,
    file_deleted INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL
    );
    CREATE INDEX clips_source ON clips(source_kind, source_id);
    CREATE INDEX clips_job ON clips(job_id);",
    ),
    // v14: 夜なべ。焼成の夜なべの設定と、もとの焼き方（runs.explore）、1 枚ごとの組み合わせ（images.combo）
    (
        14,
        "ALTER TABLE runs ADD COLUMN explore TEXT;
    ALTER TABLE images ADD COLUMN combo TEXT;",
    ),
    // v15: 自分で付ける印（★の理由。2026-11-20 までは「飽きた」も。JSON の文字列の並び。なければ NULL）
    (15, "ALTER TABLE images ADD COLUMN marks TEXT;"),
];

/// 夜なべの 1 回（一覧に出す）。
#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ExploreRun {
    pub run_id: i64,
    /// 本文（夜なべの言葉を入れる前）
    pub prompt: String,
    pub status: String,
    pub created_at: i64,
    pub finished_at: Option<i64>,
    pub images: u32,
    pub fired: u32,
    pub cracked: u32,
    /// ★を付けた枚数
    pub rated: u32,
    /// ★のない焼き上がりの枚数（夜なべのチェックの「まだ★のないものだけ」と同じ）。0 なら評価済み。
    /// 2026-11-20 に「飽きた」をなくし、印（★の理由・前の「飽きた」）は見ないようにした
    #[serde(default)]
    pub left: u32,
    /// 夜なべの設定ともとの焼き方（JSON。画面がそのまま読む）
    pub explore: String,
}

/// 夜なべで焼いた 1 枚（朝に見るとき）。
#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ExploreImage {
    pub id: i64,
    pub run_id: i64,
    pub path: String,
    pub verdict: String,
    pub rating: i64,
    pub positive: String,
    pub combo: crate::explore::Combo,
    pub created_at: i64,
    /// 自分で付けた印（★の理由）
    pub marks: Vec<String>,
}

/// 2026-11-20 になくした「飽きた」の印。前の版で付けたものは DB に残してあるが、読むときに捨てる
/// （画面・夜なべの学び・数え方のどこにも出さない。その画像の印を付け直すと消える）
const OLD_BORED: &str = "飽きた";

/// 印（JSON）を読む。なければ空。前の版の「飽きた」は捨てる
fn marks_of(v: Option<String>) -> Vec<String> {
    let mut m: Vec<String> = v.and_then(|t| serde_json::from_str(&t).ok()).unwrap_or_default();
    m.retain(|x| x != OLD_BORED);
    m
}

pub struct Store {
    pub(crate) conn: Connection,
}

impl Store {
    pub fn open(path: &std::path::Path) -> Result<Self> {
        let s = Self {
            conn: Connection::open(path)?,
        };
        // MediaShelf（C#）からも同時に開くので、読みと書きがぶつからない WAL にする（1 度でファイルに残る）
        s.conn.busy_timeout(std::time::Duration::from_secs(5))?;
        s.conn.query_row("PRAGMA journal_mode = WAL", [], |_| Ok(()))?;
        s.migrate()?;
        Ok(s)
    }

    pub fn open_in_memory() -> Result<Self> {
        let s = Self {
            conn: Connection::open_in_memory()?,
        };
        s.migrate()?;
        Ok(s)
    }

    fn migrate(&self) -> Result<()> {
        self.migrate_to(SCHEMA_VERSION)
    }

    /// `target` 版まで当てる（テストで途中の版の DB を作るためにも使う）。
    fn migrate_to(&self, target: i64) -> Result<()> {
        let read = || self.conn.query_row("PRAGMA user_version", [], |r| r.get::<_, i64>(0));
        let version = read()?;
        if version > SCHEMA_VERSION {
            return Err(StoreError::Newer(version));
        }
        for (v, sql) in MIGRATIONS
            .iter()
            .filter(|(v, _)| *v > version && *v <= target)
        {
            // 書く権利を取ってから版を見直す（同時に開いた相手が、もう当てていることがある）
            self.conn.execute_batch("BEGIN IMMEDIATE;")?;
            let apply = || -> Result<()> {
                if read()? < *v {
                    self.conn.execute_batch(&format!("{sql}\nPRAGMA user_version = {v};"))?;
                }
                Ok(self.conn.execute_batch("COMMIT;")?)
            };
            apply().inspect_err(|_| {
                let _ = self.conn.execute_batch("ROLLBACK;");
            })?;
        }
        Ok(())
    }

    pub fn create_run(
        &self,
        prompt: &str,
        target: u32,
        max_attempts: u32,
        now: i64,
    ) -> Result<i64> {
        self.conn.execute(
            "INSERT INTO runs (prompt, target, max_attempts, created_at) VALUES (?1, ?2, ?3, ?4)",
            params![prompt, target, max_attempts, now],
        )?;
        Ok(self.conn.last_insert_rowid())
    }

    /// 夜なべの設定ともとの焼き方を残す（JSON）
    pub fn set_run_explore(&self, id: i64, json: &str) -> Result<()> {
        self.conn.execute("UPDATE runs SET explore = ?2 WHERE id = ?1", params![id, json])?;
        Ok(())
    }

    /// 1 枚に使った夜なべの組み合わせを残す
    pub fn set_image_combo(&self, id: i64, combo: &crate::explore::Combo) -> Result<()> {
        let json = serde_json::to_string(combo).unwrap_or_default();
        self.conn.execute("UPDATE images SET combo = ?2 WHERE id = ?1", params![id, json])?;
        Ok(())
    }

    /// 夜なべの一覧（新しい順）
    pub fn explore_runs(&self) -> Result<Vec<ExploreRun>> {
        let mut stmt = self.conn.prepare(
            "SELECT r.id, r.prompt, r.status, r.created_at, r.finished_at, r.explore,
                    COUNT(i.id),
                    COALESCE(SUM(i.verdict = 'fired'), 0),
                    COALESCE(SUM(i.verdict = 'cracked'), 0),
                    COALESCE(SUM(i.rating > 0), 0),
                    COALESCE(SUM(i.verdict = 'fired' AND i.rating = 0), 0)
             FROM runs r LEFT JOIN images i ON i.run_id = r.id AND i.combo IS NOT NULL AND i.reasons NOT LIKE '%生成に失敗%'
             WHERE r.explore IS NOT NULL
             GROUP BY r.id ORDER BY r.created_at DESC, r.id DESC",
        )?;
        let rows = stmt.query_map([], |r| {
            Ok(ExploreRun {
                run_id: r.get(0)?,
                prompt: r.get(1)?,
                status: r.get(2)?,
                created_at: r.get(3)?,
                finished_at: r.get(4)?,
                explore: r.get(5)?,
                images: r.get(6)?,
                fired: r.get(7)?,
                cracked: r.get(8)?,
                rated: r.get(9)?,
                left: r.get(10)?,
            })
        })?;
        rows.collect::<std::result::Result<Vec<_>, _>>().map_err(Into::into)
    }

    /// 夜なべで焼いた画像（run_id を決めればその回だけ。生成に失敗したもの・ファイルを消したものは除く）。古い順
    pub fn explore_images(&self, run_id: Option<i64>) -> Result<Vec<ExploreImage>> {
        let mut stmt = self.conn.prepare(
            "SELECT id, run_id, path, verdict, rating, positive, combo, created_at, marks FROM images
             WHERE combo IS NOT NULL AND reasons NOT LIKE '%生成に失敗%' AND file_deleted = 0 AND (?1 IS NULL OR run_id = ?1)
             ORDER BY created_at, id",
        )?;
        let rows = stmt.query_map(params![run_id], |r| {
            let combo: String = r.get(6)?;
            Ok(ExploreImage {
                id: r.get(0)?,
                run_id: r.get(1)?,
                path: r.get(2)?,
                verdict: r.get(3)?,
                rating: r.get(4)?,
                positive: r.get(5)?,
                combo: serde_json::from_str(&combo).unwrap_or_default(),
                created_at: r.get(7)?,
                marks: marks_of(r.get(8)?),
            })
        })?;
        rows.collect::<std::result::Result<Vec<_>, _>>().map_err(Into::into)
    }

    /// 夜なべの結果（学ぶ・数える）。ファイルを消したものも、★と判定は残っているので使う。
    /// reviewed は、その回を見たか（[`UNSEEN_RUNS`] に入らない）
    pub fn explore_outcomes(&self, run_id: Option<i64>) -> Result<Vec<crate::explore::Outcome>> {
        let sql = format!(
            "SELECT i.combo, i.rating, i.verdict, COALESCE(i.run_id NOT IN ({UNSEEN_RUNS}), 1), i.marks FROM images i
             WHERE i.combo IS NOT NULL AND i.reasons NOT LIKE '%生成に失敗%' AND (?1 IS NULL OR i.run_id = ?1)"
        );
        let mut stmt = self.conn.prepare(&sql)?;
        let rows = stmt.query_map(params![run_id], |r| {
            let combo: String = r.get(0)?;
            Ok(crate::explore::Outcome {
                combo: serde_json::from_str(&combo).unwrap_or_default(),
                rating: r.get(1)?,
                verdict: r.get(2)?,
                reviewed: r.get(3)?,
                marks: marks_of(r.get(4)?),
            })
        })?;
        rows.collect::<std::result::Result<Vec<_>, _>>().map_err(Into::into)
    }

    pub fn finish_run(&self, id: i64, status: &str, c: Counts, now: i64) -> Result<()> {
        self.conn.execute(
            "UPDATE runs SET status = ?2, fired = ?3, cracked = ?4, bisque = ?5, finished_at = ?6 WHERE id = ?1",
            params![id, status, c.fired, c.cracked, c.bisque, now],
        )?;
        Ok(())
    }

    pub fn add_image(&self, img: &NewImage) -> Result<i64> {
        self.conn.execute(
            "INSERT INTO images (run_id, path, verdict, reasons, seed, positive, negative, checkpoint, width, height, created_at, auto_verdict, tags,
                                 steps, cfg, sampler, scheduler, loras, init_image, init_denoise)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?3, ?12, ?13, ?14, ?15, ?16, ?17, ?18, ?19)",
            params![
                img.run_id,
                img.path,
                img.verdict,
                serde_json::to_string(img.reasons).unwrap_or_else(|_| "[]".into()),
                img.seed.map(|s| s as i64),
                img.positive,
                img.negative,
                img.checkpoint,
                img.width,
                img.height,
                img.created_at,
                img.tags.map(|t| serde_json::to_string(t).unwrap_or_else(|_| "[]".into())),
                img.steps,
                img.cfg.map(f64::from),
                img.sampler,
                img.scheduler,
                serde_json::to_string(img.loras).unwrap_or_else(|_| "[]".into()),
                img.init_image.map(|(p, _)| p),
                img.init_image.map(|(_, d)| f64::from(d))
            ],
        )?;
        Ok(self.conn.last_insert_rowid())
    }

    pub fn list_images(
        &self,
        filter: ImageFilter,
        limit: u32,
        offset: u32,
    ) -> Result<Vec<ImageRecord>> {
        let cond = match filter {
            ImageFilter::All => "file_deleted = 0 AND ?3 = ?3",
            ImageFilter::Fired => "file_deleted = 0 AND verdict = 'fired' AND ?3 = ?3",
            ImageFilter::Rejected => {
                "file_deleted = 0 AND verdict IN ('cracked', 'bisque') AND ?3 = ?3"
            }
        };
        self.list_images_where(cond, 0, limit, offset)
    }

    /// `cond` は固定の SQL 片（利用者の入力を入れない）。`?3` に `arg` が入る。
    fn list_images_where(
        &self,
        cond: &str,
        arg: impl rusqlite::ToSql,
        limit: u32,
        offset: u32,
    ) -> Result<Vec<ImageRecord>> {
        let sql = format!(
            "SELECT id, run_id, path, verdict, reasons, seed, positive, negative, checkpoint, width, height, rating, created_at, tags, upscaled,
                    steps, cfg, sampler, scheduler, loras, review, init_image, init_denoise, marks
             FROM images WHERE {cond} ORDER BY created_at DESC, id DESC LIMIT ?1 OFFSET ?2"
        );
        let mut stmt = self.conn.prepare(&sql)?;
        let rows = stmt.query_map(params![limit, offset, arg], |r| {
            let reasons: String = r.get(4)?;
            let seed: Option<i64> = r.get(5)?;
            Ok(ImageRecord {
                id: r.get(0)?,
                run_id: r.get(1)?,
                path: r.get(2)?,
                verdict: r.get(3)?,
                reasons: serde_json::from_str(&reasons).unwrap_or_default(),
                seed: seed.map(|s| s as u64),
                positive: r.get(6)?,
                negative: r.get(7)?,
                checkpoint: r.get(8)?,
                width: r.get(9)?,
                height: r.get(10)?,
                rating: r.get(11)?,
                created_at: r.get(12)?,
                tags: r
                    .get::<_, Option<String>>(13)?
                    .and_then(|t| serde_json::from_str(&t).ok())
                    .unwrap_or_default(),
                upscaled: r.get(14)?,
                steps: r.get(15)?,
                cfg: r.get::<_, Option<f64>>(16)?.map(|c| c as f32),
                sampler: r.get(17)?,
                scheduler: r.get(18)?,
                loras: r
                    .get::<_, Option<String>>(19)?
                    .and_then(|t| serde_json::from_str(&t).ok())
                    .unwrap_or_default(),
                review: r
                    .get::<_, Option<String>>(20)?
                    .and_then(|t| serde_json::from_str(&t).ok()),
                init_image: r.get(21)?,
                init_denoise: r.get::<_, Option<f64>>(22)?.map(|d| d as f32),
                marks: marks_of(r.get(23)?),
            })
        })?;
        Ok(rows.collect::<std::result::Result<_, _>>()?)
    }

    /// 絞り込んだ画像（新しい順）。タグは焼いたときのプロンプトとタガーのタグから探し、選んだタグをすべて含むものだけ。
    pub fn query_images(
        &self,
        q: &ImageQuery,
        limit: u32,
        offset: u32,
    ) -> Result<Vec<ImageRecord>> {
        let day = q.day.as_deref().filter(|d| valid_day(d));
        let stars = stars_sql(&q.stars);
        let cond = if day.is_some() {
            format!(
                "{}{stars} AND date(created_at, 'unixepoch', 'localtime') = ?3",
                q.filter.sql()
            )
        } else {
            format!("{}{stars} AND ?3 = ?3", q.filter.sql())
        };
        let want: Vec<String> = q
            .tags
            .iter()
            .map(|t| crate::prompt::normalize_tag(t))
            .filter(|t| !t.is_empty())
            .collect();
        if want.is_empty() {
            return self.list_images_where(&cond, day.unwrap_or(""), limit, offset);
        }
        // タグはプロンプトの文字列から読むため、条件に合うものを読んでから絞る
        let all = self.list_images_where(&cond, day.unwrap_or(""), u32::MAX, 0)?;
        Ok(all
            .into_iter()
            .filter(|img| {
                let have = image_tag_set(&img.positive, &img.tags);
                want.iter().all(|w| have.contains(w))
            })
            .skip(offset as usize)
            .take(limit as usize)
            .collect())
    }

    /// 絞り込みの候補（多いタグと、画像のある日）。タグは上位 `max_tags` 件まで。
    pub fn image_facets(&self, q: &ImageQuery, max_tags: usize) -> Result<ImageFacets> {
        let rows = self.image_facet_rows(q.filter, &q.stars)?;
        Ok(facets_of(&rows, &q.tags, q.day.as_deref(), max_tags))
    }

    /// 焼いた画像ごとの（タグ, 焼いた日）。
    fn image_facet_rows(&self, filter: ImageFilter, stars: &[i64]) -> Result<Vec<(Vec<String>, String)>> {
        let sql = format!(
            "SELECT positive, tags, date(created_at, 'unixepoch', 'localtime') FROM images WHERE {}{}",
            filter.sql(),
            stars_sql(stars)
        );
        let mut stmt = self.conn.prepare(&sql)?;
        let rows = stmt
            .query_map([], |r| {
                let positive: String = r.get(0)?;
                let tagger: Vec<String> = r
                    .get::<_, Option<String>>(1)?
                    .and_then(|t| serde_json::from_str(&t).ok())
                    .unwrap_or_default();
                Ok((
                    image_tag_set(&positive, &tagger),
                    r.get::<_, Option<String>>(2)?.unwrap_or_default(),
                ))
            })?
            .collect::<std::result::Result<_, _>>()?;
        Ok(rows)
    }

    /// 作例ごとの（タグ, 保存した日）。タグは作例のプロンプトから（焼いた画像と同じ数え方）。
    fn ref_facet_rows(&self) -> Result<Vec<(Vec<String>, String)>> {
        let mut stmt = self
            .conn
            .prepare("SELECT prompt, date(saved_at, 'unixepoch', 'localtime') FROM refs")?;
        let rows = stmt
            .query_map([], |r| {
                let prompt: String = r.get(0)?;
                Ok((
                    image_tag_set(&prompt, &[]),
                    r.get::<_, Option<String>>(1)?.unwrap_or_default(),
                ))
            })?
            .collect::<std::result::Result<_, _>>()?;
        Ok(rows)
    }

    /// 窯出しの絞り込みの候補（作例も入れたもの）。タブに並ぶもの（焼いた画像・作例）をあわせて数える。
    pub fn out_facets(&self, q: &OutQuery, max_tags: usize) -> Result<ImageFacets> {
        let mut rows = Vec::new();
        if let Some(f) = q.filter.images() {
            rows.extend(self.image_facet_rows(f, &q.stars)?);
        }
        // ★で絞るときは、★のない作例は数えない
        if q.filter.refs() && q.stars.is_empty() {
            rows.extend(self.ref_facet_rows()?);
        }
        Ok(facets_of(&rows, &q.tags, q.day.as_deref(), max_tags))
    }

    /// 窯出しの「作例」に並べる作例（タグはすべて含むもの、日は保存した日）。新しく保存した順に `limit` 件まで。
    pub fn out_refs(&self, tags: &[String], day: Option<&str>, limit: u32) -> Result<Vec<RefImage>> {
        let want = wanted_tags(tags);
        let mut sql = format!("SELECT {} FROM refs", Self::REF_COLUMNS);
        let day = day.filter(|d| valid_day(d));
        if day.is_some() {
            sql.push_str(" WHERE date(saved_at, 'unixepoch', 'localtime') = ?1");
        }
        // レシピ帳の作例と同じ並び（保存した時刻が同じものは、投稿に並んだ順）
        sql.push_str(" ORDER BY saved_at DESC, post_id, CAST(source_id AS INTEGER), id");
        let mut stmt = self.conn.prepare(&sql)?;
        let rows = match day {
            Some(d) => stmt.query_map([d], Self::ref_row)?.collect::<std::result::Result<Vec<_>, _>>()?,
            None => stmt.query_map([], Self::ref_row)?.collect::<std::result::Result<Vec<_>, _>>()?,
        };
        Ok(rows
            .into_iter()
            .filter(|r| want.is_empty() || {
                let have = image_tag_set(&r.prompt, &[]);
                want.iter().all(|w| have.contains(w))
            })
            .take(limit as usize)
            .collect())
    }

    /// 窯出しに並べるもの（焼いた画像と作例を、新しい順に `limit` 件まで）。
    pub fn out_items(&self, q: &OutQuery, limit: u32) -> Result<Vec<OutItem>> {
        let mut items: Vec<OutItem> = Vec::new();
        if let Some(filter) = q.filter.images() {
            let iq = ImageQuery { filter, tags: q.tags.clone(), day: q.day.clone(), stars: q.stars.clone() };
            items.extend(self.query_images(&iq, limit, 0)?.into_iter().map(OutItem::Image));
        }
        // ★で絞るときは、★のない作例は並べない
        if q.filter.refs() && q.stars.is_empty() {
            items.extend(
                self.out_refs(&q.tags, q.day.as_deref(), limit)?
                    .into_iter()
                    .map(OutItem::Ref),
            );
        }
        // それぞれ新しい順なので、合わせて並べ直す（同じ時刻なら焼いた画像が先）
        items.sort_by_key(|i| std::cmp::Reverse(i.at()));
        items.truncate(limit as usize);
        Ok(items)
    }

    /// 保存した作例の数。
    pub fn ref_total(&self) -> Result<u32> {
        Ok(self.conn.query_row("SELECT COUNT(*) FROM refs", [], |r| r.get(0))?)
    }

    /// 判定の記録を CSV で書き出す（破綻判定を学習させるためのデータ）。書き出した件数を返す。
    /// 列: path, auto_verdict（ゲートの判定）, verdict（最終判定）, corrected（手で直したか）, rating, reasons
    pub fn export_training_csv(&self, out: &std::path::Path) -> Result<usize> {
        fn esc(s: &str) -> String {
            if s.contains([',', '"', '\n']) {
                format!("\"{}\"", s.replace('"', "\"\""))
            } else {
                s.to_string()
            }
        }
        let mut stmt = self.conn.prepare(
            "SELECT path, COALESCE(auto_verdict, verdict), verdict, rating, reasons FROM images ORDER BY id",
        )?;
        let rows: Vec<(String, String, String, u8, String)> = stmt
            .query_map([], |r| {
                Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?, r.get(4)?))
            })?
            .collect::<std::result::Result<_, _>>()?;
        let mut csv = String::from("path,auto_verdict,verdict,corrected,rating,reasons\n");
        for (path, auto, fin, rating, reasons) in &rows {
            let reasons: Vec<String> = serde_json::from_str(reasons).unwrap_or_default();
            csv.push_str(&format!(
                "{},{},{},{},{},{}\n",
                esc(path),
                auto,
                fin,
                if auto != fin { 1 } else { 0 },
                rating,
                esc(&reasons.join(" / "))
            ));
        }
        std::fs::write(out, csv)?;
        Ok(rows.len())
    }

    /// 1件の画像。
    pub fn image(&self, id: i64) -> Result<Option<ImageRecord>> {
        Ok(self
            .list_images_where("id = ?3", id, 1, 0)?
            .into_iter()
            .next())
    }

    pub fn counts(&self) -> Result<Counts> {
        let count = |v: &str| -> Result<u32> {
            Ok(self.conn.query_row(
                "SELECT COUNT(*) FROM images WHERE verdict = ?1 AND file_deleted = 0",
                [v],
                |r| r.get(0),
            )?)
        };
        Ok(Counts {
            fired: count("fired")?,
            cracked: count("cracked")?,
            bisque: count("bisque")?,
        })
    }

    /// ★評価（0〜5 と、神の 6）を付ける。存在しない画像なら false。
    pub fn set_rating(&self, id: i64, rating: u8) -> Result<bool> {
        Ok(self.conn.execute(
            "UPDATE images SET rating = ?2 WHERE id = ?1",
            params![id, rating.min(crate::explore::GOD as u8)],
        )? == 1)
    }

    /// 自分で付ける印（★の理由）。同じものは 1 つにし、空なら消す。前の版の「飽きた」は付けない。存在しない画像なら false
    pub fn set_marks(&self, id: i64, marks: &[String]) -> Result<bool> {
        let mut list: Vec<String> = Vec::new();
        for m in marks.iter().map(|m| m.trim()).filter(|m| !m.is_empty() && *m != OLD_BORED) {
            if !list.iter().any(|x| x == m) {
                list.push(m.chars().take(40).collect());
            }
        }
        let v = (!list.is_empty()).then(|| serde_json::to_string(&list).unwrap_or_default());
        Ok(self.conn.execute("UPDATE images SET marks = ?2 WHERE id = ?1", params![id, v])? == 1)
    }

    /// 棄却を採用に戻す（または逆）。誤判定の訂正は将来の学習データになる。
    pub fn set_verdict(&self, id: i64, verdict: &str) -> Result<bool> {
        Ok(self.conn.execute(
            "UPDATE images SET verdict = ?2 WHERE id = ?1",
            params![id, verdict],
        )? == 1)
    }

    /// アップスケールした画像のパスを記録する。
    pub fn set_upscaled(&self, id: i64, path: &str) -> Result<bool> {
        Ok(self.conn.execute(
            "UPDATE images SET upscaled = ?2 WHERE id = ?1",
            params![id, path],
        )? == 1)
    }

    /// LLM のレビュー結果を記録する。
    pub fn set_review(&self, id: i64, review: &crate::llm::Review) -> Result<bool> {
        let json = serde_json::to_string(review).unwrap_or_else(|_| "null".into());
        Ok(self.conn.execute(
            "UPDATE images SET review = ?2 WHERE id = ?1",
            params![id, json],
        )? == 1)
    }

    /// 指定した id の画像（存在するものだけ、指定の順）。
    pub fn images_by_ids(&self, ids: &[i64]) -> Result<Vec<ImageRecord>> {
        let mut out = Vec::with_capacity(ids.len());
        for &id in ids {
            if let Some(img) = self.image(id)? {
                out.push(img);
            }
        }
        Ok(out)
    }

    // ---- 素材を使った回数 ----

    /// モデル・LoRA ごとの使った回数（素材の画面に出す）。焼いた画像（「生成に失敗」は除く）と、ろくろの動画から数える。
    /// キーは `usage_key`（フォルダーと拡張子を除いたファイル名の小文字）
    pub fn material_usage(&self) -> Result<Vec<MaterialUse>> {
        let mut map: std::collections::HashMap<String, MaterialUse> = std::collections::HashMap::new();
        let mut bump = |name: &str, fired: bool, clip: bool, at: i64| {
            let key = usage_key(name);
            if key.is_empty() {
                return;
            }
            let e = map.entry(key.clone()).or_insert_with(|| MaterialUse { key, ..Default::default() });
            if clip {
                e.clips += 1;
            } else {
                e.images += 1;
                if fired {
                    e.fired += 1;
                }
            }
            e.last_used = e.last_used.max(at);
        };
        {
            let mut stmt = self.conn.prepare("SELECT checkpoint, loras, verdict, reasons, created_at FROM images")?;
            let mut rows = stmt.query([])?;
            while let Some(r) = rows.next()? {
                let reasons: String = r.get(3)?;
                if reasons.contains("生成に失敗") {
                    continue;
                }
                let verdict: String = r.get(2)?;
                let at: i64 = r.get(4)?;
                let fired = verdict == "fired";
                // 同じ 1 枚で同じ名前を 2 回数えない
                let mut names: Vec<String> = Vec::new();
                if let Some(c) = r.get::<_, Option<String>>(0)? {
                    names.push(c);
                }
                if let Some(t) = r.get::<_, Option<String>>(1)? {
                    names.extend(serde_json::from_str::<Vec<String>>(&t).unwrap_or_default());
                }
                let mut seen = std::collections::HashSet::new();
                for n in names {
                    if seen.insert(usage_key(&n)) {
                        bump(&n, fired, false, at);
                    }
                }
            }
        }
        {
            let mut stmt = self.conn.prepare("SELECT model, created_at FROM clips WHERE model IS NOT NULL")?;
            let mut rows = stmt.query([])?;
            while let Some(r) = rows.next()? {
                let m: String = r.get(0)?;
                let at: i64 = r.get(1)?;
                bump(&m, false, true, at);
            }
        }
        let mut out: Vec<MaterialUse> = map.into_values().collect();
        out.sort_by(|a, b| a.key.cmp(&b.key));
        Ok(out)
    }

    // ---- 傾向分析 ----

    /// 傾向分析に使う全画像の情報。「生成に失敗」したもの（画像がない）は除く。
    /// 分析に使う行。生成に失敗したもの（画像ができていない）と、まだ見ていない夜なべの★のない焼き上がりは除く
    pub fn trend_rows(&self) -> Result<Vec<crate::trend::TrendRow>> {
        let sql = format!(
            "SELECT i.verdict, i.rating, i.checkpoint, i.sampler, i.scheduler, i.steps, i.cfg, i.width, i.height, i.positive, i.loras, i.reasons,
                    i.created_at, i.run_id, i.combo
             FROM images i WHERE NOT {UNSEEN_IMAGE} ORDER BY i.id"
        );
        let mut stmt = self.conn.prepare(&sql)?;
        let rows = stmt.query_map([], |r| {
            let reasons: String = r.get(11)?;
            Ok((
                crate::trend::TrendRow {
                    verdict: r.get(0)?,
                    rating: r.get(1)?,
                    checkpoint: r.get(2)?,
                    sampler: r.get(3)?,
                    scheduler: r.get(4)?,
                    steps: r.get(5)?,
                    cfg: r.get::<_, Option<f64>>(6)?.map(|c| c as f32),
                    width: r.get(7)?,
                    height: r.get(8)?,
                    positive: r.get(9)?,
                    loras: r
                        .get::<_, Option<String>>(10)?
                        .and_then(|t| serde_json::from_str(&t).ok())
                        .unwrap_or_default(),
                    created_at: r.get(12)?,
                    run_id: r.get(13)?,
                    combo: r.get::<_, Option<String>>(14)?.and_then(|t| serde_json::from_str(&t).ok()),
                },
                reasons,
            ))
        })?;
        let mut out = Vec::new();
        for row in rows {
            let (row, reasons) = row?;
            if !reasons.contains("生成に失敗") {
                out.push(row);
            }
        }
        Ok(out)
    }

    /// 分析の LoRA の、★ごとの画像（新しい順。2026-11-20）。`lora` は画像の `loras` に入れた名前そのまま（傾向の LoRA の鍵と同じ）。
    /// 傾向と同じく、生成に失敗したものと、まだ見ていない夜なべの★のない焼き上がりは除く。画像のファイルを消したものは並べず、数だけ返す。
    /// `model` があれば、そのモデルで焼いたものだけ（分析のモデルの絞り込みと同じく、区切りと英字の大文字小文字をそろえて比べる）。
    /// `star` があればその★だけ（もっと見る）、なければ★ごとに、新しい順で `offset` 枚目から `limit` 枚。
    pub fn lora_shots(&self, lora: &str, model: Option<&str>, star: Option<i64>, offset: u32, limit: u32) -> Result<LoraShots> {
        use crate::explore::GOD;
        let model = model.map(|m| m.trim().replace('\\', "/").to_ascii_lowercase()).filter(|m| !m.is_empty());
        // `loras` が壊れた JSON でも、ほかの画像を読めるように空の並びとして扱う
        let from = format!(
            "FROM images i WHERE instr(i.reasons, '生成に失敗') = 0 AND NOT {UNSEEN_IMAGE}
               AND EXISTS (SELECT 1 FROM json_each(CASE WHEN json_valid(i.loras) THEN i.loras ELSE '[]' END) j WHERE j.value = :lora)
               AND (:model IS NULL OR lower(replace(trim(i.checkpoint), '\\', '/')) = :model)"
        );
        let missing: u32 = self.conn.query_row(
            &format!("SELECT COUNT(*) {from} AND i.file_deleted = 1"),
            rusqlite::named_params! { ":lora": lora, ":model": model },
            |r| r.get(0),
        )?;
        let sql = format!(
            "WITH m AS (
               SELECT i.id, i.created_at,
                      CASE WHEN i.rating >= {GOD} THEN {GOD} WHEN i.rating > 0 THEN i.rating WHEN i.verdict = 'fired' THEN 0 ELSE -1 END AS star
               {from} AND i.file_deleted = 0
             ), r AS (
               SELECT id, star,
                      ROW_NUMBER() OVER (PARTITION BY star ORDER BY created_at DESC, id DESC) AS rn,
                      COUNT(*) OVER (PARTITION BY star) AS n
               FROM m
             )
             SELECT id, star, n FROM r WHERE rn > :offset AND rn <= :offset + :limit AND (:star IS NULL OR star = :star) ORDER BY star DESC, rn"
        );
        let mut stmt = self.conn.prepare(&sql)?;
        let picked = stmt
            .query_map(
                rusqlite::named_params! { ":lora": lora, ":model": model, ":offset": offset, ":limit": limit, ":star": star },
                |r| Ok((r.get::<_, i64>(0)?, r.get::<_, i64>(1)?, r.get::<_, i64>(2)?)),
            )?
            .collect::<std::result::Result<Vec<_>, _>>()?;
        let ids: Vec<i64> = picked.iter().map(|p| p.0).collect();
        let mut recs: std::collections::HashMap<i64, ImageRecord> = if ids.is_empty() {
            std::collections::HashMap::new()
        } else {
            let json = serde_json::to_string(&ids).unwrap_or_else(|_| "[]".into());
            self.list_images_where("id IN (SELECT value FROM json_each(?3))", json, ids.len() as u32, 0)?
                .into_iter()
                .map(|r| (r.id, r))
                .collect()
        };
        let mut rows: Vec<LoraShotRow> = Vec::new();
        for (id, s, n) in picked {
            let Some(rec) = recs.remove(&id) else { continue };
            match rows.last_mut() {
                Some(row) if row.star == s => row.images.push(rec),
                _ => rows.push(LoraShotRow { star: s, count: n as u32, images: vec![rec] }),
            }
        }
        Ok(LoraShots { rows, missing })
    }

    /// まだ見ていない夜なべの★のない焼き上がりの数（分析で数えなかった枚数）
    pub fn unseen_count(&self) -> Result<u32> {
        let sql = format!("SELECT COUNT(*) FROM images i WHERE instr(i.reasons, '生成に失敗') = 0 AND {UNSEEN_IMAGE}");
        Ok(self.conn.query_row(&sql, [], |r| r.get(0))?)
    }

    /// 相性のチェック（`compat`）に使う行。`trend_rows` から、判定・モデル・LoRA だけを読む（焼成の画面で設定を変えるたびに読むため）。
    /// 生成に失敗したもの（画像ができていない）は除く
    pub fn compat_rows(&self) -> Result<Vec<crate::trend::TrendRow>> {
        let sql = format!("SELECT i.verdict, i.checkpoint, i.loras FROM images i WHERE instr(i.reasons, '生成に失敗') = 0 AND NOT {UNSEEN_IMAGE}");
        let mut stmt = self.conn.prepare(&sql)?;
        let rows = stmt.query_map([], |r| {
            Ok(crate::trend::TrendRow {
                verdict: r.get(0)?,
                checkpoint: r.get(1)?,
                loras: r
                    .get::<_, Option<String>>(2)?
                    .and_then(|t| serde_json::from_str(&t).ok())
                    .unwrap_or_default(),
                ..Default::default()
            })
        })?;
        rows.collect::<rusqlite::Result<Vec<_>>>().map_err(Into::into)
    }

    // ---- 試し焼き（X/Y 比較） ----

    pub fn create_xy(&self, plan: &crate::xy::XyPlan, now: i64) -> Result<i64> {
        self.conn.execute(
            "INSERT INTO xy_runs (plan, created_at) VALUES (?1, ?2)",
            params![
                serde_json::to_string(plan).unwrap_or_else(|_| "{}".into()),
                now
            ],
        )?;
        Ok(self.conn.last_insert_rowid())
    }

    pub fn add_xy_cell(
        &self,
        xy_id: i64,
        xi: usize,
        yi: usize,
        path: Option<&str>,
        error: Option<&str>,
    ) -> Result<()> {
        self.conn.execute(
            "INSERT INTO xy_cells (xy_id, xi, yi, path, error) VALUES (?1, ?2, ?3, ?4, ?5)
             ON CONFLICT(xy_id, xi, yi) DO UPDATE SET path = excluded.path, error = excluded.error",
            params![xy_id, xi as i64, yi as i64, path, error],
        )?;
        Ok(())
    }

    pub fn finish_xy(&self, xy_id: i64, status: &str) -> Result<()> {
        self.conn.execute(
            "UPDATE xy_runs SET status = ?2 WHERE id = ?1",
            params![xy_id, status],
        )?;
        Ok(())
    }

    /// 試し焼きの記録（新しい順、`limit` 件まで）。
    pub fn list_xy(&self, limit: u32) -> Result<Vec<XyRecord>> {
        let ids: Vec<i64> = {
            let mut stmt = self
                .conn
                .prepare("SELECT id FROM xy_runs ORDER BY id DESC LIMIT ?1")?;
            stmt.query_map([limit], |r| r.get(0))?
                .collect::<std::result::Result<_, _>>()?
        };
        let mut out = Vec::new();
        for id in ids {
            if let Some(x) = self.xy(id)? {
                out.push(x);
            }
        }
        Ok(out)
    }

    pub fn xy(&self, id: i64) -> Result<Option<XyRecord>> {
        let head: Option<(String, String, i64)> = self
            .conn
            .query_row(
                "SELECT plan, status, created_at FROM xy_runs WHERE id = ?1",
                [id],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
            )
            .optional()?;
        let Some((plan, status, created_at)) = head else {
            return Ok(None);
        };
        // 計画が読めない（古い形式など）ものは表示しない
        let Ok(plan) = serde_json::from_str(&plan) else {
            return Ok(None);
        };
        let mut stmt = self
            .conn
            .prepare("SELECT xi, yi, path, error FROM xy_cells WHERE xy_id = ?1 ORDER BY yi, xi")?;
        let cells = stmt
            .query_map([id], |r| {
                Ok(XyCellRecord {
                    xi: r.get::<_, i64>(0)? as usize,
                    yi: r.get::<_, i64>(1)? as usize,
                    path: r.get(2)?,
                    error: r.get(3)?,
                })
            })?
            .collect::<std::result::Result<_, _>>()?;
        Ok(Some(XyRecord {
            id,
            plan,
            status,
            created_at,
            cells,
        }))
    }

    /// 前回の終了時に焼成中のまま残った試し焼きを「中止」にする（起動時に呼ぶ）。
    pub fn close_stale_xy(&self) -> Result<usize> {
        Ok(self.conn.execute(
            "UPDATE xy_runs SET status = 'cancelled' WHERE status = 'running'",
            [],
        )?)
    }

    /// 試し焼きの記録を消す。画像ファイルの削除は呼び出し側で行う。
    pub fn delete_xy(&self, id: i64) -> Result<bool> {
        self.conn
            .execute("DELETE FROM xy_cells WHERE xy_id = ?1", [id])?;
        Ok(self
            .conn
            .execute("DELETE FROM xy_runs WHERE id = ?1", [id])?
            == 1)
    }

    // ---- 自作ワークフロー ----

    /// ワークフローを保存する。同じ名前があれば中身を置き換える。保存した id を返す。
    /// 中身が正しいかは呼び出し側で確かめておく。
    pub fn save_workflow(&self, name: &str, json: &str, now: i64) -> Result<i64> {
        self.conn.execute(
            "INSERT INTO workflows (name, json, created_at) VALUES (?1, ?2, ?3)
             ON CONFLICT(name) DO UPDATE SET json = excluded.json, created_at = excluded.created_at",
            params![name.trim(), json, now],
        )?;
        Ok(self.conn.query_row(
            "SELECT id FROM workflows WHERE name = ?1",
            [name.trim()],
            |r| r.get(0),
        )?)
    }

    /// (id, 名前, JSON, 保存日時) の一覧（名前順）。
    pub fn workflows(&self) -> Result<Vec<(i64, String, String, i64)>> {
        let mut stmt = self
            .conn
            .prepare("SELECT id, name, json, created_at FROM workflows ORDER BY name")?;
        let rows = stmt.query_map([], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)))?;
        Ok(rows.collect::<std::result::Result<_, _>>()?)
    }

    pub fn workflow_json(&self, id: i64) -> Result<Option<String>> {
        Ok(self
            .conn
            .query_row("SELECT json FROM workflows WHERE id = ?1", [id], |r| {
                r.get(0)
            })
            .optional()?)
    }

    pub fn delete_workflow(&self, id: i64) -> Result<bool> {
        Ok(self
            .conn
            .execute("DELETE FROM workflows WHERE id = ?1", [id])?
            == 1)
    }

    // ---- キャラクターシート ----

    /// 新規作成（id が None）または更新。保存した id を返す。
    pub fn save_character(&self, id: Option<i64>, c: &CharacterInput, now: i64) -> Result<i64> {
        let loras = serde_json::to_string(&c.loras).unwrap_or_else(|_| "[]".into());
        let ckpt = c
            .checkpoint
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty());
        match id {
            Some(id) => {
                self.conn.execute(
                    "UPDATE characters SET name = ?2, base_model = ?3, tags = ?4, loras = ?5, checkpoint = ?6, note = ?7, updated_at = ?8 WHERE id = ?1",
                    params![id, c.name.trim(), base_to_str(c.base_model), c.tags.trim(), loras, ckpt, c.note, now],
                )?;
                Ok(id)
            }
            None => {
                self.conn.execute(
                    "INSERT INTO characters (name, base_model, tags, loras, checkpoint, note, updated_at) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)",
                    params![c.name.trim(), base_to_str(c.base_model), c.tags.trim(), loras, ckpt, c.note, now],
                )?;
                Ok(self.conn.last_insert_rowid())
            }
        }
    }

    /// 名前順のキャラクターシート。
    pub fn characters(&self) -> Result<Vec<Character>> {
        let mut stmt = self.conn.prepare(
            "SELECT id, name, base_model, tags, loras, checkpoint, note, updated_at FROM characters ORDER BY name, id",
        )?;
        let rows = stmt.query_map([], |r| {
            let base: String = r.get(2)?;
            let loras: String = r.get(4)?;
            Ok(Character {
                id: r.get(0)?,
                name: r.get(1)?,
                base_model: base_from_str(&base),
                tags: r.get(3)?,
                loras: serde_json::from_str(&loras).unwrap_or_default(),
                checkpoint: r.get(5)?,
                note: r.get(6)?,
                updated_at: r.get(7)?,
            })
        })?;
        Ok(rows.collect::<std::result::Result<_, _>>()?)
    }

    pub fn delete_character(&self, id: i64) -> Result<bool> {
        Ok(self
            .conn
            .execute("DELETE FROM characters WHERE id = ?1", [id])?
            == 1)
    }

    // ---- 作例（サイトの画面で保存した画像） ----

    /// 作例を足す。同じサイトの同じ画像がすでにあれば、足さずにその id を返す。
    pub fn add_ref(&self, r: &NewRef) -> Result<i64> {
        let json = serde_json::to_string(r.generation).unwrap_or_else(|_| "null".into());
        self.conn.execute(
            "INSERT OR IGNORE INTO refs (source, source_id, post_id, page_url, file, thumb, width, height, nsfw_level, author, base_model, prompt, negative, gen, saved_at)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15)",
            params![
                r.source,
                r.source_id,
                r.post_id,
                r.page_url,
                r.file,
                r.thumb,
                r.generation.width,
                r.generation.height,
                r.generation.nsfw_level,
                r.generation.username,
                r.generation.base_model,
                r.generation.prompt,
                r.generation.negative,
                json,
                r.saved_at
            ],
        )?;
        Ok(self.conn.query_row(
            "SELECT id FROM refs WHERE source = ?1 AND source_id = ?2",
            params![r.source, r.source_id],
            |row| row.get(0),
        )?)
    }

    const REF_COLUMNS: &'static str = "id, source, source_id, post_id, page_url, file, thumb, width, height, nsfw_level, author, base_model, prompt, negative, gen, saved_at, favorite_at";

    fn ref_row(r: &rusqlite::Row) -> rusqlite::Result<RefImage> {
        let json: String = r.get(14)?;
        Ok(RefImage {
            id: r.get(0)?,
            source: r.get(1)?,
            source_id: r.get(2)?,
            post_id: r.get(3)?,
            page_url: r.get(4)?,
            file: r.get(5)?,
            thumb: r.get(6)?,
            width: r.get(7)?,
            height: r.get(8)?,
            nsfw_level: r.get(9)?,
            author: r.get(10)?,
            base_model: r.get(11)?,
            prompt: r.get(12)?,
            negative: r.get(13)?,
            generation: serde_json::from_str::<Option<crate::civitai_page::ImageGen>>(&json)
                .ok()
                .flatten()
                .map(crate::civitai_page::ImageGen::remap_sampler),
            saved_at: r.get(15)?,
            favorite_at: r.get(16)?,
        })
    }

    /// 作例の一覧（新しい順。`sort` が "old" なら古い順。同じ投稿の中は id の順）。
    pub fn refs(&self, q: &RefQuery) -> Result<Vec<RefImage>> {
        let mut sql = format!("SELECT {} FROM refs WHERE 1 = 1", Self::REF_COLUMNS);
        let mut args: Vec<String> = Vec::new();
        for term in q.text.split_whitespace().take(8) {
            let like = format!(
                "%{}%",
                term.replace('\\', "\\\\").replace('%', "\\%").replace('_', "\\_")
            );
            let n = args.len() + 1;
            sql.push_str(&format!(
                " AND (prompt LIKE ?{n} ESCAPE '\\' OR negative LIKE ?{n} ESCAPE '\\' OR author LIKE ?{n} ESCAPE '\\' OR gen LIKE ?{n} ESCAPE '\\'
                   OR EXISTS (SELECT 1 FROM ref_posts p WHERE p.source = refs.source AND p.post_id = refs.post_id
                              AND (p.title LIKE ?{n} ESCAPE '\\' OR p.detail LIKE ?{n} ESCAPE '\\' OR p.tags LIKE ?{n} ESCAPE '\\')))"
            ));
            args.push(like);
        }
        if let Some(p) = q.post_id.as_deref().filter(|p| !p.is_empty()) {
            args.push(p.to_string());
            sql.push_str(&format!(" AND post_id = ?{}", args.len()));
        }
        if let Some(a) = q.author.as_deref().filter(|a| !a.is_empty()) {
            args.push(a.to_string());
            sql.push_str(&format!(" AND author = ?{}", args.len()));
        }
        if q.favorite {
            sql.push_str(" AND favorite_at IS NOT NULL");
        }
        let order = if q.sort == "old" { "ASC" } else { "DESC" };
        // 保存した時刻が同じ（投稿をまとめて保存した）ものは、投稿に並んだ順
        sql.push_str(&format!(
            " ORDER BY saved_at {order}, post_id, CAST(source_id AS INTEGER), id"
        ));
        let mut stmt = self.conn.prepare(&sql)?;
        let rows = stmt.query_map(rusqlite::params_from_iter(args.iter()), Self::ref_row)?;
        Ok(rows.collect::<std::result::Result<_, _>>()?)
    }

    pub fn ref_image(&self, id: i64) -> Result<Option<RefImage>> {
        Ok(self
            .conn
            .query_row(
                &format!("SELECT {} FROM refs WHERE id = ?1", Self::REF_COLUMNS),
                [id],
                Self::ref_row,
            )
            .optional()?)
    }

    /// `ids` のうち、作例に保存済みのもの。
    pub fn saved_ref_ids(&self, source: &str, ids: &[String]) -> Result<Vec<String>> {
        let mut stmt = self
            .conn
            .prepare("SELECT 1 FROM refs WHERE source = ?1 AND source_id = ?2")?;
        let mut out = Vec::new();
        for id in ids {
            if stmt.exists(params![source, id])? {
                out.push(id.clone());
            }
        }
        Ok(out)
    }

    /// 作例の記録を消す。消したものを返す（ファイルを消すのは呼び出し側）。
    pub fn delete_ref(&self, id: i64) -> Result<Option<RefImage>> {
        let found = self.ref_image(id)?;
        if found.is_some() {
            self.conn.execute("DELETE FROM refs WHERE id = ?1", [id])?;
        }
        Ok(found)
    }

    /// 作例をお気に入りにする（`on`）・外す。前からお気に入りのものは、お気に入りにした日時を変えない。戻り値は変えた数。
    pub fn set_ref_favorite(&self, ids: &[i64], on: bool, now: i64) -> Result<usize> {
        let mut stmt = self.conn.prepare(if on {
            "UPDATE refs SET favorite_at = ?2 WHERE id = ?1 AND favorite_at IS NULL"
        } else {
            "UPDATE refs SET favorite_at = NULL WHERE id = ?1 AND favorite_at IS NOT NULL"
        })?;
        let mut n = 0;
        for id in ids {
            n += if on { stmt.execute(params![id, now])? } else { stmt.execute(params![id])? };
        }
        Ok(n)
    }

    /// 保存済みの画像が入っている投稿の id（保存していない・投稿のない画像なら None）。
    pub fn ref_post_of(&self, source: &str, source_id: &str) -> Result<Option<String>> {
        Ok(self
            .conn
            .query_row(
                "SELECT post_id FROM refs WHERE source = ?1 AND source_id = ?2",
                params![source, source_id],
                |r| r.get::<_, Option<String>>(0),
            )
            .optional()?
            .flatten())
    }

    /// 作例の投稿の情報を覚える（前に取ったものは置き換える）。
    pub fn put_ref_post(&self, p: &RefPost) -> Result<()> {
        self.conn.execute(
            "INSERT OR REPLACE INTO ref_posts (source, post_id, title, detail, tags, published_at, model_version_id, author_id, author, fetched_at)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)",
            params![
                p.source,
                p.post_id,
                p.title,
                p.detail,
                serde_json::to_string(&p.tags).unwrap_or_else(|_| "[]".into()),
                p.published_at,
                p.model_version_id,
                p.author_id,
                p.author,
                p.fetched_at
            ],
        )?;
        Ok(())
    }

    pub fn ref_post(&self, source: &str, post_id: &str) -> Result<Option<RefPost>> {
        Ok(self
            .conn
            .query_row(
                "SELECT source, post_id, title, detail, tags, published_at, model_version_id, author_id, author, fetched_at
                 FROM ref_posts WHERE source = ?1 AND post_id = ?2",
                params![source, post_id],
                |r| {
                    let tags: String = r.get(4)?;
                    Ok(RefPost {
                        source: r.get(0)?,
                        post_id: r.get(1)?,
                        title: r.get(2)?,
                        detail: r.get(3)?,
                        tags: serde_json::from_str(&tags).unwrap_or_default(),
                        published_at: r.get(5)?,
                        model_version_id: r.get(6)?,
                        author_id: r.get(7)?,
                        author: r.get(8)?,
                        fetched_at: r.get(9)?,
                    })
                },
            )
            .optional()?)
    }

    /// 作例の投稿者のアカウントを覚える（前に取ったものは置き換える）。
    pub fn put_ref_account(&self, a: &RefAccount) -> Result<()> {
        self.conn.execute(
            "INSERT OR REPLACE INTO ref_accounts (source, user_id, username, avatar, avatar_key, fetched_at)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6)",
            params![a.source, a.user_id, a.username, a.avatar, a.avatar_key, a.fetched_at],
        )?;
        Ok(())
    }

    const ACCOUNT_COLUMNS: &'static str = "source, user_id, username, avatar, avatar_key, fetched_at";

    fn account_row(r: &rusqlite::Row) -> rusqlite::Result<RefAccount> {
        Ok(RefAccount {
            source: r.get(0)?,
            user_id: r.get(1)?,
            username: r.get(2)?,
            avatar: r.get(3)?,
            avatar_key: r.get(4)?,
            fetched_at: r.get(5)?,
        })
    }

    pub fn ref_account(&self, source: &str, user_id: &str) -> Result<Option<RefAccount>> {
        Ok(self
            .conn
            .query_row(
                &format!("SELECT {} FROM ref_accounts WHERE source = ?1 AND user_id = ?2", Self::ACCOUNT_COLUMNS),
                params![source, user_id],
                Self::account_row,
            )
            .optional()?)
    }

    /// 名前からアカウントを探す（同じ名前が複数あれば、新しく取ったもの）。
    pub fn ref_account_by_name(&self, source: &str, username: &str) -> Result<Option<RefAccount>> {
        Ok(self
            .conn
            .query_row(
                &format!(
                    "SELECT {} FROM ref_accounts WHERE source = ?1 AND username = ?2 ORDER BY fetched_at DESC LIMIT 1",
                    Self::ACCOUNT_COLUMNS
                ),
                params![source, username],
                Self::account_row,
            )
            .optional()?)
    }

    /// 作例の投稿者ごとの数（多い順。同じ数なら名前の順）。覚えているアカウントがあれば、id とアイコンも付ける。
    pub fn ref_authors(&self, source: &str) -> Result<Vec<RefAuthor>> {
        let mut stmt = self.conn.prepare(
            "SELECT r.author, COUNT(*), MAX(r.saved_at),
                    (SELECT a.user_id FROM ref_accounts a WHERE a.source = ?1 AND a.username = r.author ORDER BY a.fetched_at DESC LIMIT 1),
                    (SELECT a.avatar FROM ref_accounts a WHERE a.source = ?1 AND a.username = r.author ORDER BY a.fetched_at DESC LIMIT 1)
             FROM refs r
             WHERE r.source = ?1 AND r.author IS NOT NULL AND r.author != ''
             GROUP BY r.author
             ORDER BY COUNT(*) DESC, r.author COLLATE NOCASE",
        )?;
        let rows = stmt.query_map([source], |r| {
            Ok(RefAuthor {
                author: r.get(0)?,
                count: r.get(1)?,
                last_saved_at: r.get(2)?,
                user_id: r.get(3)?,
                avatar: r.get(4)?,
            })
        })?;
        Ok(rows.collect::<std::result::Result<_, _>>()?)
    }

    /// 作例にある、同じ投稿・同じ投稿者の画像の数。
    pub fn ref_counts(&self, source: &str, post_id: Option<&str>, author: Option<&str>) -> Result<(u32, u32)> {
        let count = |col: &str, v: Option<&str>| -> Result<u32> {
            match v.filter(|v| !v.is_empty()) {
                Some(v) => Ok(self.conn.query_row(
                    &format!("SELECT COUNT(*) FROM refs WHERE source = ?1 AND {col} = ?2"),
                    params![source, v],
                    |r| r.get(0),
                )?),
                None => Ok(0),
            }
        };
        Ok((count("post_id", post_id)?, count("author", author)?))
    }

    // ---- ディスク管理 ----

    /// ファイルが残っている画像の (判定, パス, アップスケール後のパス)。
    pub fn image_files(&self) -> Result<Vec<(String, String, Option<String>)>> {
        let mut stmt = self
            .conn
            .prepare("SELECT verdict, path, upscaled FROM images WHERE file_deleted = 0")?;
        let rows = stmt.query_map([], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)))?;
        Ok(rows.collect::<std::result::Result<_, _>>()?)
    }

    /// 記録にある画像が置かれているフォルダ（images フォルダ）の一覧。
    /// 作業フォルダを変えて画像を移さなかったとき、前の場所の画像も表示できるようにするために使う。
    ///
    /// 画像は images/run-1/0001.png や images/xy-2/x0-y0.png に置くので、2 つ上が images フォルダ。
    /// 全件のパスを Kiln に読み込まず、SQL の中で 2 つ上のフォルダにしてから重ねないものだけを返す
    /// （`rtrim(p, <p から区切りを除いた文字>)` で、最後の区切りより後ろを落とす）。
    pub fn image_roots(&self) -> Result<Vec<std::path::PathBuf>> {
        let mut stmt = self.conn.prepare(
            "WITH p(p) AS (
               SELECT path FROM images WHERE file_deleted = 0
               UNION ALL SELECT upscaled FROM images WHERE upscaled IS NOT NULL AND file_deleted = 0
               UNION ALL SELECT path FROM xy_cells WHERE path IS NOT NULL
             ),
             d1(d) AS (SELECT rtrim(rtrim(p, replace(replace(p, '\\', ''), '/', '')), '\\/') FROM p),
             d2(d) AS (SELECT DISTINCT d FROM d1),
             d3(d) AS (SELECT rtrim(rtrim(d, replace(replace(d, '\\', ''), '/', '')), '\\/') FROM d2)
             SELECT DISTINCT d FROM d3 WHERE d <> ''",
        )?;
        let mut seen = std::collections::HashSet::new();
        let mut roots: Vec<std::path::PathBuf> = Vec::new();
        for d in stmt.query_map([], |r| r.get::<_, String>(0))? {
            let root = std::path::PathBuf::from(d?);
            if seen.insert(root.clone()) {
                roots.push(root);
            }
        }
        Ok(roots)
    }

    /// 片付けてよい棄却画像: ひび割れ・素焼きで、★が付いておらず、`before`（UNIX 秒）より前に焼いたもの。
    /// (id, パス, アップスケール後のパス)
    pub fn deletable_rejected(&self, before: i64) -> Result<Vec<(i64, String, Option<String>)>> {
        let mut stmt = self.conn.prepare(
            "SELECT id, path, upscaled FROM images
             WHERE file_deleted = 0 AND verdict IN ('cracked', 'bisque') AND rating = 0 AND created_at < ?1 ORDER BY id",
        )?;
        let rows = stmt.query_map([before], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)))?;
        Ok(rows.collect::<std::result::Result<_, _>>()?)
    }

    /// ファイルを消した印を付ける（一覧には出さないが、学習と傾向分析には残す）。
    pub fn mark_files_deleted(&self, ids: &[i64]) -> Result<usize> {
        let mut n = 0;
        for id in ids {
            n += self.conn.execute(
                "UPDATE images SET file_deleted = 1, upscaled = NULL WHERE id = ?1",
                [id],
            )?;
        }
        Ok(n)
    }

    // ---- 焼成キュー ----

    /// キューの最後に足す。
    pub fn enqueue(
        &self,
        label: &str,
        target: u32,
        request: &str,
        scheduled_at: Option<i64>,
        now: i64,
    ) -> Result<i64> {
        self.enqueue_kind("fire", label, target, request, scheduled_at, now)
    }

    /// 種類（fire・rokuro）を決めて、キューの最後に足す。
    pub fn enqueue_kind(
        &self,
        kind: &str,
        label: &str,
        target: u32,
        request: &str,
        scheduled_at: Option<i64>,
        now: i64,
    ) -> Result<i64> {
        let pos: i64 = self.conn.query_row(
            "SELECT COALESCE(MAX(position), 0) + 1 FROM queue",
            [],
            |r| r.get(0),
        )?;
        self.conn.execute(
            "INSERT INTO queue (position, label, target, request, scheduled_at, created_at, kind) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)",
            params![pos, label, target, request, scheduled_at, now, kind],
        )?;
        Ok(self.conn.last_insert_rowid())
    }

    /// 焼成中・待ちのものを順番に、終わったものを新しい順に `finished` 件まで。
    pub fn queue(&self, finished: u32) -> Result<Vec<QueueItem>> {
        let map = |r: &rusqlite::Row| -> rusqlite::Result<QueueItem> {
            Ok(QueueItem {
                id: r.get(0)?,
                label: r.get(1)?,
                target: r.get(2)?,
                status: r.get(3)?,
                scheduled_at: r.get(4)?,
                run_id: r.get(5)?,
                message: r.get(6)?,
                created_at: r.get(7)?,
                kind: r.get(8)?,
            })
        };
        let cols = "id, label, target, status, scheduled_at, run_id, message, created_at, kind";
        let mut out: Vec<QueueItem> = self
            .conn
            .prepare(&format!("SELECT {cols} FROM queue WHERE status IN ('running', 'pending') ORDER BY status = 'pending', position"))?
            .query_map([], map)?
            .collect::<std::result::Result<_, _>>()?;
        let done: Vec<QueueItem> = self
            .conn
            .prepare(&format!("SELECT {cols} FROM queue WHERE status NOT IN ('running', 'pending') ORDER BY id DESC LIMIT ?1"))?
            .query_map([finished], map)?
            .collect::<std::result::Result<_, _>>()?;
        out.extend(done);
        Ok(out)
    }

    /// 今始めてよい、先頭の待ち（id・依頼・種類）。
    pub fn next_due(&self, now: i64) -> Result<Option<(i64, String, String)>> {
        Ok(self
            .conn
            .query_row(
                "SELECT id, request, kind FROM queue WHERE status = 'pending' AND (scheduled_at IS NULL OR scheduled_at <= ?1)
                 ORDER BY position LIMIT 1",
                [now],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
            )
            .optional()?)
    }

    pub fn mark_queue_running(&self, id: i64, run_id: i64) -> Result<()> {
        self.conn.execute(
            "UPDATE queue SET status = 'running', run_id = ?2 WHERE id = ?1",
            params![id, run_id],
        )?;
        Ok(())
    }

    pub fn finish_queue(&self, id: i64, status: &str, message: Option<&str>) -> Result<()> {
        self.conn.execute(
            "UPDATE queue SET status = ?2, message = ?3 WHERE id = ?1",
            params![id, status, message],
        )?;
        Ok(())
    }

    /// 焼き終えた・止めた予約をまとめて消す（前の版で残っていたもの）。消した数
    pub fn clear_done_queue(&self) -> Result<usize> {
        Ok(self.conn.execute("DELETE FROM queue WHERE status IN ('done', 'cancelled')", [])?)
    }

    /// 予約を 1 件消す（焼き終えたもの。焼いた画像・記録は runs・images に残る）
    pub fn delete_queue_item(&self, id: i64) -> Result<()> {
        self.conn.execute("DELETE FROM queue WHERE id = ?1", params![id])?;
        Ok(())
    }

    /// 焼成中のもの: (キューの id, 焼成・ろくろの仕事の id, 種類)
    /// 焼成キューの見張り役が次に見るまでの秒数の目安。
    /// 焼成中のもの（`paused` でなければ順番が来ている待ちも）があれば 0、時刻を決めた待ちだけならその時刻までの秒数、何もなければ None。
    pub fn queue_wait_hint(&self, now: i64, paused: bool) -> Result<Option<i64>> {
        let (running, due, next): (i64, i64, Option<i64>) = self.conn.query_row(
            "SELECT
               COUNT(*) FILTER (WHERE status = 'running'),
               COUNT(*) FILTER (WHERE status = 'pending' AND (scheduled_at IS NULL OR scheduled_at <= ?1)),
               MIN(scheduled_at) FILTER (WHERE status = 'pending' AND scheduled_at > ?1)
             FROM queue",
            [now],
            |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
        )?;
        if running > 0 || (!paused && due > 0) {
            return Ok(Some(0));
        }
        Ok(if paused { None } else { next.map(|t| (t - now).max(0)) })
    }

    pub fn queue_running(&self) -> Result<Vec<(i64, i64, String)>> {
        let mut stmt = self.conn.prepare(
            "SELECT id, run_id, kind FROM queue WHERE status = 'running' AND run_id IS NOT NULL",
        )?;
        let rows = stmt.query_map([], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)))?;
        Ok(rows.collect::<std::result::Result<_, _>>()?)
    }

    /// 待ちのものを取り消す（焼成中・終わったものは取り消せない）。
    pub fn cancel_queued(&self, id: i64) -> Result<bool> {
        Ok(self.conn.execute(
            "DELETE FROM queue WHERE id = ?1 AND status = 'pending'",
            [id],
        )? == 1)
    }

    /// 待ちのものの順番を1つ前（`up`）か後ろへ動かす。動かせなければ false。
    pub fn move_queued(&self, id: i64, up: bool) -> Result<bool> {
        let pos: Option<i64> = self
            .conn
            .query_row(
                "SELECT position FROM queue WHERE id = ?1 AND status = 'pending'",
                [id],
                |r| r.get(0),
            )
            .optional()?;
        let Some(pos) = pos else { return Ok(false) };
        let sql = if up {
            "SELECT id, position FROM queue WHERE status = 'pending' AND position < ?1 ORDER BY position DESC LIMIT 1"
        } else {
            "SELECT id, position FROM queue WHERE status = 'pending' AND position > ?1 ORDER BY position LIMIT 1"
        };
        let other: Option<(i64, i64)> = self
            .conn
            .query_row(sql, [pos], |r| Ok((r.get(0)?, r.get(1)?)))
            .optional()?;
        let Some((other_id, other_pos)) = other else {
            return Ok(false);
        };
        self.conn.execute(
            "UPDATE queue SET position = ?2 WHERE id = ?1",
            params![id, other_pos],
        )?;
        self.conn.execute(
            "UPDATE queue SET position = ?2 WHERE id = ?1",
            params![other_id, pos],
        )?;
        Ok(true)
    }

    pub fn clear_finished_queue(&self) -> Result<usize> {
        Ok(self.conn.execute(
            "DELETE FROM queue WHERE status NOT IN ('pending', 'running')",
            [],
        )?)
    }

    /// 前回の終了時に焼成中のまま残ったものを「中断」にする（起動時に呼ぶ）。
    pub fn close_stale_queue(&self) -> Result<usize> {
        Ok(self.conn.execute(
            "UPDATE queue SET status = 'interrupted', message = '途中で止まりました' WHERE status = 'running'",
            [],
        )?)
    }

    /// 中断した予約を待ちに戻す。できた枚数は、残りの枚数から引く（全部できていれば、戻さずに一覧から消す）。
    pub fn resume_queued(&self, id: i64) -> Result<bool> {
        let row: Option<(String, i64, String, Option<i64>)> = self
            .conn
            .query_row(
                "SELECT request, target, kind, (SELECT fired FROM runs WHERE runs.id = queue.run_id) FROM queue WHERE id = ?1 AND status = 'interrupted'",
                [id],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
            )
            .optional()?;
        let Some((request, target, kind, fired)) = row else { return Ok(false) };
        let (mut request, mut target) = (request, target);
        if kind == "fire" {
            let left = target - fired.unwrap_or(0);
            if left <= 0 {
                self.conn.execute("DELETE FROM queue WHERE id = ?1", [id])?;
                return Ok(false);
            }
            if let Ok(mut v) = serde_json::from_str::<serde_json::Value>(&request) {
                v["target"] = left.into();
                request = v.to_string();
                target = left;
            }
        }
        Ok(self.conn.execute(
            "UPDATE queue SET status = 'pending', request = ?2, target = ?3, run_id = NULL, message = NULL, scheduled_at = NULL WHERE id = ?1",
            params![id, request, target],
        )? == 1)
    }

    /// 予約を一時停止しているか（エンジンが終わっても忘れないように、ここに残す）。
    pub fn queue_paused(&self) -> Result<bool> {
        Ok(self.conn.query_row("SELECT value FROM settings WHERE key = 'queue_paused'", [], |r| r.get::<_, String>(0)).optional()?.as_deref() == Some("1"))
    }

    pub fn set_queue_paused(&self, paused: bool) -> Result<()> {
        self.conn.execute(
            "INSERT INTO settings (key, value) VALUES ('queue_paused', ?1) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            [if paused { "1" } else { "0" }],
        )?;
        Ok(())
    }

    // ---- バックアップと復元 ----

    pub fn schema_version() -> i64 {
        SCHEMA_VERSION
    }

    /// 開いたままの DB を、使われていない領域を詰めた1ファイルとして書き出す。
    pub fn backup_to(&self, path: &std::path::Path) -> Result<()> {
        self.conn
            .execute("VACUUM INTO ?1", [path.display().to_string()])?;
        Ok(())
    }

    /// 別の DB ファイルの中身で、開いている DB を置き換える。古い形式なら最新に直す。
    pub fn restore_from(&mut self, path: &std::path::Path) -> Result<()> {
        self.conn.restore(
            rusqlite::MAIN_DB,
            path,
            None::<fn(rusqlite::backup::Progress)>,
        )?;
        self.migrate()
    }

    /// 画像のパスの先頭（画像フォルダの場所）を置き換える。別の PC やフォルダへ復元したとき用。
    /// 置き換えた行の数を返す。
    pub fn rebase_image_paths(&self, old_prefix: &str, new_prefix: &str) -> Result<usize> {
        if old_prefix.is_empty() || old_prefix == new_prefix {
            return Ok(0);
        }
        let mut n = 0;
        for (table, column) in [
            ("images", "path"),
            ("images", "upscaled"),
            ("xy_cells", "path"),
            // ろくろの元の画像（窯出しの画像なら画像のフォルダの中）
            ("clips", "source_path"),
        ] {
            n += self.conn.execute(
                &format!(
                    "UPDATE {table} SET {column} = ?2 || substr({column}, length(?1) + 1)
                     WHERE {column} IS NOT NULL AND substr({column}, 1, length(?1)) = ?1"
                ),
                params![old_prefix, new_prefix],
            )?;
        }
        Ok(n)
    }

    pub fn image_count(&self) -> Result<u32> {
        Ok(self
            .conn
            .query_row("SELECT COUNT(*) FROM images", [], |r| r.get(0))?)
    }

    pub fn run_status(&self, id: i64) -> Result<Option<String>> {
        Ok(self
            .conn
            .query_row("SELECT status FROM runs WHERE id = ?1", [id], |r| r.get(0))
            .optional()?)
    }

    // ---- 破綻スコアの学習 ----

    /// 学習用のサンプル: (推定タグ, ひび割れか)。タグがあり、最終判定が焼き上がりかひび割れのものだけ。
    /// 「生成に失敗」で棄却したもの（画像自体の問題ではない）は除く。
    pub fn training_samples(&self) -> Result<Vec<(Vec<String>, bool)>> {
        let mut stmt = self.conn.prepare(
            "SELECT tags, verdict, reasons FROM images WHERE tags IS NOT NULL AND verdict IN ('fired', 'cracked') ORDER BY id",
        )?;
        let rows = stmt.query_map([], |r| {
            Ok((
                r.get::<_, String>(0)?,
                r.get::<_, String>(1)?,
                r.get::<_, String>(2)?,
            ))
        })?;
        let mut out = Vec::new();
        for row in rows {
            let (tags, verdict, reasons) = row?;
            if reasons.contains("生成に失敗") {
                continue;
            }
            if let Ok(tags) = serde_json::from_str::<Vec<String>>(&tags) {
                out.push((tags, verdict == "cracked"));
            }
        }
        Ok(out)
    }

    /// 学習済みの破綻スコアのモデル（なければ None）。
    pub fn crack_model(&self) -> Result<Option<crate::crack::CrackModel>> {
        let raw: Option<String> = self
            .conn
            .query_row(
                "SELECT value FROM settings WHERE key = 'crack_model'",
                [],
                |r| r.get(0),
            )
            .optional()?;
        Ok(raw.and_then(|s| serde_json::from_str(&s).ok()))
    }

    pub fn save_crack_model(&self, m: &crate::crack::CrackModel) -> Result<()> {
        self.conn.execute(
            "INSERT INTO settings (key, value) VALUES ('crack_model', ?1) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            [serde_json::to_string(m).unwrap_or_else(|_| "null".into())],
        )?;
        Ok(())
    }

    // ---- 設定 ----

    /// 保存済みの設定。なければ既定値。読めない項目は既定値で補う。
    pub fn settings(&self) -> Result<Settings> {
        let raw: Option<String> = self
            .conn
            .query_row("SELECT value FROM settings WHERE key = 'app'", [], |r| {
                r.get(0)
            })
            .optional()?;
        let mut s: Settings = match raw {
            Some(raw) => serde_json::from_str(&raw).map_err(|e| StoreError::BrokenSettings(e.to_string()))?,
            None => Settings::default(),
        };
        s.upgrade();
        Ok(s)
    }

    pub fn save_settings(&self, s: &Settings) -> Result<()> {
        let new = serde_json::to_value(s).map_err(|e| StoreError::BrokenSettings(e.to_string()))?;
        // 今あるものを読めなければ書かない。この版が知らない項目（MediaShelf が足したもの）は残す
        self.settings()?;
        let old: Option<String> = self.conn.query_row("SELECT value FROM settings WHERE key = 'app'", [], |r| r.get(0)).optional()?;
        let mut all = old.and_then(|o| serde_json::from_str::<serde_json::Map<String, serde_json::Value>>(&o).ok()).unwrap_or_default();
        if let serde_json::Value::Object(m) = new {
            all.extend(m);
        }
        let json = serde_json::Value::Object(all).to_string();
        self.conn.execute(
            "INSERT INTO settings (key, value) VALUES ('app', ?1) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            [json],
        )?;
        Ok(())
    }

    // ---- レシピ帳 ----

    /// 新規作成（id が None）または更新。保存した id を返す。
    pub fn save_recipe(&self, id: Option<i64>, r: &RecipeInput, now: i64) -> Result<i64> {
        let tags = serde_json::to_string(&r.tags).unwrap_or_else(|_| "[]".into());
        match id {
            Some(id) => {
                self.conn.execute(
                    "UPDATE recipes SET name = ?2, body = ?3, base_model = ?4, tags = ?5, note = ?6, rating = ?7, updated_at = ?8 WHERE id = ?1",
                    params![id, r.name, r.body, base_to_str(r.base_model), tags, r.note, r.rating.min(5), now],
                )?;
                Ok(id)
            }
            None => {
                self.conn.execute(
                    "INSERT INTO recipes (name, body, base_model, tags, note, rating, updated_at) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)",
                    params![r.name, r.body, base_to_str(r.base_model), tags, r.note, r.rating.min(5), now],
                )?;
                Ok(self.conn.last_insert_rowid())
            }
        }
    }

    pub fn delete_recipe(&self, id: i64) -> Result<bool> {
        Ok(self
            .conn
            .execute("DELETE FROM recipes WHERE id = ?1", [id])?
            == 1)
    }

    /// 名前・本文・タグ・メモに `query` を含むレシピ（空なら全件）。新しく更新した順。
    pub fn list_recipes(&self, query: &str) -> Result<Vec<Recipe>> {
        let like = format!("%{}%", query.trim().replace('%', "\\%").replace('_', "\\_"));
        let mut stmt = self.conn.prepare(
            "SELECT id, name, body, base_model, tags, note, rating, uses, updated_at FROM recipes
             WHERE name LIKE ?1 ESCAPE '\\' OR body LIKE ?1 ESCAPE '\\' OR tags LIKE ?1 ESCAPE '\\' OR note LIKE ?1 ESCAPE '\\'
             ORDER BY updated_at DESC, id DESC",
        )?;
        let rows = stmt.query_map([like], |r| {
            let base: String = r.get(3)?;
            let tags: String = r.get(4)?;
            Ok(Recipe {
                id: r.get(0)?,
                name: r.get(1)?,
                body: r.get(2)?,
                base_model: base_from_str(&base),
                tags: serde_json::from_str(&tags).unwrap_or_default(),
                note: r.get(5)?,
                rating: r.get(6)?,
                uses: r.get(7)?,
                updated_at: r.get(8)?,
            })
        })?;
        Ok(rows.collect::<std::result::Result<_, _>>()?)
    }

    /// 使った回数を増やし、並び順の先頭に出す。
    pub fn mark_recipe_used(&self, id: i64, now: i64) -> Result<()> {
        self.conn.execute(
            "UPDATE recipes SET uses = uses + 1, updated_at = ?2 WHERE id = ?1",
            params![id, now],
        )?;
        Ok(())
    }

    // ---- ワイルドカード ----

    pub fn wildcards(&self) -> Result<Vec<Wildcard>> {
        let mut stmt = self
            .conn
            .prepare("SELECT name, items FROM wildcards ORDER BY name")?;
        let rows = stmt.query_map([], |r| {
            let items: String = r.get(1)?;
            Ok(Wildcard {
                name: r.get(0)?,
                items: serde_json::from_str(&items).unwrap_or_default(),
            })
        })?;
        Ok(rows.collect::<std::result::Result<_, _>>()?)
    }

    /// 候補を保存する（空行と重複は除く）。候補が空なら削除する。
    pub fn save_wildcard(&self, name: &str, items: &[String]) -> Result<()> {
        let mut clean: Vec<String> = Vec::new();
        for i in items.iter().map(|s| s.trim()).filter(|s| !s.is_empty()) {
            if !clean.iter().any(|c| c == i) {
                clean.push(i.to_string());
            }
        }
        if clean.is_empty() {
            self.conn
                .execute("DELETE FROM wildcards WHERE name = ?1", [name])?;
        } else {
            self.conn.execute(
                "INSERT INTO wildcards (name, items) VALUES (?1, ?2) ON CONFLICT(name) DO UPDATE SET items = excluded.items",
                params![name, serde_json::to_string(&clean).unwrap_or_else(|_| "[]".into())],
            )?;
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn img<'a>(path: &'a str, verdict: &'a str, reasons: &'a [String], at: i64) -> NewImage<'a> {
        NewImage {
            run_id: None,
            path,
            verdict,
            reasons,
            seed: Some(9_007_199_254_740_000),
            positive: "1girl",
            negative: "lowres",
            checkpoint: Some("a.safetensors"),
            width: 832,
            height: 1216,
            created_at: at,
            tags: None,
            steps: Some(28),
            cfg: Some(5.5),
            sampler: Some("euler"),
            scheduler: Some("normal"),
            loras: &[],
            init_image: None,
        }
    }

    #[test]
    fn keeps_explore_runs_and_combos() {
        use crate::explore::{Combo, ComboLora};
        let s = Store::open_in_memory().unwrap();
        let none: Vec<String> = vec![];
        let failed = vec!["生成に失敗: timeout".to_string()];
        let run = s.create_run("1girl", 300, 300, 5).unwrap();
        s.set_run_explore(run, "{\"explore\":{}}").unwrap();
        let plain = s.create_run("x", 4, 20, 6).unwrap();
        let combo = Combo { loras: vec![ComboLora { name: "a.safetensors".into(), strength: 0.8, trigger: None }], words: vec![("face".into(), "smile".into())] };
        let a = s.add_image(&NewImage { run_id: Some(run), ..img("1.png", "fired", &none, 10) }).unwrap();
        let b = s.add_image(&NewImage { run_id: Some(run), ..img("2.png", "cracked", &none, 11) }).unwrap();
        let c = s.add_image(&NewImage { run_id: Some(run), ..img("3.png", "cracked", &failed, 12) }).unwrap();
        s.add_image(&NewImage { run_id: Some(plain), ..img("4.png", "fired", &none, 13) }).unwrap();
        for id in [a, b, c] {
            s.set_image_combo(id, &combo).unwrap();
        }
        s.set_rating(a, 5).unwrap();
        let runs = s.explore_runs().unwrap();
        assert_eq!(runs.len(), 1);
        assert_eq!((runs[0].run_id, runs[0].images, runs[0].fired, runs[0].cracked, runs[0].rated), (run, 2, 1, 1, 1));
        let imgs = s.explore_images(Some(run)).unwrap();
        assert_eq!(imgs.iter().map(|i| i.id).collect::<Vec<_>>(), vec![a, b]);
        assert_eq!(imgs[0].combo, combo);
        let out = s.explore_outcomes(None).unwrap();
        assert_eq!(out.len(), 2);
        assert_eq!(out.iter().map(|o| o.rating).sum::<i64>(), 5);
    }

    #[test]
    fn unseen_nights_are_left_out_until_something_is_judged() {
        use crate::explore::{Combo, ComboLora};
        let s = Store::open_in_memory().unwrap();
        let none: Vec<String> = vec![];
        let run = s.create_run("1girl", 300, 300, 5).unwrap();
        s.set_run_explore(run, "{}").unwrap();
        let plain = s.create_run("x", 4, 20, 6).unwrap();
        let combo = Combo { loras: vec![ComboLora { name: "a.safetensors".into(), strength: 0.8, trigger: None }], words: vec![] };
        let ids: Vec<i64> = (0..3).map(|k| s.add_image(&NewImage { run_id: Some(run), ..img(&format!("{k}.png"), "fired", &none, 10 + k) }).unwrap()).collect();
        for id in &ids {
            s.set_image_combo(*id, &combo).unwrap();
        }
        // ふだんの焼成の★のない焼き上がりは数える
        s.add_image(&NewImage { run_id: Some(plain), ..img("p.png", "fired", &none, 20) }).unwrap();
        // まだ何もしていない夜なべは、分析にも夜なべの見込みにも数えない
        assert_eq!(s.trend_rows().unwrap().len(), 1);
        assert_eq!(s.compat_rows().unwrap().len(), 1);
        assert_eq!(s.unseen_count().unwrap(), 3);
        assert!(s.explore_outcomes(None).unwrap().iter().all(|o| !o.reviewed));
        // 1 枚を棄却したら、その回は見たとみなし、残したものも数える
        s.set_verdict(ids[0], "cracked").unwrap();
        assert_eq!(s.trend_rows().unwrap().len(), 4);
        assert_eq!(s.compat_rows().unwrap().len(), 4);
        assert_eq!(s.unseen_count().unwrap(), 0);
        let out = s.explore_outcomes(Some(run)).unwrap();
        assert!(out.iter().all(|o| o.reviewed));
        assert_eq!(out.iter().filter_map(|o| o.score()).map(|(g, b)| g + b).sum::<f64>(), 3.0);
        assert_eq!(s.trend_rows().unwrap().iter().filter(|r| r.combo.is_some()).count(), 3);
    }

    #[test]
    fn marks_and_god() {
        use crate::explore::{Combo, ComboLora, GOD};
        const BROKEN: &str = "破綻（手・顔・体）";
        let s = Store::open_in_memory().unwrap();
        let none: Vec<String> = vec![];
        let run = s.create_run("1girl", 300, 300, 5).unwrap();
        s.set_run_explore(run, "{}").unwrap();
        let combo = Combo { loras: vec![ComboLora { name: "a.safetensors".into(), strength: 0.8, trigger: None }], words: vec![] };
        let ids: Vec<i64> = (0..3).map(|k| s.add_image(&NewImage { run_id: Some(run), ..img(&format!("{k}.png"), "fired", &none, 10 + k) }).unwrap()).collect();
        for id in &ids {
            s.set_image_combo(*id, &combo).unwrap();
        }
        assert_eq!(s.unseen_count().unwrap(), 3);
        assert_eq!(s.explore_runs().unwrap()[0].left, 3);
        // 印（★の理由）を付けたら、その回は見たとみなす。★のない焼き上がりは残したもの（★3 と同じ）として数える
        assert!(s.set_marks(ids[0], &[BROKEN.into(), " ".into(), BROKEN.into()]).unwrap());
        assert_eq!(s.unseen_count().unwrap(), 0);
        // 夜なべの一覧の「未評価」: ★のない焼き上がりの数（★の理由だけでは減らない。チェックの「まだ★のないものだけ」と同じ）
        assert_eq!(s.explore_runs().unwrap()[0].left, 3);
        assert_eq!(s.trend_rows().unwrap().len(), 3);
        assert_eq!(s.compat_rows().unwrap().len(), 3);
        let imgs = s.explore_images(Some(run)).unwrap();
        assert_eq!(imgs[0].marks, vec![BROKEN.to_string()]);
        assert!(imgs[1].marks.is_empty());
        let out = s.explore_outcomes(Some(run)).unwrap();
        assert!(out.iter().all(|o| o.reviewed));
        assert_eq!(out.iter().filter_map(|o| o.score()).count(), 3);
        // 前の版の「飽きた」は読むときに捨て、数え方にも効かない（DB の値は残す）。新しくは付けない
        s.conn.execute("UPDATE images SET marks = '[\"飽きた\"]' WHERE id = ?1", params![ids[1]]).unwrap();
        assert!(s.explore_images(Some(run)).unwrap()[1].marks.is_empty());
        assert!(s.image(ids[1]).unwrap().unwrap().marks.is_empty());
        assert_eq!(s.explore_outcomes(Some(run)).unwrap().iter().filter_map(|o| o.score()).count(), 3);
        assert_eq!(s.trend_rows().unwrap().len(), 3);
        assert!(s.set_marks(ids[1], &["飽きた".into(), BROKEN.into()]).unwrap());
        let raw: Option<String> = s.conn.query_row("SELECT marks FROM images WHERE id = ?1", params![ids[1]], |r| r.get(0)).unwrap();
        assert_eq!(raw.as_deref(), Some("[\"破綻（手・顔・体）\"]"));
        assert!(s.set_marks(ids[1], &[]).unwrap());
        // ★を付けても分析の枚数は同じ。印を空にすると消える
        s.set_rating(ids[0], 2).unwrap();
        assert_eq!(s.trend_rows().unwrap().len(), 3);
        assert!(s.set_marks(ids[0], &[]).unwrap());
        assert!(s.explore_images(Some(run)).unwrap()[0].marks.is_empty());
        // 神（★6）まで付けられ、それより上は神にする
        s.set_rating(ids[1], 9).unwrap();
        assert_eq!(s.explore_images(Some(run)).unwrap()[1].rating, GOD);
        assert_eq!(s.explore_runs().unwrap()[0].left, 1);
        assert!(!s.set_marks(9999, &[BROKEN.into()]).unwrap());
    }

    #[test]
    fn lora_shots_groups_images_by_star() {
        use crate::explore::GOD;
        let s = Store::open_in_memory().unwrap();
        let none: Vec<String> = vec![];
        let failed = vec!["生成に失敗: timeout".to_string()];
        let style = vec![r"Illustrious\Style.safetensors".to_string(), "other.safetensors".to_string()];
        let other = vec!["other.safetensors".to_string()];
        let add = |path: &str, verdict: &str, loras: &[String], at: i64, rating: u8| {
            let id = s.add_image(&NewImage { loras, ..img(path, verdict, &none, at) }).unwrap();
            if rating > 0 {
                s.set_rating(id, rating).unwrap();
            }
            id
        };
        let god = add("g.png", "fired", &style, 10, GOD as u8);
        let five_old = add("5a.png", "fired", &style, 20, 5);
        let five_new = add("5b.png", "fired", &style, 30, 5);
        let unrated = add("0.png", "fired", &style, 40, 0);
        let rejected = add("x.png", "cracked", &style, 50, 0);
        let rated_rejected = add("x2.png", "cracked", &style, 60, 2);
        // ほかの LoRA だけのもの・生成に失敗したもの・ファイルを消したものは並べない（消したものは数える）
        add("o.png", "fired", &other, 70, 5);
        s.add_image(&NewImage { loras: &style, ..img("f.png", "cracked", &failed, 80) }).unwrap();
        let gone = add("d.png", "fired", &style, 90, 4);
        s.mark_files_deleted(&[gone]).unwrap();
        // 別のモデルで焼いたもの（分析でモデルを選んだら、そのモデルのものだけ）
        let sdxl = s.add_image(&NewImage { checkpoint: Some(r"SDXL\B.safetensors"), loras: &style, ..img("m.png", "fired", &none, 110) }).unwrap();
        // 壊れた loras があっても読める
        let broken = add("b.png", "fired", &none, 100, 0);
        s.conn.execute("UPDATE images SET loras = 'not json' WHERE id = ?1", [broken]).unwrap();

        let got = s.lora_shots(r"Illustrious\Style.safetensors", None, None, 0, 10).unwrap();
        let rows: Vec<(i64, u32, Vec<i64>)> = got.rows.iter().map(|r| (r.star, r.count, r.images.iter().map(|i| i.id).collect())).collect();
        assert_eq!(
            rows,
            vec![
                (GOD, 1, vec![god]),
                (5, 2, vec![five_new, five_old]),
                (2, 1, vec![rated_rejected]),
                (0, 2, vec![sdxl, unrated]),
                (-1, 1, vec![rejected]),
            ]
        );
        assert_eq!(got.missing, 1);
        let by_model = s.lora_shots(r"Illustrious\Style.safetensors", Some(" sdxl/b.SAFETENSORS "), None, 0, 10).unwrap();
        assert_eq!(by_model.rows.iter().map(|r| (r.star, r.count, r.images[0].id)).collect::<Vec<_>>(), vec![(0, 1, sdxl)]);
        assert_eq!(by_model.missing, 0);
        let a_only = s.lora_shots(r"Illustrious\Style.safetensors", Some("a.safetensors"), None, 0, 10).unwrap();
        assert_eq!(a_only.rows.iter().map(|r| r.count).sum::<u32>(), 6);
        assert_eq!(a_only.missing, 1);
        assert_eq!(got.rows[1].images[0].path, "5b.png");

        // ★ごとに limit 枚まで。もっと見るは、その★だけを offset から
        let first = s.lora_shots(r"Illustrious\Style.safetensors", None, None, 0, 1).unwrap();
        assert_eq!(first.rows.iter().map(|r| (r.star, r.count, r.images.len())).collect::<Vec<_>>(), vec![(GOD, 1, 1), (5, 2, 1), (2, 1, 1), (0, 2, 1), (-1, 1, 1)]);
        let more = s.lora_shots(r"Illustrious\Style.safetensors", None, Some(5), 1, 10).unwrap();
        assert_eq!(more.rows.len(), 1);
        assert_eq!((more.rows[0].star, more.rows[0].count, more.rows[0].images[0].id), (5, 2, five_old));
        assert!(s.lora_shots(r"Illustrious\Style.safetensors", None, Some(5), 2, 10).unwrap().rows.is_empty());

        // 名前は焼いたときのまま（フォルダーの区切りや大文字小文字が違えば別のもの）。知らない LoRA は空
        assert!(s.lora_shots("Illustrious/Style.safetensors", None, None, 0, 10).unwrap().rows.is_empty());
        let none_got = s.lora_shots("nothing.safetensors", None, None, 0, 10).unwrap();
        assert!(none_got.rows.is_empty() && none_got.missing == 0);
        // ほかの LoRA と一緒に入れた画像も、その LoRA の画像として並べる（style の 7 枚と other だけの 1 枚）
        let o = s.lora_shots("other.safetensors", None, None, 0, 10).unwrap();
        assert_eq!(o.rows.iter().map(|r| r.count).sum::<u32>(), 8);
    }

    #[test]
    fn counts_material_usage() {
        let s = Store::open_in_memory().unwrap();
        let none: Vec<String> = vec![];
        let failed = vec!["生成に失敗: timeout".to_string()];
        let loras = vec![r"Illustrious\Style.safetensors".to_string()];
        s.add_image(&NewImage { checkpoint: Some(r"SDXL\a.safetensors"), loras: &loras, ..img("1.png", "fired", &none, 10) }).unwrap();
        s.add_image(&NewImage { loras: &loras, ..img("2.png", "cracked", &none, 30) }).unwrap();
        // 生成に失敗したものは数えない
        s.add_image(&NewImage { loras: &loras, ..img("3.png", "cracked", &failed, 40) }).unwrap();
        let got = s.material_usage().unwrap();
        let a = got.iter().find(|u| u.key == "a").unwrap();
        assert_eq!((a.images, a.fired, a.clips, a.last_used), (2, 1, 0, 30));
        let style = got.iter().find(|u| u.key == "style").unwrap();
        assert_eq!((style.images, style.fired), (2, 1));
        assert_eq!(usage_key("loras/Foo.Bar.safetensors"), "foo.bar");
        assert_eq!(usage_key(r"x\y.gguf"), "y");
    }

    #[test]
    fn remembers_the_img2img_source() {
        let s = Store::open_in_memory().unwrap();
        let none: Vec<String> = Vec::new();
        let id = s
            .add_image(&NewImage { init_image: Some((r"C:\pictures\rain.png", 0.55)), ..img("a.png", "fired", &none, 1) })
            .unwrap();
        let plain = s.add_image(&img("b.png", "fired", &none, 2)).unwrap();
        let got = s.image(id).unwrap().unwrap();
        assert_eq!(got.init_image.as_deref(), Some(r"C:\pictures\rain.png"));
        assert!((got.init_denoise.unwrap() - 0.55).abs() < 1e-6);
        let got = s.image(plain).unwrap().unwrap();
        assert_eq!((got.init_image, got.init_denoise), (None, None));
    }

    #[test]
    fn records_sampling_upscale_and_trend_rows() {
        let s = Store::open_in_memory().unwrap();
        let none: Vec<String> = vec![];
        let failed = vec!["生成に失敗: timeout".to_string()];
        let loras = vec!["style.safetensors".to_string()];
        let id = s
            .add_image(&NewImage {
                loras: &loras,
                ..img("a.png", "fired", &none, 1)
            })
            .unwrap();
        s.add_image(&img("b.png", "cracked", &failed, 2)).unwrap();
        s.set_rating(id, 5).unwrap();
        assert!(s.set_upscaled(id, "a-up.png").unwrap());
        let rec = s.image(id).unwrap().unwrap();
        assert_eq!(
            (rec.steps, rec.cfg, rec.sampler.as_deref()),
            (Some(28), Some(5.5), Some("euler"))
        );
        assert_eq!(rec.loras, loras);
        assert!(rec.review.is_none());
        let review = crate::llm::Review {
            score: 4,
            follows: true,
            issues: vec![],
            note: "よい".into(),
        };
        assert!(s.set_review(id, &review).unwrap());
        assert_eq!(s.image(id).unwrap().unwrap().review, Some(review));
        assert_eq!(
            s.image(id).unwrap().unwrap().upscaled.as_deref(),
            Some("a-up.png")
        );

        let rows = s.trend_rows().unwrap();
        assert_eq!(rows.len(), 1, "生成に失敗したものは除く");
        assert_eq!(
            (rows[0].steps, rows[0].cfg, rows[0].rating),
            (Some(28), Some(5.5), 5)
        );
        assert_eq!(rows[0].loras, loras);
        let compat = s.compat_rows().unwrap();
        assert_eq!(compat.len(), 1, "相性のチェックでも、生成に失敗したものは除く");
        assert_eq!((compat[0].verdict.as_str(), &compat[0].loras), (rows[0].verdict.as_str(), &loras));
        assert_eq!(compat[0].checkpoint, rows[0].checkpoint);
        assert_eq!(s.images_by_ids(&[999, id]).unwrap().len(), 1);
    }

    #[test]
    fn filters_images_by_tags_and_day() {
        let s = Store::open_in_memory().unwrap();
        let none: Vec<String> = vec![];
        let tagger = vec!["umbrella".to_string()];
        // 2026-11-06 12:00 と 2026-11-07 12:00（この PC の時刻で日付を分けるため、日の真ん中にする）
        let day1 = local_noon(2026, 11, 6);
        let day2 = local_noon(2026, 11, 7);
        s.add_image(&NewImage {
            positive: "masterpiece, 1girl, (green hair:1.2), night",
            ..img("a.png", "fired", &none, day1)
        })
        .unwrap();
        s.add_image(&NewImage {
            positive: "1girl, Green_Hair, rain",
            tags: Some(&tagger),
            ..img("b.png", "fired", &none, day2)
        })
        .unwrap();
        s.add_image(&NewImage {
            positive: "1boy, rain",
            ..img("c.png", "cracked", &none, day2)
        })
        .unwrap();

        let q = |tags: &[&str], day: Option<&str>, filter: ImageFilter| ImageQuery {
            filter,
            tags: tags.iter().map(|t| t.to_string()).collect(),
            day: day.map(String::from),
            stars: vec![],
        };
        let paths = |v: Vec<ImageRecord>| v.into_iter().map(|i| i.path).collect::<Vec<_>>();
        // 重みや _ の書き方の違いはそろえて比べる。品質タグは数えない
        assert_eq!(
            paths(
                s.query_images(&q(&["green hair"], None, ImageFilter::Fired), 10, 0)
                    .unwrap()
            ),
            ["b.png", "a.png"]
        );
        assert_eq!(
            paths(
                s.query_images(&q(&["green hair", "rain"], None, ImageFilter::All), 10, 0)
                    .unwrap()
            ),
            ["b.png"]
        );
        // タガーのタグでも探せる
        assert_eq!(
            paths(
                s.query_images(&q(&["umbrella"], None, ImageFilter::All), 10, 0)
                    .unwrap()
            ),
            ["b.png"]
        );
        assert_eq!(
            paths(
                s.query_images(&q(&[], Some("2026-11-07"), ImageFilter::All), 10, 0)
                    .unwrap()
            ),
            ["c.png", "b.png"]
        );
        assert_eq!(
            paths(
                s.query_images(
                    &q(&["rain"], Some("2026-11-07"), ImageFilter::Rejected),
                    10,
                    0
                )
                .unwrap()
            ),
            ["c.png"]
        );
        // おかしな日付は無視する
        assert_eq!(
            s.query_images(&q(&[], Some("x' OR 1=1 --"), ImageFilter::All), 10, 0)
                .unwrap()
                .len(),
            3
        );

        let f = s
            .image_facets(&q(&["1girl"], None, ImageFilter::All), 10)
            .unwrap();
        assert_eq!(
            f.days
                .iter()
                .map(|d| (d.day.as_str(), d.count))
                .collect::<Vec<_>>(),
            [("2026-11-07", 1), ("2026-11-06", 1)]
        );
        assert_eq!(
            f.tags[0],
            TagCount {
                tag: "green hair".into(),
                count: 2
            }
        );
        assert!(
            !f.tags
                .iter()
                .any(|t| t.tag == "masterpiece" || t.tag == "1girl"),
            "品質タグと選んだタグは候補に出さない"
        );
        let f = s
            .image_facets(&q(&[], Some("2026-11-06"), ImageFilter::All), 10)
            .unwrap();
        assert_eq!(f.days.len(), 2, "日の候補は、日で絞る前の数");
        assert!(f.tags.iter().all(|t| t.count == 1) && f.tags.iter().any(|t| t.tag == "night"));
    }

    /// この PC の時刻で、その日の正午の Unix 時刻（SQLite の localtime と同じ日付になる）。
    fn local_noon(y: i32, m: u32, d: u32) -> i64 {
        let s = Store::open_in_memory().unwrap();
        s.conn
            .query_row(
                "SELECT CAST(strftime('%s', ?1, 'utc') AS INTEGER)",
                [format!("{y:04}-{m:02}-{d:02} 12:00:00")],
                |r| r.get(0),
            )
            .unwrap()
    }

    #[test]
    fn runs_the_queue_in_order_and_on_time() {
        let s = Store::open_in_memory().unwrap();
        let a = s.enqueue("A", 4, "{\"a\":1}", None, 1).unwrap();
        let b = s.enqueue("B", 2, "{}", Some(500), 2).unwrap();
        let c = s.enqueue("C", 1, "{}", None, 3).unwrap();
        assert_eq!(
            s.next_due(100).unwrap().unwrap(),
            (a, "{\"a\":1}".to_string(), "fire".to_string())
        );

        // C を前へ: A, C, B
        assert!(s.move_queued(c, true).unwrap());
        assert!(
            !s.move_queued(a, true).unwrap(),
            "先頭はそれ以上前に行けない"
        );
        s.mark_queue_running(a, 77).unwrap();
        assert_eq!(s.queue_running().unwrap(), vec![(a, 77, "fire".to_string())]);
        assert_eq!(s.next_due(100).unwrap().unwrap().0, c);
        assert!(!s.cancel_queued(a).unwrap(), "生成中は取り消せない");

        s.finish_queue(a, "done", None).unwrap();
        assert!(s.cancel_queued(c).unwrap());
        assert!(s.next_due(100).unwrap().is_none(), "B は 500 秒まで待つ");
        assert_eq!(s.next_due(500).unwrap().unwrap().0, b);

        let list = s.queue(10).unwrap();
        assert_eq!(
            list.iter().map(|q| q.label.as_str()).collect::<Vec<_>>(),
            ["B", "A"]
        );
        // 焼き終えた A は消え、待っている B は残る（取り消した C はもうない）
        assert_eq!(s.clear_done_queue().unwrap(), 1);
        assert_eq!(s.queue(10).unwrap().iter().map(|q| q.label.as_str()).collect::<Vec<_>>(), ["B"]);
        s.mark_queue_running(b, 78).unwrap();
        assert_eq!(s.close_stale_queue().unwrap(), 1);
        assert_eq!(s.clear_finished_queue().unwrap(), 1);
        assert!(s.queue(10).unwrap().is_empty());
    }

    #[test]
    fn tells_the_queue_watcher_when_to_look_next() {
        let s = Store::open_in_memory().unwrap();
        assert_eq!(s.queue_wait_hint(100, false).unwrap(), None, "空なら起こされるまで眠る");
        let b = s.enqueue("B", 1, "{}", Some(500), 1).unwrap();
        assert_eq!(s.queue_wait_hint(100, false).unwrap(), Some(400), "時刻を決めた待ちだけなら、その時刻まで");
        assert_eq!(s.queue_wait_hint(100, true).unwrap(), None, "止めている間は待ちを見ない");
        assert_eq!(s.queue_wait_hint(600, false).unwrap(), Some(0));
        let a = s.enqueue("A", 1, "{}", None, 2).unwrap();
        assert_eq!(s.queue_wait_hint(100, false).unwrap(), Some(0), "順番が来ている待ちがある");
        s.mark_queue_running(a, 7).unwrap();
        assert_eq!(s.queue_wait_hint(100, true).unwrap(), Some(0), "生成中のものは止めていても見る");
        s.finish_queue(a, "done", None).unwrap();
        assert!(s.cancel_queued(b).unwrap());
        assert_eq!(s.queue_wait_hint(100, false).unwrap(), None);
    }

    #[test]
    fn lists_folders_that_hold_images() {
        let s = Store::open_in_memory().unwrap();
        let none: Vec<String> = vec![];
        s.add_image(&img("/a/images/run-1/1.png", "fired", &none, 1))
            .unwrap();
        s.add_image(&img("/a/images/run-2/1.png", "fired", &none, 1))
            .unwrap();
        s.add_image(&img("/b/images/run-3/1.png", "fired", &none, 1))
            .unwrap();
        // Windows の区切り（\）でも同じ。消したファイルの場所は数えない
        s.add_image(&img(r"C:\Kiln\images\run-4\0001.png", "fired", &none, 1))
            .unwrap();
        s.add_image(&img(r"C:\Kiln\images\run-5\0001.png", "fired", &none, 1))
            .unwrap();
        let roots = s.image_roots().unwrap();
        assert_eq!(roots.len(), 3, "{roots:?}");
        assert!(roots.contains(&std::path::PathBuf::from("/a/images")));
        assert!(roots.contains(&std::path::PathBuf::from("/b/images")));
        assert!(roots.contains(&std::path::PathBuf::from(r"C:\Kiln\images")));
    }

    #[test]
    fn hides_deleted_files_but_keeps_training_data() {
        let s = Store::open_in_memory().unwrap();
        let none: Vec<String> = vec![];
        let tags = vec!["bad hands".to_string()];
        let old = s
            .add_image(&NewImage {
                tags: Some(&tags),
                ..img("old.png", "cracked", &none, 10)
            })
            .unwrap();
        let rated = s
            .add_image(&img("rated.png", "cracked", &none, 10))
            .unwrap();
        s.set_rating(rated, 3).unwrap();
        s.add_image(&img("new.png", "bisque", &none, 500)).unwrap();
        s.add_image(&img("fired.png", "fired", &none, 10)).unwrap();

        let cands = s.deletable_rejected(100).unwrap();
        assert_eq!(
            cands.iter().map(|c| c.1.as_str()).collect::<Vec<_>>(),
            ["old.png"],
            "★付き・新しい・採用は残す"
        );
        assert_eq!(s.mark_files_deleted(&[old]).unwrap(), 1);
        assert_eq!(s.counts().unwrap().cracked, 1);
        assert_eq!(
            s.list_images(ImageFilter::Rejected, 10, 0).unwrap().len(),
            2
        );
        assert_eq!(s.image_files().unwrap().len(), 3);
        assert_eq!(s.training_samples().unwrap().len(), 1, "記録は学習に残る");
    }

    #[test]
    fn stores_character_sheets() {
        use crate::workflow::LoraSpec;
        let s = Store::open_in_memory().unwrap();
        let input = CharacterInput {
            name: " ミナ ".into(),
            base_model: BaseModel::Illustrious,
            tags: "1girl, silver hair, red eyes ".into(),
            loras: vec![LoraSpec {
                name: "mina.safetensors".into(),
                strength: 0.8,
            }],
            checkpoint: Some("  ".into()),
            note: String::new(),
        };
        let id = s.save_character(None, &input, 1).unwrap();
        let c = &s.characters().unwrap()[0];
        assert_eq!(
            (c.name.as_str(), c.tags.as_str(), c.checkpoint.clone()),
            ("ミナ", "1girl, silver hair, red eyes", None)
        );
        assert_eq!(c.loras[0].strength, 0.8);
        s.save_character(
            Some(id),
            &CharacterInput {
                checkpoint: Some("a.safetensors".into()),
                ..input
            },
            2,
        )
        .unwrap();
        assert_eq!(
            s.characters().unwrap()[0].checkpoint.as_deref(),
            Some("a.safetensors")
        );
        assert!(s.delete_character(id).unwrap());
        assert!(s.characters().unwrap().is_empty());
    }

    #[test]
    fn upgrades_from_every_older_version() {
        assert_eq!(MIGRATIONS.last().unwrap().0, SCHEMA_VERSION);
        assert!(
            MIGRATIONS.windows(2).all(|w| w[1].0 == w[0].0 + 1),
            "番号は 1 ずつ"
        );
        let dir = std::env::temp_dir().join(format!("kiln-migrate-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        for from in 0..SCHEMA_VERSION {
            let path = dir.join(format!("v{from}.db"));
            let _ = std::fs::remove_file(&path);
            {
                let old = Store {
                    conn: Connection::open(&path).unwrap(),
                };
                old.migrate_to(from).unwrap();
            }
            let s = Store::open(&path).unwrap();
            let v: i64 = s
                .conn
                .query_row("PRAGMA user_version", [], |r| r.get(0))
                .unwrap();
            assert_eq!(v, SCHEMA_VERSION, "v{from} から");
            s.add_image(&img("a.png", "fired", &[], 1)).unwrap();
            // もう一度開いても何もしない
            drop(s);
            Store::open(&path).unwrap();
        }
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn stores_workflows_by_name() {
        let s = Store::open_in_memory().unwrap();
        let a = s.save_workflow(" hires ", "{\"1\":{}}", 1).unwrap();
        let b = s.save_workflow("hires", "{\"2\":{}}", 2).unwrap();
        assert_eq!(a, b, "同じ名前は上書き");
        s.save_workflow("anime", "{}", 3).unwrap();
        let list = s.workflows().unwrap();
        assert_eq!(
            list.iter().map(|w| w.1.as_str()).collect::<Vec<_>>(),
            ["anime", "hires"]
        );
        assert_eq!(s.workflow_json(a).unwrap().as_deref(), Some("{\"2\":{}}"));
        assert!(s.delete_workflow(a).unwrap());
        assert!(s.workflow_json(a).unwrap().is_none());
    }

    #[test]
    fn stores_xy_runs_and_cells() {
        use crate::xy::{Axis, AxisKind, XyPlan};
        let s = Store::open_in_memory().unwrap();
        let plan = XyPlan {
            base: Default::default(),
            x: Axis {
                kind: AxisKind::LoraStrength { index: 0 },
                values: vec!["0.5".into(), "1".into()],
            },
            y: None,
        };
        let id = s.create_xy(&plan, 10).unwrap();
        s.add_xy_cell(id, 1, 0, None, Some("timeout")).unwrap();
        s.add_xy_cell(id, 0, 0, Some("x0.png"), None).unwrap();
        s.add_xy_cell(id, 1, 0, Some("x1.png"), None).unwrap(); // やり直しは上書き
        assert_eq!(s.close_stale_xy().unwrap(), 1);
        assert_eq!(s.xy(id).unwrap().unwrap().status, "cancelled");
        s.finish_xy(id, "done").unwrap();
        let x = s.xy(id).unwrap().unwrap();
        assert_eq!(x.plan, plan);
        assert_eq!(x.status, "done");
        assert_eq!(x.cells.len(), 2);
        assert_eq!(
            (x.cells[1].path.as_deref(), x.cells[1].error.as_deref()),
            (Some("x1.png"), None)
        );
        assert_eq!(s.list_xy(10).unwrap().len(), 1);
        assert!(s.delete_xy(id).unwrap());
        assert!(s.xy(id).unwrap().is_none());
    }

    #[test]
    fn stores_and_lists_images_by_verdict() {
        let s = Store::open_in_memory().unwrap();
        let none: Vec<String> = vec![];
        let why = vec!["破綻スコア 0.60（上限 0.40）".to_string()];
        s.add_image(&img("a.png", "fired", &none, 1)).unwrap();
        s.add_image(&img("b.png", "cracked", &why, 2)).unwrap();
        s.add_image(&img("c.png", "bisque", &none, 3)).unwrap();

        let fired = s.list_images(ImageFilter::Fired, 50, 0).unwrap();
        assert_eq!(fired.len(), 1);
        assert_eq!(fired[0].seed, Some(9_007_199_254_740_000));

        let rejected = s.list_images(ImageFilter::Rejected, 50, 0).unwrap();
        assert_eq!(
            rejected.iter().map(|r| r.path.as_str()).collect::<Vec<_>>(),
            vec!["c.png", "b.png"]
        );
        assert_eq!(rejected[1].reasons, why);

        assert_eq!(
            s.counts().unwrap(),
            Counts {
                fired: 1,
                cracked: 1,
                bisque: 1
            }
        );
        let one = s.image(rejected[1].id).unwrap().unwrap();
        assert_eq!(one.path, "b.png");
        assert_eq!(s.image(999).unwrap(), None);
        assert_eq!(s.list_images(ImageFilter::All, 2, 1).unwrap().len(), 2);
    }

    #[test]
    fn rating_and_verdict_can_be_corrected() {
        let s = Store::open_in_memory().unwrap();
        let id = s.add_image(&img("a.png", "bisque", &[], 1)).unwrap();
        assert!(s.set_rating(id, 9).unwrap());
        assert!(s.set_verdict(id, "fired").unwrap());
        let r = &s.list_images(ImageFilter::Fired, 10, 0).unwrap()[0];
        // ★の上限は神（6）
        assert_eq!((r.rating, r.verdict.as_str()), (6, "fired"));
        assert!(!s.set_rating(999, 3).unwrap());
    }

    #[test]
    fn exports_corrections_as_csv() {
        let s = Store::open_in_memory().unwrap();
        let why = vec!["破綻スコア 0.60, 上限".to_string()];
        s.add_image(&img("a.png", "fired", &[], 1)).unwrap();
        let b = s.add_image(&img("b,2.png", "cracked", &why, 2)).unwrap();
        s.set_verdict(b, "fired").unwrap(); // 誤判定を訂正
        let out = std::env::temp_dir().join(format!("kiln-train-{}.csv", std::process::id()));
        assert_eq!(s.export_training_csv(&out).unwrap(), 2);
        let text = std::fs::read_to_string(&out).unwrap();
        let lines: Vec<&str> = text.lines().collect();
        assert_eq!(
            lines[0],
            "path,auto_verdict,verdict,corrected,rating,reasons"
        );
        assert_eq!(lines[1], "a.png,fired,fired,0,0,");
        assert_eq!(
            lines[2],
            "\"b,2.png\",cracked,fired,1,0,\"破綻スコア 0.60, 上限\""
        );
        std::fs::remove_file(&out).ok();
    }

    #[test]
    fn training_samples_use_final_verdict_and_skip_failures() {
        let s = Store::open_in_memory().unwrap();
        let t = vec!["1girl".to_string(), "holding".to_string()];
        let failed = vec!["生成に失敗: CUDA out of memory".to_string()];
        let mut a = img("a.png", "fired", &[], 1);
        a.tags = Some(&t);
        s.add_image(&a).unwrap();
        let mut b = img("b.png", "fired", &[], 2);
        b.tags = Some(&t);
        let b_id = s.add_image(&b).unwrap();
        s.set_verdict(b_id, "cracked").unwrap(); // 手で訂正
        let mut c = img("c.png", "cracked", &failed, 3);
        c.tags = Some(&t);
        s.add_image(&c).unwrap();
        s.add_image(&img("d.png", "fired", &[], 4)).unwrap(); // タグなし
        let mut e = img("e.png", "bisque", &[], 5);
        e.tags = Some(&t);
        s.add_image(&e).unwrap();
        assert_eq!(
            s.training_samples().unwrap(),
            vec![(t.clone(), false), (t.clone(), true)]
        );
        assert_eq!(s.image(b_id).unwrap().unwrap().tags, t);
        assert_eq!(s.crack_model().unwrap(), None);
    }

    #[test]
    fn runs_are_recorded() {
        let s = Store::open_in_memory().unwrap();
        let id = s.create_run("1girl", 10, 50, 100).unwrap();
        assert_eq!(s.run_status(id).unwrap().as_deref(), Some("running"));
        s.finish_run(
            id,
            "done",
            Counts {
                fired: 10,
                cracked: 3,
                bisque: 2,
            },
            200,
        )
        .unwrap();
        assert_eq!(s.run_status(id).unwrap().as_deref(), Some("done"));
        assert_eq!(s.run_status(999).unwrap(), None);
    }

    #[test]
    fn settings_round_trip() {
        let s = Store::open_in_memory().unwrap();
        assert_eq!(s.settings().unwrap(), Settings::default());
        let mut cfg = Settings::default();
        cfg.llm.model = "qwen3:8b".into();
        cfg.default_target = 10;
        s.save_settings(&cfg).unwrap();
        s.save_settings(&cfg).unwrap(); // 2回目は上書き
        assert_eq!(s.settings().unwrap(), cfg);
        // 前の既定値の Civitai（civitai.com）は、読み込むと civitai.red になる
        cfg.civitai_base = "https://civitai.com".into();
        s.save_settings(&cfg).unwrap();
        assert_eq!(s.settings().unwrap().civitai_base, "https://civitai.red");
    }

    #[test]
    fn kiln_out_lists_fired_images_and_refs_together() {
        use crate::civitai_page::ImageGen;
        let s = Store::open_in_memory().unwrap();
        let none: Vec<String> = Vec::new();
        let fired = s
            .add_image(&NewImage { positive: "1girl, rain, station", ..img("a.png", "fired", &none, 100) })
            .unwrap();
        let cracked = s
            .add_image(&NewImage { positive: "1girl, rain", ..img("b.png", "cracked", &none, 300) })
            .unwrap();
        let add_ref = |id: u64, prompt: &str, at: i64| {
            let g = ImageGen { image_id: id, media: "image".into(), prompt: prompt.into(), ..Default::default() };
            let sid = id.to_string();
            s.add_ref(&NewRef {
                source: "civitai",
                source_id: &sid,
                post_id: Some("5"),
                page_url: "https://civitai.red/images/1",
                file: &format!("refs/civitai/5/{id}.png"),
                thumb: None,
                generation: &g,
                saved_at: at,
            })
            .unwrap()
        };
        let r1 = add_ref(1, "masterpiece, 1girl, rain, BREAK umbrella", 200);
        let r2 = add_ref(2, "1boy, city", 50);
        let ids = |q: &OutQuery, limit: u32| {
            s.out_items(q, limit)
                .unwrap()
                .into_iter()
                .map(|i| match i {
                    OutItem::Image(x) => format!("i{}", x.id),
                    OutItem::Ref(r) => format!("r{}", r.id),
                })
                .collect::<Vec<_>>()
        };
        let q = |filter: OutFilter, tags: &[&str]| OutQuery {
            filter,
            tags: tags.iter().map(|t| t.to_string()).collect(),
            day: None,
            stars: vec![],
        };
        let (i_fired, i_cracked, r_1, r_2) = (format!("i{fired}"), format!("i{cracked}"), format!("r{r1}"), format!("r{r2}"));
        // すべて = 焼き上がりと作例（新しい順。ひび割れ・素焼きは入れない）
        assert_eq!(ids(&q(OutFilter::All, &[]), 10), vec![r_1.clone(), i_fired.clone(), r_2.clone()]);
        assert_eq!(ids(&q(OutFilter::Refs, &[]), 10), vec![r_1.clone(), r_2.clone()]);
        assert_eq!(ids(&q(OutFilter::Fired, &[]), 10), vec![i_fired.clone()]);
        assert_eq!(ids(&q(OutFilter::Rejected, &[]), 10), vec![i_cracked]);
        // 同じタグで、焼いた画像と作例をまとめて絞る（品質タグと BREAK はタグにしない）
        assert_eq!(ids(&q(OutFilter::All, &["rain"]), 10), vec![r_1.clone(), i_fired]);
        assert_eq!(ids(&q(OutFilter::All, &["Rain", "umbrella"]), 10), vec![r_1]);
        assert_eq!(ids(&q(OutFilter::All, &[]), 2).len(), 2, "合わせたあとで件数を切る");
        let f = s.out_facets(&q(OutFilter::All, &[]), 10).unwrap();
        let count = |t: &str| f.tags.iter().find(|c| c.tag == t).map(|c| c.count);
        assert_eq!((count("1girl"), count("rain"), count("1boy")), (Some(2), Some(2), Some(1)));
        assert_eq!((count("masterpiece"), count("break")), (None, None));
        assert_eq!(f.days.iter().map(|d| d.count).sum::<u32>(), 3);
        // 作例だけのタブの候補は、作例だけで数える
        let f = s.out_facets(&q(OutFilter::Refs, &[]), 10).unwrap();
        assert_eq!(f.tags.iter().find(|c| c.tag == "1girl").map(|c| c.count), Some(1));
        assert_eq!(s.ref_total().unwrap(), 2);
        // ★で絞る: その★のみ（★5 のみに神は入らない）。作例（★がない）は並べず、数えない
        let more = s.add_image(&NewImage { positive: "1girl, snow", ..img("c.png", "fired", &none, 150) }).unwrap();
        let god = s.add_image(&NewImage { positive: "1girl, sun", ..img("d.png", "fired", &none, 160) }).unwrap();
        s.set_rating(fired, 3).unwrap();
        s.set_rating(god, crate::explore::GOD as u8).unwrap();
        let starred = |n: &[i64]| OutQuery { stars: n.to_vec(), ..q(OutFilter::All, &[]) };
        let (i_more, i_god, i_fired) = (format!("i{more}"), format!("i{god}"), format!("i{fired}"));
        assert_eq!(ids(&starred(&[3]), 10), vec![i_fired.clone()]);
        assert!(ids(&starred(&[5]), 10).is_empty(), "★5 のみに神は入らない");
        assert!(ids(&starred(&[4]), 10).is_empty(), "★4 のみに★3 も神も入らない");
        assert_eq!(ids(&starred(&[6]), 10), vec![i_god.clone()]);
        assert_eq!(ids(&starred(&[9]), 10), vec![i_god.clone()]);
        assert_eq!(ids(&starred(&[0]), 10), vec![i_more.clone()]);
        assert_eq!(s.out_facets(&starred(&[6]), 10).unwrap().days.iter().map(|d| d.count).sum::<u32>(), 1);
        // いくつでも選べる（どれかに当たるもの。2026-11-20）: 神と★3、★なしと神、選んだ★に当たるものがなければ空
        let mut both = ids(&starred(&[6, 3]), 10);
        both.sort();
        let mut want = vec![i_god.clone(), i_fired.clone()];
        want.sort();
        assert_eq!(both, want);
        let mut none_god = ids(&starred(&[0, 6, 6]), 10);
        none_god.sort();
        let mut want = vec![i_more.clone(), i_god.clone()];
        want.sort();
        assert_eq!(none_god, want);
        assert!(ids(&starred(&[5, 4]), 10).is_empty());
        assert_eq!(s.out_facets(&starred(&[6, 3]), 10).unwrap().days.iter().map(|d| d.count).sum::<u32>(), 2);
        // 前の形（数 1 つ・null）でも読める
        let old: OutQuery = serde_json::from_str(r#"{"filter":"all","tags":[],"day":null,"stars":6}"#).unwrap();
        assert_eq!(old.stars, vec![6]);
        let all: OutQuery = serde_json::from_str(r#"{"filter":"all","tags":[],"day":null,"stars":null}"#).unwrap();
        assert!(all.stars.is_empty());
        let many: OutQuery = serde_json::from_str(r#"{"filter":"all","tags":[],"day":null,"stars":[6,5,0]}"#).unwrap();
        assert_eq!(many.stars, vec![6, 5, 0]);
        let missing: OutQuery = serde_json::from_str(r#"{"filter":"all","tags":[]}"#).unwrap();
        assert!(missing.stars.is_empty());
        // 一覧の画像に印が載る
        s.set_marks(god, &["キャラが似ていない".into()]).unwrap();
        let img = s.image(god).unwrap().unwrap();
        assert_eq!(img.marks, vec!["キャラが似ていない".to_string()]);
    }

    #[test]
    fn refs_are_saved_once_and_searchable() {
        use crate::civitai_page::ImageGen;
        let s = Store::open_in_memory().unwrap();
        let make = |id: u64, prompt: &str| ImageGen {
            image_id: id,
            post_id: Some(77),
            media: "image".into(),
            prompt: prompt.into(),
            negative: "lowres".into(),
            username: Some("artist".into()),
            width: 832,
            height: 1216,
            ..Default::default()
        };
        let add = |id: u64, prompt: &str, at: i64| {
            let g = make(id, prompt);
            let sid = id.to_string();
            let file = format!("refs/civitai/77/{id}.png");
            s.add_ref(&NewRef {
                source: "civitai",
                source_id: &sid,
                post_id: Some("77"),
                page_url: &format!("https://civitai.red/images/{id}"),
                file: &file,
                thumb: None,
                generation: &g,
                saved_at: at,
            })
            .unwrap()
        };
        let a = add(12, "1girl, beach, sunset", 100);
        let b = add(11, "1girl, city, night", 100);
        assert_eq!(add(12, "changed", 200), a, "同じ画像は足さない");
        let all = s.refs(&RefQuery::default()).unwrap();
        assert_eq!(all.iter().map(|r| r.id).collect::<Vec<_>>(), vec![b, a], "同じ時刻なら投稿に並んだ順");
        assert_eq!(all[1].prompt, "1girl, beach, sunset");
        assert_eq!(all[1].generation.as_ref().unwrap().post_id, Some(77));
        assert_eq!((all[1].width, all[1].height), (832, 1216));

        let found = s.refs(&RefQuery { text: "1girl night".into(), ..Default::default() }).unwrap();
        assert_eq!(found.len(), 1);
        assert_eq!(found[0].id, b);
        // % や _ は文字そのものとして探す
        assert!(s.refs(&RefQuery { text: "%".into(), ..Default::default() }).unwrap().is_empty());
        assert_eq!(s.refs(&RefQuery { post_id: Some("77".into()), ..Default::default() }).unwrap().len(), 2);

        let ids = vec!["11".to_string(), "99".to_string()];
        assert_eq!(s.saved_ref_ids("civitai", &ids).unwrap(), vec!["11".to_string()]);
        // お気に入り: 付ける・外す。前からお気に入りなら日時を変えない。お気に入りだけで絞れる
        assert_eq!(all[0].favorite_at, None);
        assert_eq!(s.set_ref_favorite(&[a, b], true, 300).unwrap(), 2);
        assert_eq!(s.set_ref_favorite(&[a], true, 400).unwrap(), 0);
        assert_eq!(s.ref_image(a).unwrap().unwrap().favorite_at, Some(300));
        assert_eq!(s.set_ref_favorite(&[b, 999], false, 500).unwrap(), 1);
        let favs = s.refs(&RefQuery { favorite: true, ..Default::default() }).unwrap();
        assert_eq!(favs.iter().map(|r| r.id).collect::<Vec<_>>(), vec![a]);
        assert_eq!(s.refs(&RefQuery { favorite: true, text: "night".into(), ..Default::default() }).unwrap().len(), 0);
        assert_eq!(add(12, "again", 600), a);
        assert_eq!(s.ref_image(a).unwrap().unwrap().favorite_at, Some(300), "保存し直してもお気に入りのまま");

        assert_eq!(s.delete_ref(b).unwrap().unwrap().file, "refs/civitai/77/11.png");
        assert!(s.delete_ref(b).unwrap().is_none());
        assert_eq!(s.refs(&RefQuery::default()).unwrap().len(), 1);
    }

    #[test]
    fn remembers_posts_and_authors_of_refs() {
        use crate::civitai_page::ImageGen;
        let s = Store::open_in_memory().unwrap();
        let add = |id: u64, post: &str, author: Option<&str>, at: i64| {
            let g = ImageGen { image_id: id, media: "image".into(), prompt: "1girl".into(), username: author.map(str::to_string), ..Default::default() };
            let sid = id.to_string();
            s.add_ref(&NewRef {
                source: "civitai",
                source_id: &sid,
                post_id: Some(post),
                page_url: "https://civitai.red/images/1",
                file: &format!("refs/civitai/{post}/{id}.png"),
                thumb: None,
                generation: &g,
                saved_at: at,
            })
            .unwrap()
        };
        add(1, "70", Some("rain-maker"), 10);
        add(2, "70", Some("rain-maker"), 10);
        add(3, "71", Some("rain-maker"), 20);
        let other = add(4, "80", Some("Beta"), 30);
        add(5, "81", None, 40);

        assert_eq!(s.ref_post_of("civitai", "3").unwrap().as_deref(), Some("71"));
        assert_eq!(s.ref_post_of("civitai", "99").unwrap(), None);

        // 投稿の情報
        assert_eq!(s.ref_post("civitai", "70").unwrap(), None);
        let post = RefPost {
            source: "civitai".into(),
            post_id: "70".into(),
            title: "雨の街".into(),
            detail: "夜に焼いたもの".into(),
            tags: vec!["city".into(), "rain".into()],
            published_at: Some("2026-11-10T13:37:11.671Z".into()),
            model_version_id: None,
            author_id: Some("4021".into()),
            author: Some("rain-maker".into()),
            fetched_at: 100,
        };
        s.put_ref_post(&post).unwrap();
        assert_eq!(s.ref_post("civitai", "70").unwrap().as_ref(), Some(&post));
        s.put_ref_post(&RefPost { title: "雨の街（直した）".into(), fetched_at: 200, ..post.clone() }).unwrap();
        assert_eq!(s.ref_post("civitai", "70").unwrap().unwrap().title, "雨の街（直した）", "取り直したら置き換える");

        // 投稿の題名・タグでも探せる
        let by_title = s.refs(&RefQuery { text: "直した".into(), ..Default::default() }).unwrap();
        assert_eq!(by_title.iter().map(|r| r.source_id.as_str()).collect::<Vec<_>>(), vec!["1", "2"]);
        assert_eq!(s.refs(&RefQuery { text: "rain 1girl".into(), ..Default::default() }).unwrap().len(), 3, "タグか作者に rain");

        // 投稿者のアカウント
        let acc = RefAccount {
            source: "civitai".into(),
            user_id: "4021".into(),
            username: "rain-maker".into(),
            avatar: Some("refs/civitai/users/4021.jpg".into()),
            avatar_key: Some("k1".into()),
            fetched_at: 100,
        };
        s.put_ref_account(&acc).unwrap();
        assert_eq!(s.ref_account("civitai", "4021").unwrap().as_ref(), Some(&acc));
        assert_eq!(s.ref_account_by_name("civitai", "rain-maker").unwrap().as_ref(), Some(&acc));
        assert_eq!(s.ref_account_by_name("civitai", "nobody").unwrap(), None);

        // 投稿者ごとの数（多い順）と、投稿者で絞る
        let authors = s.ref_authors("civitai").unwrap();
        assert_eq!(
            authors.iter().map(|a| (a.author.as_str(), a.count, a.last_saved_at)).collect::<Vec<_>>(),
            vec![("rain-maker", 3, 20), ("Beta", 1, 30)]
        );
        assert_eq!((authors[0].user_id.as_deref(), authors[0].avatar.as_deref()), (Some("4021"), Some("refs/civitai/users/4021.jpg")));
        assert_eq!((authors[1].user_id.as_deref(), authors[1].avatar.as_deref()), (None, None));
        let mine = s.refs(&RefQuery { author: Some("Beta".into()), ..Default::default() }).unwrap();
        assert_eq!(mine.iter().map(|r| r.id).collect::<Vec<_>>(), vec![other]);
        assert_eq!(s.ref_counts("civitai", Some("70"), Some("rain-maker")).unwrap(), (2, 3));
        assert_eq!(s.ref_counts("civitai", None, Some("")).unwrap(), (0, 0));
    }

    #[test]
    fn recipes_crud_and_search() {
        let s = Store::open_in_memory().unwrap();
        let input = |name: &str, body: &str| RecipeInput {
            name: name.into(),
            body: body.into(),
            base_model: BaseModel::Illustrious,
            tags: vec!["キャラ".into()],
            note: String::new(),
            rating: 9,
        };
        let a = s
            .save_recipe(None, &input("雨の駅", "1girl, rain, {髪型}"), 1)
            .unwrap();
        let b = s
            .save_recipe(None, &input("夕焼け_屋上", "1girl, sunset"), 2)
            .unwrap();
        assert_eq!(
            s.list_recipes("")
                .unwrap()
                .iter()
                .map(|r| r.id)
                .collect::<Vec<_>>(),
            vec![b, a]
        );
        assert_eq!(s.list_recipes("rain").unwrap()[0].name, "雨の駅");
        assert_eq!(s.list_recipes("キャラ").unwrap().len(), 2);
        assert_eq!(
            s.list_recipes("_").unwrap().len(),
            1,
            "_ はワイルドカードとして扱わない"
        );

        s.mark_recipe_used(a, 3).unwrap();
        let first = &s.list_recipes("").unwrap()[0];
        assert_eq!(
            (first.id, first.uses, first.rating, first.base_model),
            (a, 1, 5, BaseModel::Illustrious)
        );

        s.save_recipe(Some(a), &input("雨の駅（改）", "1girl"), 4)
            .unwrap();
        assert_eq!(s.list_recipes("改").unwrap().len(), 1);
        assert!(s.delete_recipe(a).unwrap());
        assert!(!s.delete_recipe(a).unwrap());
    }

    #[test]
    fn wildcards_are_cleaned_and_removed_when_empty() {
        let s = Store::open_in_memory().unwrap();
        s.save_wildcard(
            "expression",
            &[" smile ".into(), "".into(), "smile".into(), "crying".into()],
        )
        .unwrap();
        assert_eq!(
            s.wildcards().unwrap(),
            vec![Wildcard {
                name: "expression".into(),
                items: vec!["smile".into(), "crying".into()]
            }]
        );
        s.save_wildcard("expression", &[]).unwrap();
        assert!(s.wildcards().unwrap().is_empty());
    }

    #[test]
    fn duplicate_paths_are_rejected_and_reopen_keeps_data() {
        let dir = std::env::temp_dir().join(format!("kiln-store-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("kiln.db");
        {
            let s = Store::open(&path).unwrap();
            s.add_image(&img("a.png", "fired", &[], 1)).unwrap();
            assert!(s.add_image(&img("a.png", "fired", &[], 2)).is_err());
        }
        let s = Store::open(&path).unwrap();
        assert_eq!(s.counts().unwrap().fired, 1);
        std::fs::remove_dir_all(&dir).ok();
    }
}

#[cfg(test)]
mod two_process_tests {
    use super::*;

    #[test]
    fn two_connections_share_a_wal_database() {
        let d = tempfile::tempdir().unwrap();
        let p = d.path().join("kiln.db");
        let (a, b) = (Store::open(&p).unwrap(), Store::open(&p).unwrap());
        assert_eq!(a.conn.query_row("PRAGMA journal_mode", [], |r| r.get::<_, String>(0)).unwrap(), "wal");
        a.set_queue_paused(true).unwrap();
        assert!(b.queue_paused().unwrap());
    }

    #[test]
    fn refuses_a_newer_database() {
        let d = tempfile::tempdir().unwrap();
        let p = d.path().join("kiln.db");
        Store::open(&p).unwrap().conn.execute_batch("PRAGMA user_version = 999").unwrap();
        assert!(matches!(Store::open(&p), Err(StoreError::Newer(999))));
    }

    #[test]
    fn broken_settings_are_never_overwritten_and_unknown_keys_stay() {
        let s = Store::open_in_memory().unwrap();
        s.save_settings(&Settings::default()).unwrap();
        s.conn.execute("UPDATE settings SET value = json_set(value, '$.from_media_shelf', 7) WHERE key = 'app'", []).unwrap();
        s.save_settings(&Settings { comfy_dir: "C:/x".into(), ..Default::default() }).unwrap();
        let raw: String = s.conn.query_row("SELECT value FROM settings WHERE key = 'app'", [], |r| r.get(0)).unwrap();
        assert!(raw.contains("\"from_media_shelf\":7") && raw.contains("C:/x"));
        // 型が違うなど、読めない設定は初期値にせず、上書きもしない
        s.conn.execute("UPDATE settings SET value = '{\"comfy_dir\": 5}' WHERE key = 'app'", []).unwrap();
        assert!(s.settings().is_err());
        assert!(s.save_settings(&Settings::default()).is_err());
    }

    #[test]
    fn an_interrupted_job_goes_back_with_the_rest() {
        let s = Store::open_in_memory().unwrap();
        let id = s.enqueue("A", 4, r#"{"target":4,"x":1}"#, None, 1).unwrap();
        let run = s.create_run("p", 4, 20, 1).unwrap();
        s.mark_queue_running(id, run).unwrap();
        s.conn.execute("UPDATE runs SET fired = 3 WHERE id = ?1", [run]).unwrap();
        s.close_stale_queue().unwrap();
        assert_eq!(s.queue(10).unwrap()[0].status, "interrupted");
        assert!(s.resume_queued(id).unwrap());
        let (_, raw, _) = s.next_due(10).unwrap().unwrap();
        assert_eq!(serde_json::from_str::<serde_json::Value>(&raw).unwrap()["target"], 1);
        // 全部できていたら、戻さずに消す
        s.mark_queue_running(id, run).unwrap();
        s.close_stale_queue().unwrap();
        assert!(!s.resume_queued(id).unwrap());
        assert!(s.queue(10).unwrap().is_empty());
    }
}
