//! Civitai のページ（モデル・画像）から、焼くのに要るものを読み取る。
//!
//! - ページの URL から、モデルのページか画像のページかを見分ける（[`parse_page_url`]）
//! - 画像の生成情報（プロンプト・ネガティブ・シード・サンプラー・Clip skip・Hires・1 回目の大きさ・使ったモデルと LoRA）を読む（[`parse_image_gen`]）
//!   - LoRA は、Civitai の resources・civitaiResources・additionalResources と、プロンプトの `<lora:…>` をすべて集める
//! - A1111 の書き方（`Euler a`・`DPM++ 2M Karras`・`<lora:名前:0.8>`）を ComfyUI の書き方に直す

use reqwest::Url;
use serde::{Deserialize, Serialize};
use serde_json::Value;

/// Civitai のどのページか。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "camelCase")]
pub enum CivitaiPage {
    /// `/models/<id>`（`?modelVersionId=` があれば、その版）
    #[serde(rename_all = "camelCase")]
    Model {
        model_id: u64,
        version_id: Option<u64>,
    },
    /// `/images/<id>`
    #[serde(rename_all = "camelCase")]
    Image { image_id: u64 },
    /// `/posts/<id>`（画像をまとめた投稿）
    #[serde(rename_all = "camelCase")]
    Post { post_id: u64 },
}

/// Civitai のサイト（civitai.red・civitai.com など）の URL か。
/// 2026 年から civitai.com は全年齢向けだけを表示し、成人向けを含むすべては civitai.red にある（API はどちらも同じ）。
pub fn is_civitai_host(host: &str) -> bool {
    let h = host.to_ascii_lowercase();
    let h = h.strip_prefix("www.").unwrap_or(&h);
    h == "civitai.com" || h == "civitai.green" || h == "civitai.red"
}

/// Civitai の画像の配信元（image.civitai.com）の URL か。保存のときに、ほかの場所から取らないよう確かめる。
pub fn is_civitai_image_url(raw: &str) -> bool {
    Url::parse(raw).is_ok_and(|u| {
        u.scheme() == "https"
            && u.host_str()
                .is_some_and(|h| h.eq_ignore_ascii_case("image.civitai.com"))
    })
}

/// Civitai の動画の 1 コマを JPEG にした静止画の URL（一覧に出す小さい版）。
/// 配信元は、URL の途中の指定を `anim=false,transcode=true,width=…` にして拡張子を `.jpeg` にすると、動画の 1 コマを返す
/// （`…/<uuid>/original=true/<名前>.mp4` → `…/<uuid>/anim=false,transcode=true,width=450/<名前>.jpeg`）。
pub fn civitai_still_url(url: &str, width: u32) -> Option<String> {
    if !is_civitai_image_url(url) {
        return None;
    }
    let url = url.split(['?', '#']).next()?;
    let (head, name) = url.rsplit_once('/')?;
    // 途中の指定（original=true・width=450 など）があれば置き換え、なければ足す
    let base = match head.rsplit_once('/') {
        Some((b, opt)) if opt.contains('=') => b,
        _ => head,
    };
    let stem = name.rsplit_once('.').map_or(name, |(s, _)| s);
    (!stem.is_empty()).then(|| format!("{base}/anim=false,transcode=true,width={width}/{stem}.jpeg"))
}

/// ページの URL から、モデル・画像・投稿のどのページかを見分ける。どれでもなければ None。
pub fn parse_page_url(raw: &str) -> Option<CivitaiPage> {
    let url = Url::parse(raw.trim()).ok()?;
    if !matches!(url.scheme(), "https" | "http") || !is_civitai_host(url.host_str()?) {
        return None;
    }
    let mut seg = url.path_segments()?.filter(|s| !s.is_empty());
    let first = seg.next()?;
    let id: u64 = seg.next()?.parse().ok()?;
    let query = |k: &str| {
        url.query_pairs()
            .find(|(n, _)| n == k)
            .and_then(|(_, v)| v.parse::<u64>().ok())
    };
    match first {
        "models" => Some(CivitaiPage::Model {
            model_id: id,
            version_id: query("modelVersionId"),
        }),
        "images" => Some(CivitaiPage::Image { image_id: id }),
        "posts" => Some(CivitaiPage::Post { post_id: id }),
        _ => None,
    }
}

/// 画像の生成に使ったもの（Checkpoint・LoRA・Embedding）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GenResource {
    /// Checkpoint / LORA / TextualInversion / その他は Civitai の書き方のまま
    pub kind: String,
    /// 画像に書かれていた名前（なければ空）
    pub name: String,
    /// LoRA の強さ（Checkpoint では 1）
    pub weight: f32,
    pub version_id: Option<u64>,
    /// AutoV2（10 桁）や SHA256 のハッシュ
    pub hash: Option<String>,
}

/// 高解像度化（A1111 の Hires. fix）。1 回目に焼いたあと拡大して、もう一度焼く。
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct HiresGen {
    /// 倍率（1.5 など）
    pub scale: f32,
    /// 2 回目のステップ数（0 なら 1 回目と同じ）
    pub steps: u32,
    /// 2 回目の強さ（Denoising strength）
    pub denoise: f32,
    /// 拡大の方法（Latent・R-ESRGAN 4x+ など。書かれていたまま）
    pub upscaler: String,
    /// 2 回目の CFG（Forge の Hires CFG Scale。なければ 1 回目と同じ）
    pub cfg: Option<f32>,
}

/// 画像の生成情報。保存した作例にも JSON のまま持つので、足した項目は読めなくても既定値にする。
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct ImageGen {
    pub image_id: u64,
    /// 画像が入っている投稿
    pub post_id: Option<u64>,
    /// "image" か "video"
    pub media: String,
    pub url: String,
    /// 画像の大きさ（Hires で拡大したあと）
    pub width: u32,
    pub height: u32,
    /// 1 回目に焼いた大きさ（Hires で拡大する前）。分からなければ 0（width・height を使う）
    pub gen_width: u32,
    pub gen_height: u32,
    pub hires: Option<HiresGen>,
    /// 書かれていた VAE（ファイル名）。Kiln ではモデルに入っている VAE を使う
    pub vae: Option<String>,
    /// Kiln では反映しないもの（ADetailer など）
    pub extras: Vec<String>,
    pub nsfw_level: String,
    pub username: Option<String>,
    /// Civitai の書き方（Illustrious・Pony など）。分からなければ空
    pub base_model: String,
    /// `<lora:…>` を除いたプロンプト
    pub prompt: String,
    pub negative: String,
    pub seed: Option<u64>,
    pub steps: Option<u32>,
    pub cfg: Option<f32>,
    /// 画像に書かれていたサンプラーの名前（そのまま）
    pub sampler_raw: Option<String>,
    /// ComfyUI のサンプラー・スケジューラー（読み替えられなければ None）
    pub sampler: Option<String>,
    pub scheduler: Option<String>,
    pub clip_skip: Option<u32>,
    pub resources: Vec<GenResource>,
}

impl ImageGen {
    /// 焼くのに使えるだけの情報（プロンプト）があるか。
    pub fn has_prompt(&self) -> bool {
        !self.prompt.trim().is_empty()
    }

    /// 前の版で読み替えられなかったサンプラー（`ER SDE` など）を、今の読み替えでもう一度試す（保存した作例を読むとき）。
    pub fn remap_sampler(mut self) -> Self {
        if self.sampler.is_none() {
            if let Some(raw) = self.sampler_raw.as_deref() {
                let (sampler, scheduler) = map_sampler(raw, self.scheduler.as_deref());
                self.sampler = sampler;
                if self.scheduler.is_none() {
                    self.scheduler = scheduler;
                }
            }
        }
        self
    }
}

fn str_of(v: &Value, k: &str) -> Option<String> {
    v.get(k)
        .and_then(Value::as_str)
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
}

/// 数字は数か文字列で来る（"7" や 7.0）。
fn num_of(v: &Value, k: &str) -> Option<f64> {
    let x = v.get(k)?;
    x.as_f64()
        .or_else(|| x.as_str().and_then(|s| s.trim().parse().ok()))
}

/// Civitai の種類の書き方を、素材画面と同じ書き方にそろえる。
pub fn normalize_kind(raw: &str) -> String {
    match raw.to_ascii_lowercase().replace([' ', '_'], "").as_str() {
        "checkpoint" | "model" => "Checkpoint".into(),
        "lora" | "locon" | "lycoris" | "dora" => "LORA".into(),
        "embed" | "embedding" | "textualinversion" => "TextualInversion".into(),
        "vae" => "VAE".into(),
        _ => raw.to_string(),
    }
}

/// `<lora:名前:強さ>` を抜き出す。戻り値は（除いたあとの文, 名前と強さ）。
pub fn strip_lora_tags(prompt: &str) -> (String, Vec<(String, f32)>) {
    let mut out = String::with_capacity(prompt.len());
    let mut found = Vec::new();
    let mut rest = prompt;
    while let Some(start) = rest.find('<') {
        let Some(len) = rest[start..].find('>') else {
            break;
        };
        let inner = &rest[start + 1..start + len];
        let mut parts = inner.split(':');
        let tag = parts.next().unwrap_or("").trim().to_ascii_lowercase();
        if tag == "lora" || tag == "lyco" {
            out.push_str(&rest[..start]);
            let name = parts.next().unwrap_or("").trim().to_string();
            let weight = parts
                .next()
                .and_then(|w| w.trim().parse::<f32>().ok())
                .unwrap_or(1.0);
            if !name.is_empty() {
                found.push((name, weight));
            }
        } else {
            out.push_str(&rest[..start + len + 1]);
        }
        rest = &rest[start + len + 1..];
    }
    out.push_str(rest);
    (tidy_commas(&out), found)
}

/// 抜き出したあとに残る「, ,」や前後の区切りを片づける。改行は残す。
fn tidy_commas(s: &str) -> String {
    s.lines()
        .map(|line| {
            line.split(',')
                .map(str::trim)
                .filter(|t| !t.is_empty())
                .collect::<Vec<_>>()
                .join(", ")
        })
        .filter(|l| !l.is_empty())
        .collect::<Vec<_>>()
        .join("\n")
}

/// ComfyUI のサンプラーの名前（comfy/samplers.py の SAMPLER_NAMES）。A1111・Civitai の書き方（`ER SDE`・
/// `Euler A CFG++` など）を、区切りと大文字小文字を除いて照らし合わせるのに使う。
const COMFY_SAMPLERS: &[&str] = &[
    "euler",
    "euler_cfg_pp",
    "euler_ancestral",
    "euler_ancestral_cfg_pp",
    "heun",
    "heunpp2",
    "dpm_2",
    "dpm_2_ancestral",
    "lms",
    "dpm_fast",
    "dpm_adaptive",
    "dpmpp_2s_ancestral",
    "dpmpp_2s_ancestral_cfg_pp",
    "dpmpp_sde",
    "dpmpp_sde_gpu",
    "dpmpp_2m",
    "dpmpp_2m_cfg_pp",
    "dpmpp_2m_sde",
    "dpmpp_2m_sde_gpu",
    "dpmpp_2m_sde_heun",
    "dpmpp_2m_sde_heun_gpu",
    "dpmpp_3m_sde",
    "dpmpp_3m_sde_gpu",
    "ddpm",
    "lcm",
    "ipndm",
    "ipndm_v",
    "deis",
    "res_multistep",
    "res_multistep_cfg_pp",
    "res_multistep_ancestral",
    "res_multistep_ancestral_cfg_pp",
    "gradient_estimation",
    "gradient_estimation_cfg_pp",
    "er_sde",
    "seeds_2",
    "seeds_3",
    "sa_solver",
    "sa_solver_pece",
    "ddim",
    "uni_pc",
    "uni_pc_bh2",
];

/// ComfyUI のスケジューラーの名前（comfy/samplers.py の SCHEDULER_NAMES）。
const COMFY_SCHEDULERS: &[&str] = &["simple", "sgm_uniform", "karras", "exponential", "ddim_uniform", "beta", "normal", "linear_quadratic", "kl_optimal"];

/// 照らし合わせ用の形: 英小文字と数字だけ。`++` は `pp`、単語の `a` は `ancestral`（`Euler a`・`DPM2 a`）。
fn sampler_key(s: &str) -> String {
    let lower = s.trim().to_ascii_lowercase().replace("++", "pp");
    lower
        .split(|c: char| !c.is_ascii_alphanumeric())
        .filter(|w| !w.is_empty())
        .map(|w| if w == "a" { "ancestral" } else { w })
        .collect()
}

/// A1111 などのサンプラーの名前を、ComfyUI のサンプラーとスケジューラーに読み替える。
/// ComfyUI の名前（`euler_ancestral` など）はそのまま通す。表にない書き方は、ComfyUI のサンプラーの名前と
/// 区切り・大文字小文字を除いて照らし合わせる（`ER SDE` → `er_sde`、`Res Multistep` → `res_multistep`）。
pub fn map_sampler(raw: &str, schedule: Option<&str>) -> (Option<String>, Option<String>) {
    let mut name = raw.trim().to_ascii_lowercase();
    let mut scheduler = None;
    // もとから ComfyUI の書き方か（A1111 の書き方の「Restart」などを、そのまま通さないため）
    let comfy_style = !raw.trim().is_empty()
        && raw.trim().chars().all(|c| c.is_ascii_lowercase() || c.is_ascii_digit() || c == '_');
    for (suffix, sch) in [
        (" karras", "karras"),
        (" exponential", "exponential"),
        (" sgm uniform", "sgm_uniform"),
        (" beta", "beta"),
        (" kl optimal", "kl_optimal"),
        (" linear quadratic", "linear_quadratic"),
        (" ddim uniform", "ddim_uniform"),
    ] {
        if let Some(n) = name.strip_suffix(suffix) {
            name = n.trim().to_string();
            scheduler = Some(sch.to_string());
        }
    }
    if scheduler.is_none() {
        scheduler = schedule.and_then(|s| match s.trim().to_ascii_lowercase().as_str() {
            "karras" => Some("karras".to_string()),
            "exponential" => Some("exponential".to_string()),
            "sgm uniform" | "sgm_uniform" => Some("sgm_uniform".to_string()),
            "simple" => Some("simple".to_string()),
            "normal" | "uniform" => Some("normal".to_string()),
            "beta" => Some("beta".to_string()),
            other => {
                let k = sampler_key(other);
                COMFY_SCHEDULERS.iter().find(|n| sampler_key(n) == k).map(|n| n.to_string())
            }
        });
    }
    let sampler = match name.as_str() {
        "euler" => "euler",
        "euler a" | "euler_a" | "euler ancestral" => "euler_ancestral",
        "heun" => "heun",
        "lms" => "lms",
        "dpm2" => "dpm_2",
        "dpm2 a" => "dpm_2_ancestral",
        "dpm++ 2s a" => "dpmpp_2s_ancestral",
        "dpm++ 2m" => "dpmpp_2m",
        "dpm++ sde" => "dpmpp_sde",
        "dpm++ 2m sde" => "dpmpp_2m_sde",
        "dpm++ 2m sde gpu" => "dpmpp_2m_sde_gpu",
        "dpm++ 3m sde" => "dpmpp_3m_sde",
        "dpm fast" => "dpm_fast",
        "dpm adaptive" => "dpm_adaptive",
        "ddim" => "ddim",
        "uni_pc" | "unipc" => "uni_pc",
        "lcm" => "lcm",
        // ComfyUI の書き方（英小文字・数字・_ だけ）で書かれていれば、そのまま（追加のノードのサンプラーもある）
        n if comfy_style => return (Some(n.to_string()), scheduler),
        n => {
            let k = sampler_key(n);
            match COMFY_SAMPLERS.iter().find(|c| !k.is_empty() && sampler_key(c) == k) {
                Some(c) => c,
                None => return (None, scheduler),
            }
        }
    };
    (Some(sampler.to_string()), scheduler)
}

/// `832x1216` のような大きさを読む。
fn parse_size(s: &str) -> Option<(u32, u32)> {
    let (w, h) = s.trim().split_once(['x', 'X', '×'])?;
    let (w, h) = (w.trim().parse().ok()?, h.trim().parse().ok()?);
    (w > 0 && h > 0).then_some((w, h))
}

/// Civitai の AIR（`urn:air:sdxl:lora:civitai:12345@67890`）から版の id を読む。
fn air_version_id(s: &str) -> Option<u64> {
    if !s.starts_with("urn:air:") && !s.contains("civitai:") {
        return None;
    }
    s.rsplit_once('@')?.1.trim().parse().ok()
}

/// A1111 の Hires. fix の設定を読む。倍率が分からなければ None。
fn parse_hires(meta: &Value, base: (u32, u32)) -> Option<HiresGen> {
    let scale = num_of(meta, "Hires upscale")
        .map(|s| s as f32)
        .or_else(|| {
            // 「Hires resize: 1152x2048」（大きさで指定）のときは、1 回目の大きさとの比
            let (w, _) = parse_size(&str_of(meta, "Hires resize")?)?;
            (base.0 > 0).then(|| w as f32 / base.0 as f32)
        })
        .filter(|s| *s > 0.0)?;
    Some(HiresGen {
        scale,
        steps: num_of(meta, "Hires steps").map(|s| s as u32).unwrap_or(0),
        // 書かれていなければ A1111 の既定値
        denoise: num_of(meta, "Denoising strength").map(|d| d as f32).unwrap_or(0.7),
        upscaler: str_of(meta, "Hires upscaler").unwrap_or_else(|| "Latent".into()),
        cfg: num_of(meta, "Hires CFG Scale").map(|c| c as f32),
    })
}

/// Kiln では反映しないものの名前（ADetailer など）。
fn unsupported_extras(meta: &Value) -> Vec<String> {
    let mut out = Vec::new();
    if let Some(m) = str_of(meta, "ADetailer model") {
        out.push(format!("ADetailer（{m}）"));
    }
    if let Some(m) = str_of(meta, "Refiner") {
        out.push(format!("Refiner（{m}）"));
    }
    if meta
        .as_object()
        .is_some_and(|o| o.keys().any(|k| k.starts_with("ControlNet")))
    {
        out.push("ControlNet".into());
    }
    out
}

/// ファイル名から、フォルダと拡張子を除いた名前（`Anima\a_v1.safetensors` → `a_v1`）。
fn file_stem(name: &str) -> String {
    let file = name.rsplit(['/', '\\']).next().unwrap_or(name).trim();
    let lower = file.to_ascii_lowercase();
    let known = [".safetensors", ".ckpt", ".pt", ".pth", ".bin", ".gguf", ".sft"];
    match known.iter().find(|x| lower.ends_with(*x)) {
        Some(x) => file[..file.len() - x.len()].to_string(),
        None => file.to_string(),
    }
}

/// 記号と大文字・小文字を無視して、同じ名前か。
fn same_name(a: &str, b: &str) -> bool {
    let loose = |s: &str| s.chars().filter(|c| c.is_alphanumeric()).flat_map(char::to_lowercase).collect::<String>();
    let a = loose(a);
    !a.is_empty() && a == loose(b)
}

/// 名前だけで書かれたもの（版の id もハッシュもない）を足す。同じ種類で同じ名前のものがあれば足さない。
fn push_named(resources: &mut Vec<GenResource>, kind: String, name: String, weight: f32) {
    if name.is_empty() || resources.iter().any(|r| r.kind == kind && same_name(&r.name, &name)) {
        return;
    }
    resources.push(GenResource { kind, name, weight, version_id: None, hash: None });
}

/// ComfyUI で焼いた画像のワークフロー（meta の comfy）で読み込んでいたもの。
#[derive(Debug, Default, PartialEq)]
struct ComfyLoaders {
    /// モデル（拡張子を除いた名前）と、UNET 型（UNETLoader で読み、CLIP・VAE は別のファイル）か
    model: Option<(String, bool)>,
    loras: Vec<(String, f32)>,
    vae: Option<String>,
    clips: Vec<String>,
}

/// meta の comfy（ComfyUI のワークフロー。文字列のこともある）から、モデル・LoRA・VAE・CLIP の読み込みを拾う。
fn comfy_loaders(meta: &Value) -> Option<ComfyLoaders> {
    let raw = meta.get("comfy")?;
    let parsed;
    let v = match raw {
        Value::String(s) => {
            parsed = serde_json::from_str::<Value>(s).ok()?;
            &parsed
        }
        other => other,
    };
    let graph = v.get("prompt").filter(|p| p.is_object()).unwrap_or(v).as_object()?;
    // ノードの id の順に見る（結果を安定させる）
    let mut ids: Vec<&String> = graph.keys().collect();
    ids.sort_by_key(|id| (id.parse::<u64>().unwrap_or(u64::MAX), (*id).clone()));
    let mut out = ComfyLoaders::default();
    let add_lora = |loras: &mut Vec<(String, f32)>, name: &str, weight: f32| {
        let stem = file_stem(name);
        if !stem.is_empty() && !loras.iter().any(|(n, _)| same_name(n, &stem)) {
            loras.push((stem, weight));
        }
    };
    for id in ids {
        let node = &graph[id];
        let Some(inputs) = node.get("inputs").and_then(Value::as_object) else {
            continue;
        };
        let text = |k: &str| inputs.get(k).and_then(Value::as_str).map(str::trim).filter(|s| !s.is_empty());
        if out.model.is_none() {
            if let Some(n) = text("ckpt_name") {
                out.model = Some((file_stem(n), false));
            } else if let Some(n) = text("unet_name") {
                out.model = Some((file_stem(n), true));
            }
        }
        if out.vae.is_none() {
            out.vae = text("vae_name").map(str::to_string);
        }
        for k in ["clip_name", "clip_name1", "clip_name2", "clip_name3"] {
            if let Some(n) = text(k) {
                if !out.clips.iter().any(|c| c == n) {
                    out.clips.push(n.to_string());
                }
            }
        }
        // LoraLoader など: lora_name と強さ
        if let Some(n) = text("lora_name") {
            let w = inputs
                .get("strength_model")
                .or_else(|| inputs.get("strength"))
                .and_then(Value::as_f64)
                .unwrap_or(1.0) as f32;
            add_lora(&mut out.loras, n, w);
        }
        for v in inputs.values() {
            // LoRA Manager のノード: loras.__value__ = [{ name, strength, active }]
            let list = v.get("__value__").and_then(Value::as_array);
            for l in list.into_iter().flatten() {
                if l.get("active").and_then(Value::as_bool) == Some(false) {
                    continue;
                }
                if let Some(n) = str_of(l, "name") {
                    add_lora(&mut out.loras, &n, num_of(l, "strength").unwrap_or(1.0) as f32);
                }
            }
            // rgthree の Power Lora Loader: lora_1 = { on, lora, strength }
            if let Some(n) = v.get("lora").and_then(Value::as_str).filter(|_| v.get("on").and_then(Value::as_bool) != Some(false)) {
                add_lora(&mut out.loras, n, num_of(v, "strength").unwrap_or(1.0) as f32);
            }
        }
    }
    Some(out)
}

/// `/api/v1/images` の 1 件から生成情報を読む。
pub fn parse_image_gen(item: &Value) -> Option<ImageGen> {
    let image_id = item.get("id")?.as_u64()?;
    let empty = Value::Null;
    let meta = item.get("meta").filter(|m| m.is_object()).unwrap_or(&empty);
    // 新しい形では meta の中にさらに meta がある
    let meta = meta.get("meta").filter(|m| m.is_object()).unwrap_or(meta);

    let (prompt, lora_tags) = strip_lora_tags(&str_of(meta, "prompt").unwrap_or_default());
    let sampler_raw = str_of(meta, "sampler");
    let (sampler, scheduler) = match &sampler_raw {
        Some(s) => map_sampler(
            s,
            str_of(meta, "Schedule type")
                .or_else(|| str_of(meta, "scheduler"))
                .as_deref(),
        ),
        None => (None, None),
    };

    let mut resources: Vec<GenResource> = Vec::new();
    // 版の id で書かれたもの。同じ版が 2 度書かれていることがある（種類のないものと、あるもの）ので 1 つにまとめる
    fn push_version(resources: &mut Vec<GenResource>, kind: String, name: String, weight: f32, vid: u64) {
        if let Some(x) = resources.iter_mut().find(|x| x.version_id == Some(vid)) {
            if x.kind.is_empty() && !kind.is_empty() {
                x.kind = kind;
                x.weight = weight;
            }
            if x.name.is_empty() {
                x.name = name;
            }
            return;
        }
        resources.push(GenResource {
            kind,
            name,
            weight,
            version_id: Some(vid),
            hash: None,
        });
    }
    // Civitai で焼いた画像: 版の id で書かれている
    if let Some(list) = meta.get("civitaiResources").and_then(Value::as_array) {
        for r in list {
            let Some(vid) = r.get("modelVersionId").and_then(Value::as_u64) else {
                continue;
            };
            push_version(
                &mut resources,
                normalize_kind(&str_of(r, "type").unwrap_or_default()),
                str_of(r, "modelVersionName").unwrap_or_default(),
                num_of(r, "weight").or_else(|| num_of(r, "strength")).unwrap_or(1.0) as f32,
                vid,
            );
        }
    }
    // 前の Civitai の書き方: AIR（urn:air:…@版の id）で書かれている。
    // 名前だけのもの（ComfyUI などで焼いた画像）は、ハッシュのあるものを先に入れてから足す
    let mut named: Vec<(String, String, f32)> = Vec::new();
    if let Some(list) = meta.get("additionalResources").and_then(Value::as_array) {
        for r in list {
            let name = str_of(r, "name").unwrap_or_default();
            let kind = normalize_kind(&str_of(r, "type").unwrap_or_default());
            let weight = num_of(r, "strength").or_else(|| num_of(r, "weight")).unwrap_or(1.0) as f32;
            match air_version_id(&name) {
                Some(vid) => push_version(&mut resources, kind, String::new(), weight, vid),
                None if !name.is_empty() => named.push((kind, file_stem(&name), weight)),
                None => {}
            }
        }
    }
    // 手元で焼いた画像: 名前とハッシュで書かれている
    if let Some(list) = meta.get("resources").and_then(Value::as_array) {
        for r in list {
            let hash = str_of(r, "hash").map(|h| h.to_ascii_lowercase());
            let name = str_of(r, "name").unwrap_or_default();
            if hash.is_none() && name.is_empty() {
                continue;
            }
            let dup = resources.iter().any(|x| {
                (hash.is_some() && x.hash == hash)
                    || (!name.is_empty() && x.name.eq_ignore_ascii_case(&name))
            });
            if dup {
                continue;
            }
            resources.push(GenResource {
                kind: normalize_kind(&str_of(r, "type").unwrap_or_default()),
                name,
                weight: num_of(r, "weight").unwrap_or(1.0) as f32,
                version_id: None,
                hash,
            });
        }
    }
    // Checkpoint の書き方が「Model hash」だけのとき
    if !resources.iter().any(|r| r.kind == "Checkpoint") {
        if let Some(hash) = str_of(meta, "Model hash") {
            resources.insert(
                0,
                GenResource {
                    kind: "Checkpoint".into(),
                    name: str_of(meta, "Model").unwrap_or_default(),
                    weight: 1.0,
                    version_id: None,
                    hash: Some(hash.to_ascii_lowercase()),
                },
            );
        }
    }
    for (kind, name, weight) in named {
        push_named(&mut resources, kind, name, weight);
    }
    // ComfyUI で焼いた画像: ワークフローで読み込んでいたモデル・LoRA（名前だけ。手持ちとはファイル名で照らし合わせる）
    let comfy = comfy_loaders(meta);
    if !resources.iter().any(|r| r.kind == "Checkpoint") {
        let model = comfy
            .as_ref()
            .and_then(|c| c.model.as_ref().map(|(n, _)| n.clone()))
            .or_else(|| str_of(meta, "Model").map(|m| file_stem(&m)))
            .or_else(|| {
                meta.get("models")
                    .and_then(Value::as_array)
                    .and_then(|a| a.first())
                    .and_then(Value::as_str)
                    .map(file_stem)
            })
            .filter(|m| !m.is_empty());
        if let Some(name) = model {
            resources.insert(0, GenResource { kind: "Checkpoint".into(), name, weight: 1.0, version_id: None, hash: None });
        }
    }
    if let Some(c) = &comfy {
        for (name, weight) in &c.loras {
            push_named(&mut resources, "LORA".into(), name.clone(), *weight);
        }
    }
    // プロンプトの <lora:名前:強さ>: 同じ LoRA（名前か、A1111 の hashes の "lora:名前" のハッシュが同じ）があれば強さを当て、
    // なければ足す（Civitai が resources に入れていないもの）
    let hashes = meta.get("hashes").and_then(Value::as_object);
    for (name, weight) in &lora_tags {
        let hash = hashes
            .and_then(|h| h.iter().find(|(k, _)| k.eq_ignore_ascii_case(&format!("lora:{name}"))))
            .and_then(|(_, v)| v.as_str())
            .map(|h| h.trim().to_ascii_lowercase())
            .filter(|h| !h.is_empty());
        let same = resources.iter_mut().find(|r| {
            r.kind == "LORA" && (r.name.eq_ignore_ascii_case(name) || (hash.is_some() && r.hash == hash))
        });
        match same {
            Some(r) => r.weight = *weight,
            None => resources.push(GenResource {
                kind: "LORA".into(),
                name: name.clone(),
                weight: *weight,
                version_id: None,
                hash,
            }),
        }
    }

    let width = item
        .get("width")
        .and_then(Value::as_u64)
        .or_else(|| num_of(meta, "width").map(|x| x as u64))
        .unwrap_or(0) as u32;
    let height = item
        .get("height")
        .and_then(Value::as_u64)
        .or_else(|| num_of(meta, "height").map(|x| x as u64))
        .unwrap_or(0) as u32;
    // 1 回目の大きさ: 生成情報の width・height（A1111 の Size）。画像の大きさは Hires で拡大したあと
    let meta_size = match (num_of(meta, "width"), num_of(meta, "height")) {
        (Some(w), Some(h)) if w > 0.0 && h > 0.0 => Some((w as u32, h as u32)),
        _ => str_of(meta, "Size").as_deref().and_then(parse_size),
    };
    let hires = parse_hires(meta, meta_size.unwrap_or((0, 0)));
    let (gen_width, gen_height) = match (meta_size, &hires) {
        (Some(s), _) => s,
        // 書かれていなければ、画像の大きさを倍率で割る（8 の倍数にそろえる）
        (None, Some(h)) if width > 0 && height > 0 => (
            ((width as f32 / h.scale) as u32 / 8 * 8).max(64),
            ((height as f32 / h.scale) as u32 / 8 * 8).max(64),
        ),
        _ => (0, 0),
    };
    Some(ImageGen {
        image_id,
        post_id: item.get("postId").and_then(Value::as_u64),
        media: str_of(item, "type").unwrap_or_else(|| "image".into()),
        url: str_of(item, "url").unwrap_or_default(),
        width,
        height,
        gen_width,
        gen_height,
        hires,
        vae: str_of(meta, "VAE")
            .or_else(|| comfy.as_ref().and_then(|c| c.vae.clone()))
            .or_else(|| {
                meta.get("vaes")
                    .and_then(Value::as_array)
                    .and_then(|a| a.first())
                    .and_then(Value::as_str)
                    .map(str::to_string)
            }),
        extras: {
            let mut extras = unsupported_extras(meta);
            if let Some(c) = &comfy {
                // UNET 型のモデル（Anima・Flux の分かれたファイルなど）は、テキストエンコーダー・VAE を別のファイルから読む。
                // どれを読んでいたかは写さず、焼成の画面の「別に読み込むもの」で選んでもらう（モデルのファイルを見て、要るときだけ出る）
                if let Some((name, true)) = &c.model {
                    let clips = if c.clips.is_empty() { String::new() } else { format!("（CLIP {}）", c.clips.join("・")) };
                    extras.push(format!("UNET 型のモデル（{name}）のテキストエンコーダー・VAE{clips}。焼成の画面の「別に読み込むもの」で選ぶ"));
                }
            }
            extras
        },
        nsfw_level: str_of(item, "nsfwLevel").unwrap_or_default(),
        username: str_of(item, "username"),
        base_model: str_of(item, "baseModel")
            .or_else(|| str_of(meta, "ecosystem"))
            .or_else(|| str_of(meta, "baseModel"))
            .unwrap_or_default(),
        prompt,
        negative: str_of(meta, "negativePrompt").unwrap_or_default(),
        seed: num_of(meta, "seed").filter(|s| *s >= 0.0).map(|s| s as u64),
        steps: num_of(meta, "steps").map(|s| s as u32),
        cfg: num_of(meta, "cfgScale").map(|c| c as f32),
        sampler_raw,
        sampler,
        scheduler,
        clip_skip: num_of(meta, "clipSkip")
            .or_else(|| num_of(meta, "Clip skip"))
            .map(|c| c as u32),
        resources,
    })
}

/// Embedding の名前だけが書かれた語（A1111 の書き方）を、ComfyUI の `embedding:名前` に直す。
/// `names` は手持ちの Embedding のファイル名（拡張子なし）。
pub fn comfy_embeddings(text: &str, names: &[String]) -> String {
    if names.is_empty() {
        return text.to_string();
    }
    text.lines()
        .map(|line| {
            line.split(',')
                .map(|tok| {
                    let t = tok.trim();
                    match names.iter().find(|n| n.eq_ignore_ascii_case(t)) {
                        Some(n) => tok.replacen(t, &format!("embedding:{n}"), 1),
                        None => tok.to_string(),
                    }
                })
                .collect::<Vec<_>>()
                .join(",")
        })
        .collect::<Vec<_>>()
        .join("\n")
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn tells_model_and_image_pages_apart() {
        assert_eq!(
            parse_page_url(
                "https://civitai.com/models/827184/wai-illustrious-sdxl?modelVersionId=2883731"
            ),
            Some(CivitaiPage::Model {
                model_id: 827184,
                version_id: Some(2883731)
            })
        );
        assert_eq!(
            parse_page_url("https://civitai.com/models/827184"),
            Some(CivitaiPage::Model {
                model_id: 827184,
                version_id: None
            })
        );
        assert_eq!(
            parse_page_url("https://civitai.green/images/147902269"),
            Some(CivitaiPage::Image {
                image_id: 147902269
            })
        );
        assert_eq!(
            parse_page_url("https://civitai.red/images/147902269?postId=28128026"),
            Some(CivitaiPage::Image {
                image_id: 147902269
            })
        );
        assert_eq!(
            parse_page_url("https://civitai.red/posts/28128026"),
            Some(CivitaiPage::Post { post_id: 28128026 })
        );
        assert_eq!(parse_page_url("https://civitai.com/"), None);
        assert_eq!(parse_page_url("https://civitai.com/user/someone"), None);
        assert_eq!(parse_page_url("https://example.com/models/1"), None);
        assert_eq!(parse_page_url("not a url"), None);
    }

    #[test]
    fn accepts_only_the_civitai_image_host() {
        assert!(is_civitai_image_url(
            "https://image.civitai.com/abc/def/original=true/def.jpeg"
        ));
        assert!(!is_civitai_image_url("http://image.civitai.com/abc/def.jpeg"));
        assert!(!is_civitai_image_url("https://image.civitai.com.example/a.jpeg"));
        assert!(!is_civitai_image_url("https://example.com/image.civitai.com/a.jpeg"));
    }

    #[test]
    fn reads_models_from_a_comfyui_workflow() {
        // ComfyUI で焼いた画像: モデルは名前だけ（ハッシュなし）、LoRA は additionalResources に名前だけ、
        // ワークフロー（comfy）に UNETLoader・CLIPLoader・VAELoader・LoRA のノード
        let comfy = json!({"prompt": {
            "15": {"class_type": "VAELoader", "inputs": {"vae_name": "qwen_image_vae.safetensors"}},
            "19": {"class_type": "KSampler", "inputs": {"seed": 5, "model": ["67", 0]}},
            "44": {"class_type": "UNETLoader", "inputs": {"unet_name": "rain-unet-v1.safetensors", "weight_dtype": "default"}},
            "45": {"class_type": "CLIPLoader", "inputs": {"clip_name": "qwen_3_06b_base.safetensors", "type": "stable_diffusion"}},
            "57": {"class_type": "Lora Loader (LoraManager)", "inputs": {"text": "<lora:rain-style_v01:1.00>", "loras": {"__value__": [
                {"name": "rain-style_v01", "strength": 0.8, "active": true},
                {"name": "off-style", "strength": 1, "active": false}
            ]}}},
            "60": {"class_type": "LoraLoader", "inputs": {"lora_name": "Anima\\paper_cut.safetensors", "strength_model": 0.6, "model": ["57", 0]}}
        }});
        let g = parse_image_gen(&json!({
            "id": 9, "type": "image", "url": "https://image.civitai.com/a/b/original=true/b.jpeg", "width": 1152, "height": 1536,
            "meta": {"meta": {
                "prompt": "1girl", "Model": "rain-unet-v1", "models": ["rain-unet-v1.safetensors"], "vaes": ["qwen_image_vae.safetensors"],
                "engine": "ComfyUI", "comfy": comfy.to_string(),
                "additionalResources": [{"name": "rain-style_v01", "type": "lora", "strength": 1}]
            }}
        }))
        .unwrap();
        let names: Vec<(&str, &str)> = g.resources.iter().map(|r| (r.kind.as_str(), r.name.as_str())).collect();
        assert_eq!(names, vec![("Checkpoint", "rain-unet-v1"), ("LORA", "rain-style_v01"), ("LORA", "paper_cut")]);
        assert!(g.resources.iter().all(|r| r.version_id.is_none() && r.hash.is_none()));
        assert_eq!(g.resources[1].weight, 1.0, "additionalResources に書かれた強さ");
        assert!((g.resources[2].weight - 0.6).abs() < 1e-6);
        assert_eq!(g.vae.as_deref(), Some("qwen_image_vae.safetensors"));
        assert!(
            g.extras.iter().any(|e| e
                == "UNET 型のモデル（rain-unet-v1）のテキストエンコーダー・VAE（CLIP qwen_3_06b_base.safetensors）。焼成の画面の「別に読み込むもの」で選ぶ"),
            "{:?}",
            g.extras
        );

        // ワークフローがなくても、Model の名前と additionalResources の名前は読む
        let g = parse_image_gen(&json!({
            "id": 10,
            "meta": {"Model": "rain-mix_v2", "additionalResources": [{"name": "Illustrious/paper_cut.safetensors", "type": "lora"}]}
        }))
        .unwrap();
        let names: Vec<(&str, &str)> = g.resources.iter().map(|r| (r.kind.as_str(), r.name.as_str())).collect();
        assert_eq!(names, vec![("Checkpoint", "rain-mix_v2"), ("LORA", "paper_cut")]);
        assert!(g.extras.is_empty());
    }

    #[test]
    fn reads_the_post_and_media_type() {
        let g = parse_image_gen(&json!({
            "id": 5, "postId": 77, "type": "video", "url": "https://image.civitai.com/a/b/original=true/b.mp4",
            "width": 512, "height": 768, "meta": null
        }))
        .unwrap();
        assert_eq!((g.post_id, g.media.as_str()), (Some(77), "video"));
        // 一覧に出す静止画（動画の 1 コマ）
        assert_eq!(
            civitai_still_url(&g.url, 450).as_deref(),
            Some("https://image.civitai.com/a/b/anim=false,transcode=true,width=450/b.jpeg")
        );
        assert!(!g.has_prompt());
        // 前に保存した JSON（post_id・media がない）も読める
        let old: ImageGen = serde_json::from_value(json!({"imageId": 1, "url": "u", "prompt": "p"})).unwrap();
        assert_eq!((old.post_id, old.prompt.as_str()), (None, "p"));
    }

    #[test]
    fn strips_lora_tags_and_keeps_weights() {
        let (p, l) = strip_lora_tags(
            "masterpiece, 1girl, <lora:Style_A:0.7>, smile, <lora:Char B:1>\nnight",
        );
        assert_eq!(p, "masterpiece, 1girl, smile\nnight");
        assert_eq!(
            l,
            vec![("Style_A".to_string(), 0.7), ("Char B".to_string(), 1.0)]
        );
        // lora 以外の <…> は残す
        let (p, l) = strip_lora_tags("a <hypernet:x:1> b");
        assert_eq!(p, "a <hypernet:x:1> b");
        assert!(l.is_empty());
    }

    #[test]
    fn maps_a1111_sampler_names() {
        assert_eq!(
            map_sampler("Euler a", None),
            (Some("euler_ancestral".into()), None)
        );
        assert_eq!(
            map_sampler("DPM++ 2M Karras", None),
            (Some("dpmpp_2m".into()), Some("karras".into()))
        );
        assert_eq!(
            map_sampler("DPM++ 2M SDE", Some("Karras")),
            (Some("dpmpp_2m_sde".into()), Some("karras".into()))
        );
        assert_eq!(
            map_sampler("euler_ancestral", None),
            (Some("euler_ancestral".into()), None)
        );
        assert_eq!(
            map_sampler("Euler", Some("Automatic")),
            (Some("euler".into()), None)
        );
        assert_eq!(map_sampler("Some New Sampler", None), (None, None));
        // 表にない書き方は、ComfyUI のサンプラーの名前と照らし合わせる
        assert_eq!(map_sampler("ER SDE", Some("simple")), (Some("er_sde".into()), Some("simple".into())));
        assert_eq!(map_sampler("Euler A CFG++", None), (Some("euler_ancestral_cfg_pp".into()), None));
        assert_eq!(map_sampler("DPM++ 2M CFG++ Karras", None), (Some("dpmpp_2m_cfg_pp".into()), Some("karras".into())));
        assert_eq!(map_sampler("Res Multistep", Some("Beta")), (Some("res_multistep".into()), Some("beta".into())));
        assert_eq!(map_sampler("DPM++ 3M SDE GPU", None), (Some("dpmpp_3m_sde_gpu".into()), None));
        assert_eq!(map_sampler("SA Solver", Some("KL Optimal")), (Some("sa_solver".into()), Some("kl_optimal".into())));
        assert_eq!(map_sampler("Euler", Some("Linear Quadratic")), (Some("euler".into()), Some("linear_quadratic".into())));
        assert_eq!(map_sampler("UniPC BH2", None), (Some("uni_pc_bh2".into()), None));
        // ComfyUI にないもの（Restart など）は読み替えない
        assert_eq!(map_sampler("Restart", None), (None, None));
        // 前の版で読み替えられずに保存した作例も、読むときに読み替える
        let old = ImageGen { sampler_raw: Some("ER SDE".into()), sampler: None, scheduler: Some("simple".into()), ..Default::default() };
        let g = old.remap_sampler();
        assert_eq!((g.sampler.as_deref(), g.scheduler.as_deref()), (Some("er_sde"), Some("simple")));
        // 読み替えてあるものは変えない
        let done = ImageGen { sampler_raw: Some("Euler a".into()), sampler: Some("euler".into()), ..Default::default() };
        assert_eq!(done.remap_sampler().sampler.as_deref(), Some("euler"));
    }

    #[test]
    fn reads_a_locally_generated_image() {
        let item = json!({
            "id": 147902269, "url": "https://image.example/x.jpeg", "width": 1344, "height": 1728,
            "nsfwLevel": "None", "username": "someone", "baseModel": "Illustrious",
            "meta": {
                "seed": 2314383048u64, "steps": 50, "cfgScale": 7, "sampler": "Euler",
                "Model": "fox_v1", "Model hash": "d346f43538",
                "prompt": "masterpiece, 1girl, <lora:StyleX:0.6>, <lora:CharY:1>",
                "negativePrompt": "bad hands, lowres",
                "resources": [
                    {"hash": "4873E89E1A74", "name": "StyleX", "type": "lora", "weight": 1},
                    {"hash": "10021b9378cf", "name": "CharY", "type": "lora", "weight": 1},
                    {"hash": "d346f43538", "name": "fox_v1", "type": "model"}
                ]
            }
        });
        let g = parse_image_gen(&item).unwrap();
        assert_eq!(g.prompt, "masterpiece, 1girl");
        assert_eq!(g.negative, "bad hands, lowres");
        assert_eq!(g.seed, Some(2314383048));
        assert_eq!((g.steps, g.cfg), (Some(50), Some(7.0)));
        assert_eq!(g.sampler.as_deref(), Some("euler"));
        assert_eq!((g.width, g.height), (1344, 1728));
        assert_eq!(g.resources.len(), 3);
        let style = &g.resources[0];
        assert_eq!((style.kind.as_str(), style.weight), ("LORA", 0.6));
        assert_eq!(style.hash.as_deref(), Some("4873e89e1a74"));
        assert_eq!(g.resources[2].kind, "Checkpoint");
    }

    #[test]
    fn reads_an_image_made_on_civitai() {
        let item = json!({
            "id": 149086208, "width": 832, "height": 1216,
            "meta": {
                "seed": 1087785829, "steps": 28, "cfgScale": 7, "sampler": "euler_ancestral", "clipSkip": 2,
                "ecosystem": "Illustrious", "prompt": "masterpiece, solo", "negativePrompt": "worst quality",
                "resources": [],
                "civitaiResources": [
                    {"type": "checkpoint", "weight": 1, "modelVersionId": 2883731},
                    {"type": "lora", "weight": 0.85, "modelVersionId": 2403663}
                ]
            }
        });
        let g = parse_image_gen(&item).unwrap();
        assert_eq!(g.base_model, "Illustrious");
        assert_eq!(g.clip_skip, Some(2));
        assert_eq!(g.sampler.as_deref(), Some("euler_ancestral"));
        assert_eq!(g.resources[0].kind, "Checkpoint");
        assert_eq!(g.resources[0].version_id, Some(2883731));
        assert_eq!(
            (g.resources[1].kind.as_str(), g.resources[1].weight),
            ("LORA", 0.85)
        );
    }

    #[test]
    fn reads_hires_and_the_first_pass_size() {
        // A1111 の Hires. fix: 画像は拡大したあとの大きさ、生成情報の width・height は 1 回目の大きさ
        let item = json!({
            "id": 7, "width": 1152, "height": 2016,
            "meta": {
                "prompt": "1girl", "width": 768, "height": 1344, "steps": 30, "cfgScale": 7, "sampler": "Euler a",
                "Hires upscale": 1.5, "Hires steps": 15, "Hires upscaler": "4x-UltraSharp",
                "Denoising strength": 0.4, "Hires CFG Scale": 4,
                "ADetailer model": "face_yolov8n.pt", "VAE": "sdxl_vae.safetensors"
            }
        });
        let g = parse_image_gen(&item).unwrap();
        assert_eq!((g.width, g.height), (1152, 2016));
        assert_eq!((g.gen_width, g.gen_height), (768, 1344));
        let h = g.hires.unwrap();
        assert_eq!((h.scale, h.steps, h.denoise, h.upscaler.as_str(), h.cfg), (1.5, 15, 0.4, "4x-UltraSharp", Some(4.0)));
        assert_eq!(g.vae.as_deref(), Some("sdxl_vae.safetensors"));
        assert_eq!(g.extras, ["ADetailer（face_yolov8n.pt）"]);

        // 大きさで指定した Hires（Hires resize）と、文字の Size。強さが書かれていなければ A1111 の既定値
        let g = parse_image_gen(&json!({
            "id": 8, "width": 1248, "height": 1824,
            "meta": {"prompt": "1girl", "Size": "832x1216", "Hires resize": "1248x1824", "Hires upscaler": "Latent"}
        }))
        .unwrap();
        assert_eq!((g.gen_width, g.gen_height), (832, 1216));
        let h = g.hires.unwrap();
        assert_eq!((h.scale, h.denoise, h.steps), (1.5, 0.7, 0));

        // Hires なし: 1 回目の大きさは画像と同じ
        let g = parse_image_gen(&json!({"id": 9, "width": 832, "height": 1216, "meta": {"prompt": "a", "width": 832, "height": 1216}})).unwrap();
        assert_eq!(((g.gen_width, g.gen_height), g.hires), ((832, 1216), None));
        assert!(g.extras.is_empty());
    }

    #[test]
    fn collects_every_lora() {
        let item = json!({
            "id": 10,
            "meta": {
                "prompt": "1girl, <lora:StyleX:0.6>, <lora:OnlyInPrompt:0.3>, <lora:Hashed:0.8>",
                "hashes": {"model": "d346f43538", "lora:Hashed": "ABCDEF123456"},
                "resources": [
                    {"hash": "4873e89e1a74", "name": "StyleX", "type": "lora", "weight": 1},
                    {"hash": "abcdef123456", "name": "hashed_file_v2", "type": "lora", "weight": 1}
                ],
                "civitaiResources": [
                    {"weight": 1, "modelVersionId": 300},
                    {"type": "lora", "weight": 0.5, "modelVersionId": 300},
                    {"type": "lora", "weight": 0.7, "modelVersionId": 301}
                ],
                "additionalResources": [
                    {"name": "urn:air:sdxl:lora:civitai:12345@67890", "type": "lora", "strength": 0.9},
                    {"name": "not-an-air", "type": "lora", "strength": 1}
                ]
            }
        });
        let g = parse_image_gen(&item).unwrap();
        let loras: Vec<(Option<u64>, &str, f32)> = g
            .resources
            .iter()
            .filter(|r| r.kind == "LORA")
            .map(|r| (r.version_id, r.name.as_str(), r.weight))
            .collect();
        assert_eq!(
            loras,
            [
                // 同じ版が種類なし・ありの 2 度書かれていても 1 つ（種類のあるほうの強さ）
                (Some(300), "", 0.5),
                (Some(301), "", 0.7),
                (Some(67890), "", 0.9),
                (None, "StyleX", 0.6),
                // ハッシュが同じなら、resources にある名前のものと同じとみなす（強さはプロンプトのもの）
                (None, "hashed_file_v2", 0.8),
                // AIR でない名前だけのもの（ComfyUI などで焼いた画像）も、名前で足す
                (None, "not-an-air", 1.0),
                // プロンプトにだけ書かれていた LoRA
                (None, "OnlyInPrompt", 0.3),
            ]
        );
        assert_eq!(g.resources.len(), 7);
        assert_eq!(g.prompt, "1girl");
    }

    #[test]
    fn image_without_meta_has_no_prompt() {
        let g = parse_image_gen(&json!({"id": 1, "meta": null})).unwrap();
        assert!(!g.has_prompt());
        assert!(g.resources.is_empty());
    }

    #[test]
    fn rewrites_bare_embedding_names() {
        let names = vec!["EasyNegative".to_string()];
        assert_eq!(
            comfy_embeddings("easynegative, lowres, EasyNegativeV2", &names),
            "embedding:EasyNegative, lowres, EasyNegativeV2"
        );
        assert_eq!(comfy_embeddings("lowres", &[]), "lowres");
    }
}
