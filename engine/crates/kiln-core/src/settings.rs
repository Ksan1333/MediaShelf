//! アプリの設定。DB に JSON 1件として保存する。

use serde::{Deserialize, Serialize};

use crate::{
    export::ExportOptions, gate::GateConfig, launch::LaunchConfig, llm::LlmConfig,
    thermal::ThermalConfig,
};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "snake_case")]
pub enum Theme {
    #[default]
    Dark,
    Light,
    System,
}

/// タグ判定（素焼きの判定）の設定。ComfyUI に WD14 Tagger ノードが入っているときだけ働く。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct TaggerSettings {
    pub enabled: bool,
    /// 空なら、使えるモデルから自動で選ぶ
    pub model: String,
    pub threshold: f32,
    pub character_threshold: f32,
}

impl Default for TaggerSettings {
    fn default() -> Self {
        Self {
            enabled: true,
            model: String::new(),
            threshold: 0.35,
            character_threshold: 0.85,
        }
    }
}

impl TaggerSettings {
    /// 使えるモデルの中から使うものを決める。指定があればそれ、なければ新しい v3 系を優先する。
    pub fn pick_model(&self, available: &[String]) -> Option<String> {
        if available.is_empty() {
            return None;
        }
        if !self.model.is_empty() && available.contains(&self.model) {
            return Some(self.model.clone());
        }
        let prefer = [
            "eva02-large-tagger-v3",
            "vit-large-tagger-v3",
            "swinv2-tagger-v3",
            "vit-tagger-v3",
            "moat-tagger-v2",
        ];
        prefer
            .iter()
            .find_map(|p| available.iter().find(|m| m.contains(p)))
            .or_else(|| available.first())
            .cloned()
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct Settings {
    pub comfy_url: String,
    pub theme: Theme,
    pub llm: LlmConfig,
    /// None のときは GPU の減速温度から自動で決める
    pub thermal: Option<ThermalConfig>,
    pub gate: GateConfig,
    pub tagger: TaggerSettings,
    pub default_target: u32,
    /// 試行の上限 = 目標枚数 × この値
    pub attempts_factor: u32,
    /// ComfyUI のインストール先（`models` フォルダを含むフォルダ）。空なら素材の配置は使えない
    pub comfy_dir: String,
    /// 配置先にベースモデル別のサブフォルダ（例: loras/Illustrious）を作る
    pub models_by_base: bool,
    /// モデルの退避先（HDD など）。手持ちで OFF にしたモデルを、ComfyUI の models から移しておく場所。
    /// 中は models と同じ並び（checkpoints・loras など）。空なら OFF にできない
    pub model_archive_dir: String,
    pub civitai_base: String,
    /// .ckpt / .pt など、任意のコードを実行されうる形式のダウンロードを許可する
    pub allow_pickle: bool,
    /// タガーがこれらのタグを出したら、ひび割れ（破綻）にする
    pub defect_tags: Vec<String>,
    /// 学習済みの破綻スコアを判定に使う
    pub use_crack_model: bool,
    /// 書き出しの設定
    pub export: ExportOptions,
    /// 書き出し先のフォルダ（空ならアプリのデータフォルダの exports）
    pub export_dir: String,
    /// アップスケールに使うモデル（ComfyUI の upscale_models。空なら一覧の先頭）
    pub upscale_model: String,
    /// アップスケールの倍率（元の大きさ基準）
    pub upscale_factor: f32,
    /// ComfyUI の起動設定
    pub launch: LaunchConfig,
    /// 画像レビューに使う、画像を読める LLM（空なら使わない。接続先は llm と同じ）
    pub vision_model: String,
    /// バックアップの置き場（空なら KsanHub のバックアップの保存先の kiln\app-backups）
    pub backup_dir: String,
    /// 焼成画面で選んで足せる、ネガティブのまとまり
    pub negative_presets: Vec<NegativePreset>,
    /// 作業フォルダ（画像・書き出し・バックアップの置き場）。空ならアプリのデータフォルダ
    pub work_dir: String,
    /// GPU の温度を読めないときの休憩（焼き続ける分数・休む分数。休む分数が 0 なら休まない）
    pub blind_work_minutes: u32,
    pub blind_rest_minutes: u32,
    /// 焼き始めるのに要る GPU のメモリ（GB）。ComfyUI が使える量（空き＋ComfyUI が確保済みの分）が
    /// これに届かない間は待つ（ほかのアプリと GPU を分け合うため）。0 なら確かめない
    pub min_vram_gb: f32,
    /// Kiln で保存・ダウンロードしたとき、Civitai のアカウントでもすること
    pub civitai_sync: CivitaiSync,
    /// ろくろ（画像から動画）の設定
    pub rokuro: RokuroSettings,
    /// LoRA ごとの「セットで入れる語」（キーは LoRA の名前を小文字・/ 区切りにしたもの、値はカンマ区切りのタグ）。
    /// その LoRA を使うと（本番でも夜なべでも）、トリガー語と一緒に本文に入れる
    pub lora_words: std::collections::BTreeMap<String, String>,
    /// 保存した LoRA のグループ（「絵柄」「キャラ」「ポーズ」など）。夜なべの LoRA の組に読み込んで使い回す（2026-11-19）
    pub lora_groups: Vec<SavedLoraGroup>,
    /// LoRA のジャンルを手で決めたもの（キーは lora_words と同じ、値はジャンルの名前）。
    /// ないものは、Civitai のカテゴリーと名前から自動で決める（genre.rs）。焼成の画面の set_lora_genre でだけ変える（2026-11-19）
    pub lora_genres: std::collections::BTreeMap<String, String>,
    /// 言葉の組（ワイルドカード）の並び（見本の「組」で並べ替えたもの。名前の並び。ないものは名前順で後ろに。2026-11-19）
    pub wildcard_order: Vec<String>,
}

/// 言葉の組を、並べ替えた順（`order`）に並べる。`order` にないものは名前順のまま後ろに置く。
pub fn order_wildcards<T>(mut list: Vec<T>, order: &[String], name: impl Fn(&T) -> &str) -> Vec<T> {
    let rank = |n: &str| order.iter().position(|o| o.eq_ignore_ascii_case(n)).unwrap_or(usize::MAX);
    // sort_by_key は安定なので、order にないものは元の名前順のまま
    list.sort_by_key(|x| rank(name(x)));
    list
}

/// 名前を付けて保存した LoRA のグループ。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize, Default)]
#[serde(default)]
pub struct SavedLoraGroup {
    pub name: String,
    /// LoRA の名前（ComfyUI の models/loras からの場所）
    pub loras: Vec<String>,
}

/// 保存する前に LoRA のグループを整える: 名前と LoRA の前後の空白を除き、名前か LoRA のないグループを除く。
/// 同じ名前（大文字・小文字の違いは同じとみなす）のグループは 1 つにまとめ、同じ LoRA（区切りの \ と / の違いも同じとみなす）は 1 つにする
pub fn clean_lora_groups(groups: Vec<SavedLoraGroup>) -> Vec<SavedLoraGroup> {
    let key = |s: &str| s.trim().replace('\\', "/").to_lowercase();
    let mut out: Vec<SavedLoraGroup> = Vec::new();
    for g in groups {
        let name = g.name.trim().to_string();
        if name.is_empty() {
            continue;
        }
        let i = match out.iter().position(|o| o.name.to_lowercase() == name.to_lowercase()) {
            Some(i) => i,
            None => {
                out.push(SavedLoraGroup { name, loras: Vec::new() });
                out.len() - 1
            }
        };
        for l in g.loras.iter().map(|l| l.trim()).filter(|l| !l.is_empty()) {
            if !out[i].loras.iter().any(|x| key(x) == key(l)) {
                out[i].loras.push(l.to_string());
            }
        }
    }
    out.retain(|g| !g.loras.is_empty());
    out
}

/// 1 つの LoRA は 1 つの組にだけ入れる（2026-11-20）。保存する前の組（before）と保存する組（after。clean_lora_groups で整えたもの）を比べ、
/// LoRA がほかの組にも入ることになる保存を断る（その LoRA の入っている組の数が 2 以上で、前より増えるとき）。
/// 前から 2 つ以上の組に入っているもの（この決まりの前に入れたもの）は、数が増えなければそのまま保存できる（並べ替え・名前の変更・ほかの LoRA の出し入れ）。
/// 組から外してほかの組に入れる（移す）のはよい
pub fn check_lora_groups(before: &[SavedLoraGroup], after: &[SavedLoraGroup]) -> Result<(), String> {
    use std::collections::{HashMap, HashSet};
    let key = |s: &str| s.trim().replace('\\', "/").to_lowercase();
    let lower = |s: &str| s.trim().to_lowercase();
    // LoRA ごとの、入っている組の名前（同じ組の中の重なりは 1 つ）
    let owners = |groups: &[SavedLoraGroup]| {
        let mut m: HashMap<String, Vec<String>> = HashMap::new();
        for g in groups {
            let mut seen = HashSet::new();
            for l in &g.loras {
                if seen.insert(key(l)) {
                    m.entry(key(l)).or_default().push(g.name.clone());
                }
            }
        }
        m
    };
    let was = owners(before);
    let now = owners(after);
    for g in after {
        // この組に前から入っていたもの（同じ名前の組。名前を変えた組では、どれも新しく入れたものとみなす）
        let had: HashSet<String> = before.iter().filter(|b| lower(&b.name) == lower(&g.name)).flat_map(|b| b.loras.iter().map(|l| key(l))).collect();
        for l in &g.loras {
            let k = key(l);
            if had.contains(&k) {
                continue;
            }
            let n = now.get(&k).map_or(0, Vec::len);
            let b = was.get(&k).map_or(0, Vec::len);
            if n > 1 && n > b {
                // 前から入っていた組（なければ、ほかの組の最初）
                let other = was
                    .get(&k)
                    .and_then(|v| v.first())
                    .or_else(|| now.get(&k).and_then(|v| v.iter().find(|x| lower(x) != lower(&g.name))))
                    .cloned()
                    .unwrap_or_default();
                return Err(format!("「{}」はもう「{}」に入っています。1 つの LoRA は 1 つの組にだけ入れられます", short_lora(l), other));
            }
        }
    }
    Ok(())
}

/// LoRA の短い名前（フォルダーと .safetensors を除く）
fn short_lora(l: &str) -> &str {
    let base = l.trim().rsplit(|c| c == '/' || c == '\\').next().unwrap_or(l);
    base.strip_suffix(".safetensors").unwrap_or(base)
}

/// ろくろ（画像から動画）の設定。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct RokuroSettings {
    /// 画面を開いたときの段
    pub tier: crate::rokuro::Tier,
    /// 1 枚につき、挽き上がりが何本そろうまで挽くか
    pub count: u32,
    /// 挽き始めるのに要る GPU のメモリ（GB）。焼成の [`Settings::min_vram_gb`] とは別に持つ。0 なら確かめない
    pub min_vram_gb: f32,
    /// ネガティブ（空なら Wan の標準のネガティブ）
    pub negative: String,
    /// 画像を欄に入れたら、Vision LLM に動きの案を頼む
    pub auto_suggest: bool,
    /// へたりの判定のしきい値
    pub gate: crate::clip_gate::ClipGateConfig,
}

impl Default for RokuroSettings {
    fn default() -> Self {
        Self {
            tier: crate::rokuro::Tier::Standard,
            count: 1,
            min_vram_gb: 9.0,
            negative: String::new(),
            auto_suggest: true,
            gate: crate::clip_gate::ClipGateConfig::default(),
        }
    }
}

impl RokuroSettings {
    /// 使うネガティブ（空なら Wan の標準）。
    pub fn negative_or_default(&self) -> String {
        if self.negative.trim().is_empty() {
            crate::rokuro::DEFAULT_NEGATIVE.to_string()
        } else {
            self.negative.trim().to_string()
        }
    }
}

/// Civitai のコレクション（入れる先として覚えておく分）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct CollectionRef {
    pub id: u64,
    /// 知らせに出す名前（選んだときの名前）
    pub name: String,
}

/// Kiln で保存・ダウンロードしたとき、Civitai のアカウントでもすること（API キーに書き込みの権限が要る）。
/// Civitai の「保存したもの」から取り込んだもの（もう Civitai にあるもの）には何もしない。
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct CivitaiSync {
    /// 作例に保存した画像を入れるコレクション。None なら入れない
    pub image_collection: Option<CollectionRef>,
    /// 作例に保存した画像に 👍 を付ける（付いていればそのまま）
    pub like_images: bool,
    /// ダウンロードしたモデルを入れるコレクション。None なら入れない
    pub model_collection: Option<CollectionRef>,
}

impl CivitaiSync {
    /// 作例を保存したときに、Civitai ですることがあるか
    pub fn for_images(&self) -> bool {
        self.image_collection.is_some() || self.like_images
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct NegativePreset {
    pub name: String,
    /// カンマ区切りのタグ
    pub tags: String,
}

impl NegativePreset {
    pub fn tag_list(&self) -> Vec<String> {
        self.tags
            .split([',', '\n'])
            .map(|t| t.trim().to_string())
            .filter(|t| !t.is_empty())
            .collect()
    }
}

/// 最初から入っているネガティブのプリセット。
pub fn default_negative_presets() -> Vec<NegativePreset> {
    let p = |name: &str, tags: &str| NegativePreset {
        name: name.into(),
        tags: tags.into(),
    };
    vec![
        p(
            "文字・透かしを避ける",
            "text, watermark, signature, logo, username, artist name",
        ),
        p(
            "手と体の破綻を強めに避ける",
            "bad hands, extra fingers, missing fingers, fused fingers, bad anatomy, extra limbs, deformed",
        ),
        p("写実寄りを避ける", "photorealistic, realistic, photo, 3d"),
        p(
            "イラスト寄りを避ける",
            "anime, cartoon, illustration, drawing, painting",
        ),
    ]
}

impl Settings {
    /// ComfyUI の models フォルダ。インストール先が未設定なら None。
    /// ポータブル版の外側のフォルダ（ComfyUI_windows_portable）を選んだときは、中の ComfyUI/models を使う
    pub fn models_root(&self) -> Option<std::path::PathBuf> {
        let dir = self.comfy_dir.trim();
        if dir.is_empty() {
            return None;
        }
        let dir = std::path::Path::new(dir);
        let inner = dir.join("ComfyUI").join("models");
        if !dir.join("models").is_dir() && inner.is_dir() {
            return Some(inner);
        }
        Some(dir.join("models"))
    }

    /// モデルの退避先。未設定なら None。
    pub fn archive_root(&self) -> Option<std::path::PathBuf> {
        let dir = self.model_archive_dir.trim();
        (!dir.is_empty()).then(|| std::path::PathBuf::from(dir))
    }

    /// 前の版の既定値を今の既定値に直す（読み込むたびに当てる）。
    /// - Civitai の接続先: 2026 年から civitai.com は全年齢向けだけを表示し、成人向けを含むすべては civitai.red にある。
    ///   前の既定値（civitai.com・civitai.green）のままなら civitai.red にする（API はどちらでも同じ）
    pub fn upgrade(&mut self) {
        let b = self
            .civitai_base
            .trim()
            .trim_end_matches('/')
            .to_ascii_lowercase();
        let b = b.replace("://www.", "://");
        if b == "https://civitai.com" || b == "https://civitai.green" {
            self.civitai_base = CIVITAI_SITE.into();
        }
    }
}

/// Civitai の接続先の既定値（サイトの画面で開く場所と、API の接続先）。
pub const CIVITAI_SITE: &str = "https://civitai.red";

impl Default for Settings {
    fn default() -> Self {
        Self {
            comfy_url: "http://127.0.0.1:8188".into(),
            theme: Theme::Dark,
            llm: LlmConfig::default(),
            thermal: None,
            gate: GateConfig::default(),
            tagger: TaggerSettings::default(),
            default_target: 4,
            attempts_factor: 5,
            comfy_dir: String::new(),
            models_by_base: true,
            civitai_base: CIVITAI_SITE.into(),
            allow_pickle: false,
            defect_tags: crate::crack::DEFAULT_DEFECT_TAGS
                .iter()
                .map(|s| s.to_string())
                .collect(),
            use_crack_model: true,
            export: ExportOptions::default(),
            export_dir: String::new(),
            upscale_model: String::new(),
            upscale_factor: 2.0,
            launch: LaunchConfig::default(),
            vision_model: String::new(),
            backup_dir: String::new(),
            negative_presets: default_negative_presets(),
            work_dir: String::new(),
            model_archive_dir: String::new(),
            blind_work_minutes: 20,
            blind_rest_minutes: 3,
            min_vram_gb: 6.0,
            civitai_sync: CivitaiSync::default(),
            rokuro: RokuroSettings::default(),
            lora_words: Default::default(),
            lora_groups: Vec::new(),
            lora_genres: Default::default(),
            wildcard_order: Vec::new(),
        }
    }
}

impl Settings {
    /// 保存前の確認。問題があれば利用者向けの文言を返す。
    pub fn validate(&self) -> Result<(), String> {
        self.export.validate().map_err(|e| e.to_string())?;
        if !(0.0..=96.0).contains(&self.min_vram_gb) {
            return Err("生成を始めるのに要る GPU のメモリは 0〜96GB にしてください".into());
        }
        if !(0.0..=96.0).contains(&self.rokuro.min_vram_gb) {
            return Err("動画を作り始めるのに要る GPU のメモリは 0〜96GB にしてください".into());
        }
        if !(1..=10).contains(&self.rokuro.count) {
            return Err("img2vid の本数は 1〜10 にしてください".into());
        }
        let mut names: Vec<&str> = Vec::new();
        for p in &self.negative_presets {
            let n = p.name.trim();
            if n.is_empty() {
                return Err("ネガティブのプリセットに名前のないものがあります".into());
            }
            if names.contains(&n) {
                return Err(format!(
                    "ネガティブのプリセットの名前「{n}」が重なっています"
                ));
            }
            names.push(n);
        }
        if !(1.0..=8.0).contains(&self.upscale_factor) {
            return Err("アップスケールの倍率は 1〜8 倍で指定してください".into());
        }
        for (name, url) in [
            ("ComfyUI", &self.comfy_url),
            ("LLM", &self.llm.base_url),
            ("Civitai", &self.civitai_base),
        ] {
            if !(url.starts_with("http://") || url.starts_with("https://")) {
                return Err(format!(
                    "{name} の接続先は http:// か https:// で始めてください"
                ));
            }
        }
        if let Some(t) = &self.thermal {
            t.validate().map_err(|e| e.to_string())?;
        }
        let g = &self.gate;
        if !(0.0..=1.0).contains(&g.min_match_rate)
            || !(0.0..=1.0).contains(&g.max_broken_score)
            || !(0.0..=1.0).contains(&g.tag_confidence)
        {
            return Err("品質ゲートの基準値は 0〜1 の範囲で指定してください".into());
        }
        if !(0.0..=1.0).contains(&self.tagger.threshold)
            || !(0.0..=1.0).contains(&self.tagger.character_threshold)
        {
            return Err("タグ判定のしきい値は 0〜1 の範囲で指定してください".into());
        }
        if self.default_target == 0 || self.attempts_factor == 0 {
            return Err("目標枚数と試行の倍率は 1 以上にしてください".into());
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn wildcards_follow_the_saved_order() {
        let list = vec!["a".to_string(), "b".into(), "c".into(), "d".into()];
        let order = vec!["c".to_string(), "A".into(), "gone".into()];
        assert_eq!(super::order_wildcards(list, &order, |s| s.as_str()), vec!["c", "a", "b", "d"]);
    }

    #[test]
    fn checks_negative_presets() {
        let mut s = super::Settings::default();
        assert_eq!(s.negative_presets.len(), 4);
        assert_eq!(s.negative_presets[0].tag_list()[0], "text");
        assert!(s.validate().is_ok());
        s.negative_presets.push(s.negative_presets[0].clone());
        assert!(s.validate().unwrap_err().contains("重なって"));
        s.negative_presets.pop();
        s.negative_presets[1].name = " ".into();
        assert!(s.validate().is_err());
    }

    use super::*;

    #[test]
    fn defaults_are_valid_and_partial_json_fills_defaults() {
        assert!(Settings::default().validate().is_ok());
        let s: Settings =
            serde_json::from_str(r#"{"theme": "light", "llm": {"model": "qwen3:8b"}}"#).unwrap();
        assert_eq!(s.theme, Theme::Light);
        assert_eq!(s.llm.model, "qwen3:8b");
        assert_eq!(s.llm.base_url, "http://127.0.0.1:11434");
        assert_eq!(s.comfy_url, "http://127.0.0.1:8188");
        // 前の版の設定には Civitai の連携がない。何もしない
        assert_eq!(s.civitai_sync, CivitaiSync::default());
        assert!(!s.civitai_sync.for_images());
        let s: Settings = serde_json::from_str(
            r#"{"civitai_sync": {"like_images": true, "model_collection": {"id": 7, "name": "モデル"}}}"#,
        )
        .unwrap();
        assert!(s.civitai_sync.for_images());
        assert_eq!(s.civitai_sync.image_collection, None);
        assert_eq!(s.civitai_sync.model_collection.map(|c| c.id), Some(7));
    }

    #[test]
    fn moves_the_old_civitai_default_to_civitai_red() {
        for old in ["https://civitai.com", "https://civitai.com/", "https://www.civitai.com", "https://civitai.green"] {
            let mut s = Settings { civitai_base: old.into(), ..Settings::default() };
            s.upgrade();
            assert_eq!(s.civitai_base, "https://civitai.red", "{old}");
        }
        // 自分で決めた接続先（テスト用の偽サーバーなど）は変えない
        let mut s = Settings { civitai_base: "http://127.0.0.1:9000".into(), ..Settings::default() };
        s.upgrade();
        assert_eq!(s.civitai_base, "http://127.0.0.1:9000");
        assert_eq!(Settings::default().civitai_base, "https://civitai.red");
    }

    #[test]
    fn picks_tagger_model() {
        let t = TaggerSettings::default();
        let available = vec![
            "wd-v1-4-moat-tagger-v2".to_string(),
            "wd-eva02-large-tagger-v3".to_string(),
        ];
        assert_eq!(
            t.pick_model(&available).as_deref(),
            Some("wd-eva02-large-tagger-v3")
        );
        let chosen = TaggerSettings {
            model: "wd-v1-4-moat-tagger-v2".into(),
            ..Default::default()
        };
        assert_eq!(
            chosen.pick_model(&available).as_deref(),
            Some("wd-v1-4-moat-tagger-v2")
        );
        assert_eq!(
            t.pick_model(&["custom".to_string()]).as_deref(),
            Some("custom")
        );
        assert_eq!(t.pick_model(&[]), None);
    }

    #[test]
    fn rejects_bad_values() {
        let bad_url = Settings {
            comfy_url: "127.0.0.1:8188".into(),
            ..Default::default()
        };
        assert!(bad_url.validate().unwrap_err().contains("ComfyUI"));
        let bad_thermal = Settings {
            thermal: Some(ThermalConfig {
                resume_c: 95.0,
                ..Default::default()
            }),
            ..Default::default()
        };
        assert!(bad_thermal.validate().is_err());
        let bad_gate = Settings {
            gate: GateConfig {
                min_match_rate: 1.5,
                ..Default::default()
            },
            ..Default::default()
        };
        assert!(bad_gate.validate().is_err());
    }
    #[test]
    fn lora_groups_are_cleaned_before_saving() {
        let g = |name: &str, loras: &[&str]| super::SavedLoraGroup { name: name.into(), loras: loras.iter().map(|s| s.to_string()).collect() };
        let out = super::clean_lora_groups(vec![
            g(" キャラ ", &["Anima\\heroine-a.safetensors", " anima/Heroine-A.safetensors ", "Anima\\heroine-b.safetensors"]),
            g("", &["x.safetensors"]),
            g("ポーズ", &[" "]),
            g("キャラ", &["Anima\\heroine-c.safetensors"]),
            g("Style", &["a.safetensors"]),
            g("style", &["b.safetensors"]),
        ]);
        // 名前の空白を除き、同じ名前はまとめ、同じ LoRA（区切り・大文字の違いだけ）は 1 つに。名前か LoRA のないものは除く
        assert_eq!(
            out,
            vec![
                g("キャラ", &["Anima\\heroine-a.safetensors", "Anima\\heroine-b.safetensors", "Anima\\heroine-c.safetensors"]),
                g("Style", &["a.safetensors", "b.safetensors"]),
            ]
        );
    }
    #[test]
    fn a_lora_goes_into_one_group_only() {
        use super::{check_lora_groups, clean_lora_groups, SavedLoraGroup};
        let g = |name: &str, loras: &[&str]| SavedLoraGroup { name: name.into(), loras: loras.iter().map(|s| s.to_string()).collect() };
        let before = vec![g("絵柄", &["a/x.safetensors", "y.safetensors"]), g("キャラ", &["z.safetensors"])];
        // 並べ替え・新しい LoRA を足す・ほかの組から外して移す はよい
        assert!(check_lora_groups(&before, &[before[1].clone(), before[0].clone()]).is_ok());
        assert!(check_lora_groups(&before, &[g("絵柄", &["a/x.safetensors", "y.safetensors", "w.safetensors"]), before[1].clone()]).is_ok());
        assert!(check_lora_groups(&before, &[g("絵柄", &["a/x.safetensors"]), g("キャラ", &["z.safetensors", "y.safetensors"])]).is_ok());
        // ほかの組に入っているものを足すのは断る（区切りと大文字・小文字の違いは同じとみなす）。どの LoRA がどの組に入っているかを知らせる
        let err = check_lora_groups(&before, &clean_lora_groups(vec![before[0].clone(), g("キャラ", &["z.safetensors", "A\\X.safetensors"])])).unwrap_err();
        assert!(err.contains("「X」はもう「絵柄」に入っています"), "{err}");
        // 新しい組に入れるのも、名前を変えた組に入れるのも同じ
        assert!(check_lora_groups(&before, &[before[0].clone(), before[1].clone(), g("ポーズ", &["y.safetensors"])]).is_err());
        assert!(check_lora_groups(&before, &[before[0].clone(), g("キャラ2", &["z.safetensors", "y.safetensors"])]).is_err());
        // 1 回の保存で、新しく 2 つの組に入れるのも断る
        assert!(check_lora_groups(&[], &[g("A", &["q.safetensors"]), g("B", &["q.safetensors"])]).is_err());
        // 前から 2 つの組に入っているもの（決まりの前のもの）は、並べ替えても名前を変えても残せる。3 つ目には入れられない
        let old = vec![g("絵柄", &["x.safetensors"]), g("キャラ", &["x.safetensors"])];
        assert!(check_lora_groups(&old, &[old[1].clone(), old[0].clone()]).is_ok());
        assert!(check_lora_groups(&old, &[g("絵柄2", &["x.safetensors"]), g("キャラ", &["x.safetensors"])]).is_ok());
        assert!(check_lora_groups(&old, &[old[0].clone(), old[1].clone(), g("ポーズ", &["x.safetensors"])]).is_err());
        // 消すのはよい
        assert!(check_lora_groups(&old, &[old[0].clone()]).is_ok());
    }
    #[test]
    fn finds_models_inside_the_portable_folder() {
        let root = std::env::temp_dir().join(format!("kiln-models-root-{}", std::process::id()));
        let inner = root.join("ComfyUI").join("models");
        std::fs::create_dir_all(&inner).unwrap();
        let s = super::Settings {
            comfy_dir: root.display().to_string(),
            ..Default::default()
        };
        // 外側のフォルダ（ComfyUI_windows_portable）を選んでも、中の ComfyUI/models を使う
        assert_eq!(s.models_root(), Some(inner.clone()));
        // ComfyUI フォルダそのものを選んだときは、そのまま
        let s = super::Settings {
            comfy_dir: root.join("ComfyUI").display().to_string(),
            ..Default::default()
        };
        assert_eq!(s.models_root(), Some(inner));
        std::fs::remove_dir_all(root).unwrap();
    }
}
