//! ろくろ（画像から動画を作る）の決まりごと。
//!
//! - 品質の段（試し・標準・高画質）と、その大きさ・長さ・ステップなどの既定
//! - 元の画像の縦横比から大きさを選び、真ん中で切り抜く範囲を決める
//! - ComfyUI に送るグラフ（API 形式）を組み立てる（TI2V-5B・I2V-A14B の GGUF・続きをつなぐ）
//! - 入れるもの（モデル・拡張ノード）の一覧
//!
//! グラフは同梱の JSON ではなくここで組み立てる（段・速く挽く・見本のコマの数で形が変わるため。単体テストで形を確かめる）。

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value, json};

/// 品質の段。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Tier {
    /// 試し（TI2V-5B・小さく短く）
    Trial,
    /// 標準（TI2V-5B）
    #[default]
    Standard,
    /// 高画質（I2V-A14B の GGUF。拡張ノード ComfyUI-GGUF が要る）
    High,
}

impl Tier {
    pub fn key(self) -> &'static str {
        match self {
            Tier::Trial => "trial",
            Tier::Standard => "standard",
            Tier::High => "high",
        }
    }

    pub fn from_key(s: &str) -> Option<Self> {
        match s {
            "trial" => Some(Tier::Trial),
            "standard" => Some(Tier::Standard),
            "high" => Some(Tier::High),
            _ => None,
        }
    }

    pub fn label(self) -> &'static str {
        match self {
            Tier::Trial => "試し",
            Tier::Standard => "標準",
            Tier::High => "高画質",
        }
    }

    /// 使うモデルの組（標準と試しは同じ）。
    pub fn family(self) -> Family {
        match self {
            Tier::Trial | Tier::Standard => Family::Ti2v5b,
            Tier::High => Family::I2vA14bGguf,
        }
    }

    pub fn spec(self) -> TierSpec {
        match self {
            Tier::Trial => TierSpec {
                long: 640,
                short: 352,
                square: 480,
                frames: 49,
                frame_choices: &[33, 49],
                fps: 24,
                steps: 20,
                cfg: 5.0,
                sampler: "uni_pc",
                scheduler: "simple",
                shift: 8.0,
                split: 0,
            },
            Tier::Standard => TierSpec {
                long: 1280,
                short: 704,
                square: 960,
                frames: 121,
                frame_choices: &[49, 73, 97, 121],
                fps: 24,
                steps: 20,
                cfg: 5.0,
                sampler: "uni_pc",
                scheduler: "simple",
                shift: 8.0,
                split: 0,
            },
            Tier::High => TierSpec {
                long: 832,
                short: 480,
                square: 640,
                frames: 81,
                frame_choices: &[33, 49, 65, 81],
                fps: 16,
                steps: 20,
                cfg: 3.5,
                sampler: "euler",
                scheduler: "simple",
                shift: 5.0,
                split: 10,
            },
        }
    }
}

/// 段の既定値（ComfyUI のテンプレート `video_wan2_2_5B_ti2v`・`video_wan2_2_14B_i2v` の値）。
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct TierSpec {
    /// 横長の横・縦（縦長は入れ替える）
    pub long: u32,
    pub short: u32,
    /// 正方形の一辺（面積が近いもの）
    pub square: u32,
    /// 既定のコマ数
    pub frames: u32,
    /// 選べるコマ数（4 の倍数＋1）
    pub frame_choices: &'static [u32],
    pub fps: u32,
    pub steps: u32,
    pub cfg: f32,
    pub sampler: &'static str,
    pub scheduler: &'static str,
    /// ModelSamplingSD3 の shift
    pub shift: f32,
    /// 高ノイズから低ノイズに替えるステップ（A14B だけ。5B は 0）
    pub split: u32,
}

/// 速く挽く（Lightning の LoRA）ときのステップ・CFG・切り替え。高画質の段だけ。
pub const FAST_STEPS: u32 = 4;
pub const FAST_CFG: f32 = 1.0;
pub const FAST_SPLIT: u32 = 2;

/// モデルの組。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Family {
    Ti2v5b,
    I2vA14bGguf,
}

/// 入れるファイル 1 つ。
#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ModelFile {
    /// Hugging Face のリポジトリとファイル
    pub repo: &'static str,
    pub path: &'static str,
    /// ComfyUI の models の下のフォルダ
    pub folder: &'static str,
    /// 置くファイル名（グラフで使う名前）
    pub name: &'static str,
    pub sha256: &'static str,
    pub bytes: u64,
    /// 何に使うか（画面に出す）
    pub role: &'static str,
}

const WAN22: &str = "Comfy-Org/Wan-2.2";
const A14B_GGUF: &str = "QuantStack/Wan2.2-I2V-A14B-GGUF";

pub const TI2V_5B: ModelFile = ModelFile {
    repo: WAN22,
    path: "split_files/diffusion_models/wan2.2_ti2v_5B_fp16.safetensors",
    folder: "diffusion_models",
    name: "wan2.2_ti2v_5B_fp16.safetensors",
    sha256: "456f901338bd9eadbded3828b819109a9b68e8a525ca5cf8d0049a69fcfeca1e",
    bytes: 9_999_658_848,
    role: "動画のモデル（TI2V-5B）",
};
pub const WAN22_VAE: ModelFile = ModelFile {
    repo: WAN22,
    path: "split_files/vae/wan2.2_vae.safetensors",
    folder: "vae",
    name: "wan2.2_vae.safetensors",
    sha256: "e40321bd36b9709991dae2530eb4ac303dd168276980d3e9bc4b6e2b75fed156",
    bytes: 1_409_400_960,
    role: "VAE（Wan 2.2）",
};
pub const UMT5: ModelFile = ModelFile {
    repo: WAN22,
    path: "split_files/text_encoders/umt5_xxl_fp8_e4m3fn_scaled.safetensors",
    folder: "text_encoders",
    name: "umt5_xxl_fp8_e4m3fn_scaled.safetensors",
    sha256: "c3355d30191f1f066b26d93fba017ae9809dce6c627dda5f6a66eaa651204f68",
    bytes: 6_735_906_897,
    role: "テキストエンコーダー（umT5-XXL）",
};
pub const A14B_HIGH: ModelFile = ModelFile {
    repo: A14B_GGUF,
    path: "HighNoise/Wan2.2-I2V-A14B-HighNoise-Q4_K_M.gguf",
    folder: "diffusion_models",
    name: "Wan2.2-I2V-A14B-HighNoise-Q4_K_M.gguf",
    sha256: "836250abfaa3411694e2c9cf3a0cc18265329d5156d81aa116d5366b0f8f02e7",
    bytes: 9_651_000_000,
    role: "動画のモデル（I2V-A14B 高ノイズ・GGUF Q4_K_M）",
};
pub const A14B_LOW: ModelFile = ModelFile {
    repo: A14B_GGUF,
    path: "LowNoise/Wan2.2-I2V-A14B-LowNoise-Q4_K_M.gguf",
    folder: "diffusion_models",
    name: "Wan2.2-I2V-A14B-LowNoise-Q4_K_M.gguf",
    sha256: "e2f98d834af009d035c6b0918268f2eba0aa8a63025ce942277e2384d40b0866",
    bytes: 9_651_000_000,
    role: "動画のモデル（I2V-A14B 低ノイズ・GGUF Q4_K_M）",
};
pub const WAN21_VAE: ModelFile = ModelFile {
    repo: WAN22,
    path: "split_files/vae/wan_2.1_vae.safetensors",
    folder: "vae",
    name: "wan_2.1_vae.safetensors",
    sha256: "2fc39d31359a4b0a64f55876d8ff7fa8d780956ae2cb13463b0223e15148976b",
    bytes: 253_815_318,
    role: "VAE（Wan 2.1。高画質の段で使う）",
};
pub const FAST_LORA_HIGH: ModelFile = ModelFile {
    repo: WAN22,
    path: "split_files/loras/wan2.2_i2v_lightx2v_4steps_lora_v1_high_noise.safetensors",
    folder: "loras",
    name: "wan2.2_i2v_lightx2v_4steps_lora_v1_high_noise.safetensors",
    sha256: "d176c808d6fc461999b68e321efcb7501b20b8c3797523ed0df14f7d1deff11e",
    bytes: 1_226_000_000,
    role: "高速 LoRA（高ノイズ）",
};
pub const FAST_LORA_LOW: ModelFile = ModelFile {
    repo: WAN22,
    path: "split_files/loras/wan2.2_i2v_lightx2v_4steps_lora_v1_low_noise.safetensors",
    folder: "loras",
    name: "wan2.2_i2v_lightx2v_4steps_lora_v1_low_noise.safetensors",
    sha256: "024f21de095bc8fad9809ded3e9e49a2e170dcf27075da8145ba7d60d8aab7f9",
    bytes: 1_226_000_000,
    role: "高速 LoRA（低ノイズ）",
};

/// 段で使うモデル（速く挽くの LoRA は別。[`fast_files`]）。
pub fn tier_files(tier: Tier) -> Vec<ModelFile> {
    match tier.family() {
        Family::Ti2v5b => vec![TI2V_5B, WAN22_VAE, UMT5],
        Family::I2vA14bGguf => vec![A14B_HIGH, A14B_LOW, WAN21_VAE, UMT5],
    }
}

/// 速く挽くに使う LoRA（高画質の段だけ）。
pub fn fast_files() -> Vec<ModelFile> {
    vec![FAST_LORA_HIGH, FAST_LORA_LOW]
}

/// 文だけから挽く（txt2vid）ときの source_kind。画像を使わない
pub const TEXT_SOURCE: &str = "text";

/// 段で文だけから挽けるか（TI2V-5B は画像なしでも挽ける。I2V-A14B は画像が要る）。
pub fn supports_text(tier: Tier) -> bool {
    tier.family() == Family::Ti2v5b
}

/// 文だけから挽くときの大きさ（構図: landscape・portrait・square。分からなければ横長）。
pub fn size_for(tier: Tier, orientation: &str) -> Size {
    let s = tier.spec();
    match orientation {
        "portrait" => Size { width: s.short, height: s.long },
        "square" => Size { width: s.square, height: s.square },
        _ => Size { width: s.long, height: s.short },
    }
}

/// 段で速く挽けるか（Lightning の LoRA があるのは I2V-A14B だけ）。
pub fn supports_fast(tier: Tier) -> bool {
    tier.family() == Family::I2vA14bGguf
}

/// 拡張ノード（高画質の段で使う ComfyUI-GGUF）。決めた版だけを入れる。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CustomNode {
    pub name: String,
    pub repo: String,
    pub commit: String,
    /// GitHub の `archive/<commit>.zip` の SHA-256
    pub archive_sha256: String,
    /// custom_nodes の下のフォルダー名
    pub folder: String,
    /// 何に使うか（入れる前の確認に出す）
    #[serde(default)]
    pub why: String,
}

/// 入れてよい拡張ノード（リポジトリの nodes.allow.json）。
pub fn allowed_nodes() -> Vec<CustomNode> {
    #[derive(Deserialize)]
    struct List {
        nodes: Vec<CustomNode>,
    }
    serde_json::from_str::<List>(include_str!("../../../nodes.allow.json")).expect("nodes.allow.json が読めません").nodes
}

pub fn comfyui_gguf() -> CustomNode {
    allowed_nodes().into_iter().find(|n| n.name == "ComfyUI-GGUF").expect("ComfyUI-GGUF が許可リストにありません")
}

impl CustomNode {
    pub fn archive_url(&self) -> String {
        format!("https://github.com/{}/archive/{}.zip", self.repo, self.commit)
    }
}

/// 段で ComfyUI に要るノード。
pub fn required_nodes(tier: Tier) -> &'static [&'static str] {
    match tier.family() {
        Family::Ti2v5b => &[
            "UNETLoader",
            "CLIPLoader",
            "Wan22ImageToVideoLatent",
            "ModelSamplingSD3",
            "CreateVideo",
            "SaveVideo",
            "ImageFromBatch",
        ],
        Family::I2vA14bGguf => &[
            "UnetLoaderGGUF",
            "CLIPLoader",
            "WanImageToVideo",
            "KSamplerAdvanced",
            "ModelSamplingSD3",
            "CreateVideo",
            "SaveVideo",
            "ImageFromBatch",
        ],
    }
}

/// 続きをつなぐのに要るノード。
pub const JOIN_NODES: &[&str] = &["LoadVideo", "GetVideoComponents", "ImageBatch", "CreateVideo", "SaveVideo"];

/// Wan の標準のネガティブ（ComfyUI のテンプレートと同じ）。
pub const DEFAULT_NEGATIVE: &str = "色调艳丽，过曝，静态，细节模糊不清，字幕，风格，作品，画作，画面，静止，整体发灰，最差质量，低质量，JPEG压缩残留，丑陋的，残缺的，多余的手指，画得不好的手部，画得不好的脸部，畸形的，毁容的，形态畸形的肢体，手指融合，静止不动的画面，杂乱的背景，三条腿，背景人很多，倒着走";

/// 動画の大きさ。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct Size {
    pub width: u32,
    pub height: u32,
}

/// 元の画像の縦横比から、段の大きさ（横長・縦長・正方形）のうち一番近いものを選ぶ。
pub fn pick_size(tier: Tier, src_w: u32, src_h: u32) -> Size {
    let s = tier.spec();
    let candidates = [
        Size { width: s.long, height: s.short },
        Size { width: s.short, height: s.long },
        Size { width: s.square, height: s.square },
    ];
    if src_w == 0 || src_h == 0 {
        return candidates[0];
    }
    let ratio = (src_w as f64 / src_h as f64).ln();
    *candidates
        .iter()
        .min_by(|a, b| {
            let da = ((a.width as f64 / a.height as f64).ln() - ratio).abs();
            let db = ((b.width as f64 / b.height as f64).ln() - ratio).abs();
            da.total_cmp(&db)
        })
        .expect("候補は 3 つある")
}

/// 切り抜く範囲（元の画像の画素で）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct Crop {
    pub x: u32,
    pub y: u32,
    pub width: u32,
    pub height: u32,
}

/// 元の画像から、`size` と同じ縦横比の範囲を真ん中で切り抜く。
pub fn center_crop(src_w: u32, src_h: u32, size: Size) -> Crop {
    if src_w == 0 || src_h == 0 || size.width == 0 || size.height == 0 {
        return Crop { x: 0, y: 0, width: src_w, height: src_h };
    }
    // 横幅に合わせたときの高さ（四捨五入）
    let h_for_w = ((src_w as u64 * size.height as u64 + size.width as u64 / 2) / size.width as u64) as u32;
    if h_for_w <= src_h {
        Crop { x: 0, y: (src_h - h_for_w) / 2, width: src_w, height: h_for_w }
    } else {
        let w_for_h = ((src_h as u64 * size.width as u64 + size.height as u64 / 2) / size.height as u64) as u32;
        let w = w_for_h.min(src_w);
        Crop { x: (src_w - w) / 2, y: 0, width: w, height: src_h }
    }
}

/// 元の画像（PNG・JPEG・WebP）を真ん中で切り抜いて `size` にし、PNG で返す（生成情報は付けない）。
/// 返すのは（PNG、元の大きさ、切り抜いた範囲）。読めなければ None。
pub fn prepare_image(bytes: &[u8], size: Size) -> Option<(Vec<u8>, (u32, u32), Crop)> {
    let img = image::load_from_memory(bytes).ok()?;
    let (w, h) = (img.width(), img.height());
    let c = center_crop(w, h, size);
    let out = img
        .crop_imm(c.x, c.y, c.width, c.height)
        .resize_exact(size.width, size.height, image::imageops::FilterType::Lanczos3)
        .to_rgb8();
    let mut png = Vec::new();
    image::DynamicImage::ImageRgb8(out)
        .write_to(&mut std::io::Cursor::new(&mut png), image::ImageFormat::Png)
        .ok()?;
    Some((png, (w, h), c))
}

/// コマ数を 4 の倍数＋1 にそろえる（近いほう。5〜段の最大）。
pub fn normalize_frames(tier: Tier, frames: u32) -> u32 {
    let max = *tier.spec().frame_choices.last().unwrap_or(&tier.spec().frames);
    let f = frames.clamp(5, max);
    let n = (f - 1 + 2) / 4;
    (n * 4 + 1).clamp(5, max)
}

/// 見本のコマの位置（等間隔に `n` 枚。最後は必ず最後のコマ）。
pub fn sample_indices(frames: u32, n: u32) -> Vec<u32> {
    if frames == 0 {
        return Vec::new();
    }
    let n = n.clamp(2, frames.max(2));
    let last = frames - 1;
    let mut out: Vec<u32> = (0..n)
        .map(|i| ((i as u64 * last as u64 + (n as u64 - 1) / 2) / (n as u64 - 1)) as u32)
        .collect();
    out.dedup();
    out
}

/// 見本のコマの既定の数（8 枚を等間隔と、最後のコマ）。
pub const SAMPLE_COUNT: u32 = 9;

/// 1 本を挽くための値。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ClipParams {
    pub tier: Tier,
    /// ComfyUI の input に上げた画像（LoadImage に渡す名前）
    pub image: String,
    pub motion: String,
    pub negative: String,
    pub size: Size,
    pub frames: u32,
    pub fps: u32,
    pub seed: u64,
    pub steps: u32,
    pub cfg: f32,
    pub sampler: String,
    pub scheduler: String,
    /// 速く挽く（Lightning の LoRA。高画質の段だけ）
    pub fast: bool,
    /// 保存の名前の頭（`kiln-rokuro/job-1`）
    pub filename_prefix: String,
}

impl ClipParams {
    /// 段の既定で埋める。
    pub fn for_tier(tier: Tier, image: String, motion: String, size: Size, seed: u64) -> Self {
        let s = tier.spec();
        Self {
            tier,
            image,
            motion,
            negative: DEFAULT_NEGATIVE.into(),
            size,
            frames: s.frames,
            fps: s.fps,
            seed,
            steps: s.steps,
            cfg: s.cfg,
            sampler: s.sampler.into(),
            scheduler: s.scheduler.into(),
            fast: false,
            filename_prefix: "kiln-rokuro/clip".into(),
        }
    }
}

/// グラフの中の決まったノードの id。
pub const SAVE_NODE: &str = "kiln_save";
/// 見本のコマの PreviewImage は `kiln_preview_<番号>`
pub const PREVIEW_PREFIX: &str = "kiln_preview_";

fn node(class: &str, inputs: Value) -> Value {
    json!({ "class_type": class, "inputs": inputs })
}

/// 1 本を挽くグラフ。出力は動画（[`SAVE_NODE`]）と、見本のコマ（`kiln_preview_0`〜。最後が最後のコマ）。
pub fn build_clip_graph(p: &ClipParams) -> Value {
    let mut g = Map::new();
    let s = p.tier.spec();
    let frames = normalize_frames(p.tier, p.frames);
    g.insert(
        "clip".into(),
        node("CLIPLoader", json!({ "clip_name": UMT5.name, "type": "wan", "device": "default" })),
    );
    // 画像がなければ文だけから挽く（TI2V-5B だけ。start_image をつながない）
    let has_image = !p.image.is_empty();
    if has_image {
        g.insert("image".into(), node("LoadImage", json!({ "image": p.image })));
    }
    g.insert(
        "pos".into(),
        node("CLIPTextEncode", json!({ "text": p.motion, "clip": ["clip", 0] })),
    );
    g.insert(
        "neg".into(),
        node("CLIPTextEncode", json!({ "text": p.negative, "clip": ["clip", 0] })),
    );
    match p.tier.family() {
        Family::Ti2v5b => {
            g.insert(
                "unet".into(),
                node("UNETLoader", json!({ "unet_name": TI2V_5B.name, "weight_dtype": "default" })),
            );
            g.insert("vae".into(), node("VAELoader", json!({ "vae_name": WAN22_VAE.name })));
            let mut latent = json!({
                "vae": ["vae", 0],
                "width": p.size.width,
                "height": p.size.height,
                "length": frames,
                "batch_size": 1,
            });
            if has_image {
                latent["start_image"] = json!(["image", 0]);
            }
            g.insert("latent".into(), node("Wan22ImageToVideoLatent", latent));
            g.insert(
                "shift".into(),
                node("ModelSamplingSD3", json!({ "model": ["unet", 0], "shift": s.shift })),
            );
            g.insert(
                "sampler".into(),
                node(
                    "KSampler",
                    json!({
                        "model": ["shift", 0],
                        "seed": p.seed,
                        "steps": p.steps,
                        "cfg": p.cfg,
                        "sampler_name": p.sampler,
                        "scheduler": p.scheduler,
                        "denoise": 1.0,
                        "positive": ["pos", 0],
                        "negative": ["neg", 0],
                        "latent_image": ["latent", 0],
                    }),
                ),
            );
        }
        Family::I2vA14bGguf => {
            g.insert(
                "unet_high".into(),
                node("UnetLoaderGGUF", json!({ "unet_name": A14B_HIGH.name })),
            );
            g.insert(
                "unet_low".into(),
                node("UnetLoaderGGUF", json!({ "unet_name": A14B_LOW.name })),
            );
            g.insert("vae".into(), node("VAELoader", json!({ "vae_name": WAN21_VAE.name })));
            g.insert(
                "i2v".into(),
                node(
                    "WanImageToVideo",
                    json!({
                        "positive": ["pos", 0],
                        "negative": ["neg", 0],
                        "vae": ["vae", 0],
                        "width": p.size.width,
                        "height": p.size.height,
                        "length": frames,
                        "batch_size": 1,
                        "start_image": ["image", 0],
                    }),
                ),
            );
            let (mut high, mut low) = (json!(["unet_high", 0]), json!(["unet_low", 0]));
            let (steps, cfg, split) = if p.fast {
                g.insert(
                    "lora_high".into(),
                    node(
                        "LoraLoaderModelOnly",
                        json!({ "model": high, "lora_name": FAST_LORA_HIGH.name, "strength_model": 1.0 }),
                    ),
                );
                g.insert(
                    "lora_low".into(),
                    node(
                        "LoraLoaderModelOnly",
                        json!({ "model": low, "lora_name": FAST_LORA_LOW.name, "strength_model": 1.0 }),
                    ),
                );
                high = json!(["lora_high", 0]);
                low = json!(["lora_low", 0]);
                (FAST_STEPS, FAST_CFG, FAST_SPLIT)
            } else {
                let split = if p.steps == s.steps { s.split } else { p.steps.div_ceil(2) };
                (p.steps, p.cfg, split)
            };
            g.insert("shift_high".into(), node("ModelSamplingSD3", json!({ "model": high, "shift": s.shift })));
            g.insert("shift_low".into(), node("ModelSamplingSD3", json!({ "model": low, "shift": s.shift })));
            g.insert(
                "sampler_high".into(),
                node(
                    "KSamplerAdvanced",
                    json!({
                        "model": ["shift_high", 0],
                        "add_noise": "enable",
                        "noise_seed": p.seed,
                        "steps": steps,
                        "cfg": cfg,
                        "sampler_name": p.sampler,
                        "scheduler": p.scheduler,
                        "positive": ["i2v", 0],
                        "negative": ["i2v", 1],
                        "latent_image": ["i2v", 2],
                        "start_at_step": 0,
                        "end_at_step": split,
                        "return_with_leftover_noise": "enable",
                    }),
                ),
            );
            g.insert(
                "sampler".into(),
                node(
                    "KSamplerAdvanced",
                    json!({
                        "model": ["shift_low", 0],
                        "add_noise": "disable",
                        "noise_seed": 0,
                        "steps": steps,
                        "cfg": cfg,
                        "sampler_name": p.sampler,
                        "scheduler": p.scheduler,
                        "positive": ["i2v", 0],
                        "negative": ["i2v", 1],
                        "latent_image": ["sampler_high", 0],
                        "start_at_step": split,
                        "end_at_step": 10000,
                        "return_with_leftover_noise": "disable",
                    }),
                ),
            );
        }
    }
    g.insert(
        "decode".into(),
        node("VAEDecode", json!({ "samples": ["sampler", 0], "vae": ["vae", 0] })),
    );
    add_video_out(&mut g, json!(["decode", 0]), json!(p.fps), &p.filename_prefix);
    for (i, idx) in sample_indices(frames, SAMPLE_COUNT).into_iter().enumerate() {
        let pick = format!("kiln_sample_{i}");
        g.insert(
            pick.clone(),
            node("ImageFromBatch", json!({ "image": ["decode", 0], "batch_index": idx, "length": 1 })),
        );
        g.insert(format!("{PREVIEW_PREFIX}{i}"), node("PreviewImage", json!({ "images": [pick, 0] })));
    }
    Value::Object(g)
}

fn add_video_out(g: &mut Map<String, Value>, images: Value, fps: Value, prefix: &str) {
    g.insert("video".into(), node("CreateVideo", json!({ "images": images, "fps": fps })));
    g.insert(
        SAVE_NODE.into(),
        node(
            "SaveVideo",
            json!({ "video": ["video", 0], "filename_prefix": prefix, "format": "mp4", "codec": "h264" }),
        ),
    );
}

/// 続きをつなぐグラフ。`prev`・`next` は ComfyUI の input に上げた動画（LoadVideo に渡す名前）。
/// 続きの最初の 1 コマは前の最後のコマと同じなので除く。
pub fn build_join_graph(prev: &str, next: &str, next_frames: u32, filename_prefix: &str) -> Value {
    let mut g = Map::new();
    g.insert("prev".into(), node("LoadVideo", json!({ "file": prev })));
    g.insert("next".into(), node("LoadVideo", json!({ "file": next })));
    g.insert("prev_parts".into(), node("GetVideoComponents", json!({ "video": ["prev", 0] })));
    g.insert("next_parts".into(), node("GetVideoComponents", json!({ "video": ["next", 0] })));
    g.insert(
        "next_trim".into(),
        node(
            "ImageFromBatch",
            json!({ "image": ["next_parts", 0], "batch_index": 1, "length": next_frames.saturating_sub(1).max(1) }),
        ),
    );
    g.insert(
        "joined".into(),
        node("ImageBatch", json!({ "image1": ["prev_parts", 0], "image2": ["next_trim", 0] })),
    );
    add_video_out(&mut g, json!(["joined", 0]), json!(["prev_parts", 2]), filename_prefix);
    Value::Object(g)
}

/// 続きを挽ける回数（1 本につき。4 回で約 20 秒）。
pub const MAX_CONTINUES: u32 = 4;

/// 1 本の試行の上限（挽き上がり N 本に対して N×3）。
pub fn max_attempts(count: u32) -> u32 {
    count.max(1) * 3
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sizes_are_multiples_of_32_and_frames_are_4n_plus_1() {
        for tier in [Tier::Trial, Tier::Standard, Tier::High] {
            let s = tier.spec();
            for v in [s.long, s.short, s.square] {
                assert_eq!(v % 32, 0, "{tier:?} {v}");
            }
            for f in s.frame_choices.iter().chain([&s.frames]) {
                assert_eq!(f % 4, 1, "{tier:?} {f}");
            }
            assert!(s.frame_choices.contains(&s.frames));
        }
    }

    #[test]
    fn picks_the_closest_shape() {
        assert_eq!(pick_size(Tier::Standard, 1216, 832), Size { width: 1280, height: 704 });
        assert_eq!(pick_size(Tier::Standard, 832, 1216), Size { width: 704, height: 1280 });
        assert_eq!(pick_size(Tier::Standard, 1024, 1024), Size { width: 960, height: 960 });
        assert_eq!(pick_size(Tier::Trial, 1100, 1000), Size { width: 480, height: 480 });
        assert_eq!(pick_size(Tier::High, 0, 0), Size { width: 832, height: 480 });
    }

    #[test]
    fn crops_in_the_middle() {
        // 1216×832（1.46）を 1280×704（1.82）に: 横いっぱい、上下を切る
        let c = center_crop(1216, 832, Size { width: 1280, height: 704 });
        assert_eq!((c.x, c.width), (0, 1216));
        assert_eq!(c.height, 669);
        assert_eq!(c.y, (832 - 669) / 2);
        // 縦長を正方形に: 縦を切る
        let c = center_crop(832, 1216, Size { width: 960, height: 960 });
        assert_eq!(c, Crop { x: 0, y: 192, width: 832, height: 832 });
        // 横に長すぎる: 左右を切る
        let c = center_crop(2000, 500, Size { width: 704, height: 1280 });
        assert_eq!(c.height, 500);
        assert_eq!(c.width, 275);
        assert_eq!(c.x, (2000 - 275) / 2);
    }

    #[test]
    fn frames_snap_to_4n_plus_1() {
        assert_eq!(normalize_frames(Tier::Standard, 120), 121);
        assert_eq!(normalize_frames(Tier::Standard, 500), 121);
        assert_eq!(normalize_frames(Tier::Standard, 50), 49);
        assert_eq!(normalize_frames(Tier::High, 100), 81);
        assert_eq!(normalize_frames(Tier::Trial, 1), 5);
    }

    #[test]
    fn samples_are_spread_and_end_on_the_last_frame() {
        let s = sample_indices(121, 9);
        assert_eq!(s.len(), 9);
        assert_eq!(s[0], 0);
        assert_eq!(*s.last().unwrap(), 120);
        assert!(s.windows(2).all(|w| w[0] < w[1]));
        assert_eq!(sample_indices(5, 9), vec![0, 1, 2, 3, 4]);
    }

    fn params(tier: Tier) -> ClipParams {
        ClipParams::for_tier(tier, "kiln-rokuro/a.png".into(), "she smiles".into(), pick_size(tier, 1216, 832), 7)
    }

    #[test]
    fn builds_the_text_only_graph() {
        let p = ClipParams::for_tier(Tier::Standard, String::new(), "a cat walks".into(), size_for(Tier::Standard, "portrait"), 3);
        let g = build_clip_graph(&p);
        assert!(g.get("image").is_none());
        assert!(g["latent"]["inputs"].get("start_image").is_none());
        assert_eq!(g["latent"]["inputs"]["width"], 704);
        assert_eq!(g["latent"]["inputs"]["height"], 1280);
        assert!(supports_text(Tier::Trial) && supports_text(Tier::Standard) && !supports_text(Tier::High));
        assert_eq!(size_for(Tier::Standard, "square").width, size_for(Tier::Standard, "square").height);
    }

    #[test]
    fn builds_the_5b_graph() {
        let g = build_clip_graph(&params(Tier::Standard));
        assert_eq!(g["unet"]["inputs"]["unet_name"], TI2V_5B.name);
        assert_eq!(g["latent"]["class_type"], "Wan22ImageToVideoLatent");
        assert_eq!(g["latent"]["inputs"]["length"], 121);
        assert_eq!(g["latent"]["inputs"]["width"], 1280);
        assert_eq!(g["sampler"]["inputs"]["sampler_name"], "uni_pc");
        assert_eq!(g["video"]["inputs"]["fps"], 24);
        assert_eq!(g[SAVE_NODE]["inputs"]["format"], "mp4");
        assert_eq!(g[SAVE_NODE]["inputs"]["codec"], "h264");
        assert_eq!(g["pos"]["inputs"]["text"], "she smiles");
        assert_eq!(g["kiln_sample_8"]["inputs"]["batch_index"], 120);
        assert_eq!(g["kiln_preview_8"]["class_type"], "PreviewImage");
        assert!(g.get("unet_high").is_none());
        // つないだ先がすべてあること
        for (_, n) in g.as_object().unwrap() {
            for (_, v) in n["inputs"].as_object().unwrap() {
                if let Some(arr) = v.as_array() {
                    if let Some(id) = arr.first().and_then(Value::as_str) {
                        assert!(g.get(id).is_some(), "{id} がない");
                    }
                }
            }
        }
    }

    #[test]
    fn builds_the_a14b_graph_with_and_without_fast() {
        let g = build_clip_graph(&params(Tier::High));
        assert_eq!(g["unet_high"]["class_type"], "UnetLoaderGGUF");
        assert_eq!(g["vae"]["inputs"]["vae_name"], WAN21_VAE.name);
        assert_eq!(g["sampler_high"]["inputs"]["end_at_step"], 10);
        assert_eq!(g["sampler"]["inputs"]["start_at_step"], 10);
        assert_eq!(g["sampler"]["inputs"]["latent_image"], json!(["sampler_high", 0]));
        assert_eq!(g["shift_high"]["inputs"]["model"], json!(["unet_high", 0]));
        assert!(g.get("lora_high").is_none());
        let mut p = params(Tier::High);
        p.fast = true;
        let g = build_clip_graph(&p);
        assert_eq!(g["lora_high"]["inputs"]["lora_name"], FAST_LORA_HIGH.name);
        assert_eq!(g["shift_low"]["inputs"]["model"], json!(["lora_low", 0]));
        assert_eq!(g["sampler_high"]["inputs"]["steps"], 4);
        assert_eq!(g["sampler_high"]["inputs"]["cfg"], 1.0);
        assert_eq!(g["sampler_high"]["inputs"]["end_at_step"], 2);
    }

    #[test]
    fn builds_the_join_graph() {
        let g = build_join_graph("kiln-rokuro/a.mp4", "kiln-rokuro/b.mp4", 121, "kiln-rokuro/join");
        assert_eq!(g["next_trim"]["inputs"]["batch_index"], 1);
        assert_eq!(g["next_trim"]["inputs"]["length"], 120);
        assert_eq!(g["video"]["inputs"]["fps"], json!(["prev_parts", 2]));
        assert_eq!(g[SAVE_NODE]["inputs"]["filename_prefix"], "kiln-rokuro/join");
    }

    #[test]
    fn prepares_the_image_at_the_clip_size() {
        let img = image::DynamicImage::ImageRgb8(image::RgbImage::new(1216, 832));
        let mut bytes = Vec::new();
        img.write_to(&mut std::io::Cursor::new(&mut bytes), image::ImageFormat::Png).unwrap();
        let (png, src, crop) = prepare_image(&bytes, Size { width: 640, height: 352 }).unwrap();
        assert_eq!(src, (1216, 832));
        assert_eq!(crop.width, 1216);
        let out = image::load_from_memory(&png).unwrap();
        assert_eq!((out.width(), out.height()), (640, 352));
        assert!(prepare_image(b"nope", Size { width: 640, height: 352 }).is_none());
    }

    #[test]
    fn tier_keys_round_trip() {
        for t in [Tier::Trial, Tier::Standard, Tier::High] {
            assert_eq!(Tier::from_key(t.key()), Some(t));
        }
        assert!(supports_fast(Tier::High) && !supports_fast(Tier::Standard));
        assert_eq!(max_attempts(2), 6);
    }
    /// 実機の試し用: `KILN_ROKURO_TIER`（trial・standard・high）のグラフを書き出す
    /// （`cargo test -p kiln-core --lib rokuro::tests::print_graph -- --ignored --nocapture`）
    #[test]
    #[ignore]
    fn print_graph() {
        let tier = std::env::var("KILN_ROKURO_TIER").ok().and_then(|t| Tier::from_key(&t)).unwrap_or(Tier::Trial);
        let mut p = ClipParams::for_tier(tier, "example.png".into(), std::env::var("KILN_ROKURO_MOTION").unwrap_or_else(|_| "the camera slowly pushes in, gentle wind".into()), pick_size(tier, 768, 768), 42);
        p.fast = std::env::var("KILN_ROKURO_FAST").is_ok();
        p.filename_prefix = "kiln-r0/clip".into();
        println!("GRAPH{}", build_clip_graph(&p));
    }
    /// 実機の試し: 本物の ComfyUI（`KILN_COMFY_URL`。なければ 127.0.0.1:8188）で、試しの段を 1 本挽き、最後のコマから続きを挽いてつなぐ。
    /// `KILN_ROKURO_IMAGE` に元の画像（なければ ComfyUI の input の example.png）、`KILN_ROKURO_OUT` に書き出す場所。
    /// 段は `KILN_ROKURO_TIER`、コマ数は `KILN_ROKURO_FRAMES`、速く挽くは `KILN_ROKURO_FAST`（あれば）。
    /// `cargo test -p kiln-core --lib rokuro::tests::real_comfyui_clip_and_join -- --ignored --nocapture`
    #[tokio::test(flavor = "multi_thread")]
    #[ignore]
    async fn real_comfyui_clip_and_join() {
        use crate::clip_gate::{self, ClipGateConfig, Thumb};
        use crate::comfy::ComfyClient;
        use std::time::{Duration, Instant};
        let image = std::env::var("KILN_ROKURO_IMAGE").unwrap_or_else(|_| {
            format!("{}/.ksanhub/Kiln/ComfyUI/ComfyUI/input/example.png", std::env::var("USERPROFILE").unwrap())
        });
        let out = std::path::PathBuf::from(std::env::var("KILN_ROKURO_OUT").expect("KILN_ROKURO_OUT"));
        std::fs::create_dir_all(&out).unwrap();
        let tier = std::env::var("KILN_ROKURO_TIER").ok().and_then(|t| Tier::from_key(&t)).unwrap_or(Tier::Trial);
        let client = ComfyClient::new(std::env::var("KILN_COMFY_URL").unwrap_or_else(|_| "http://127.0.0.1:8188".into()), "kiln-test-rokuro");
        let bytes = std::fs::read(&image).unwrap();
        let src = image::load_from_memory(&bytes).unwrap();
        let size = pick_size(tier, src.width(), src.height());
        let (png, _, _) = prepare_image(&bytes, size).unwrap();
        let source = Thumb::from_bytes(&png).unwrap();

        // 1 本挽いて、受け取って判定する
        let throw = async |img: &str, name: &str| {
            let up = client.upload_image(std::fs::read(img).unwrap_or_else(|_| png.clone()), name, "kiln-rokuro").await.unwrap();
            let mut p = ClipParams::for_tier(tier, up, "The camera slowly pushes in, gentle wind moves the hair.".into(), size, 7);
            p.frames = match std::env::var("KILN_ROKURO_FRAMES") {
                Ok(n) => n.parse().unwrap(),
                Err(_) if tier == Tier::Trial => 33,
                Err(_) => p.frames,
            };
            p.fast = std::env::var("KILN_ROKURO_FAST").is_ok();
            p.filename_prefix = "kiln-rokuro/test".into();
            let t = Instant::now();
            let (_, outputs) = client
                .run_collect(&build_clip_graph(&p), Duration::from_millis(1500), Duration::from_secs(3 * 3600), |_| {})
                .await
                .unwrap();
            let secs = t.elapsed().as_secs();
            let video = outputs.iter().find(|o| o.node == SAVE_NODE).expect("動画");
            let mp4 = client.fetch_image(&video.file).await.unwrap();
            let mut samples: Vec<(usize, Vec<u8>)> = Vec::new();
            for o in &outputs {
                if let Some(i) = o.node.strip_prefix(PREVIEW_PREFIX).and_then(|n| n.parse().ok()) {
                    samples.push((i, client.fetch_image(&o.file).await.unwrap()));
                }
            }
            samples.sort_by_key(|x| x.0);
            (mp4, samples, secs, p.frames)
        };
        let (mp4a, samples, secs, frames) = throw("", "test-a.png").await;
        assert_eq!(&mp4a[4..8], b"ftyp", "MP4 のはず");
        assert_eq!(samples.len(), SAMPLE_COUNT as usize);
        let thumbs: Vec<Thumb> = samples.iter().filter_map(|(_, b)| Thumb::from_bytes(b)).collect();
        let m = clip_gate::measure(&thumbs, Some(&source));
        let v = clip_gate::evaluate(&m, &ClipGateConfig::default());
        println!("A: {secs}s frames={frames} metrics={} verdict={v:?}", serde_json::to_string(&m).unwrap());
        std::fs::write(out.join("a.mp4"), &mp4a).unwrap();
        let last = out.join("a-last.png");
        std::fs::write(&last, &samples.last().unwrap().1).unwrap();

        // 最後のコマから続きを挽いて、つなぐ
        let (mp4b, _, secs_b, frames_b) = throw(last.to_str().unwrap(), "test-b.png").await;
        std::fs::write(out.join("b.mp4"), &mp4b).unwrap();
        let a = client.upload_file(mp4a, "test-join-a.mp4", "kiln-rokuro", "video/mp4").await.unwrap();
        let b = client.upload_file(mp4b, "test-join-b.mp4", "kiln-rokuro", "video/mp4").await.unwrap();
        let (_, outputs) = client
            .run_collect(&build_join_graph(&a, &b, frames_b, "kiln-rokuro/test-join"), Duration::from_millis(1000), Duration::from_secs(1800), |_| {})
            .await
            .unwrap();
        let joined = client.fetch_image(&outputs.iter().find(|o| o.node == SAVE_NODE).unwrap().file).await.unwrap();
        std::fs::write(out.join("joined.mp4"), &joined).unwrap();
        println!("B: {secs_b}s, joined {} bytes", joined.len());
        assert!(joined.len() > 1000);
    }
}
