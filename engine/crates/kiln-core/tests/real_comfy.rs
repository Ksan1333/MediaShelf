//! 本物の ComfyUI で、モデルの種類ごとに 1 枚焼けるかを確かめる（ふだんは飛ばす。`comfyui.lock` を上げるとき・モデルの種類を足すときに使う）。
//!
//! - `KILN_COMFY_URL`: 試す ComfyUI（例 `http://127.0.0.1:8199`）。利用者の ComfyUI ではなく、別に立てたもの
//! - `KILN_REAL_MODELS`: checkpoints のフォルダとその中の名前を `|` で、モデルごとに `;` で区切る
//! - `KILN_REAL_OUT`: できた画像を置く場所
//! - `KILN_REAL_HIRES`: あれば高解像度化と img2img も試す
//!
//! `cargo test --release -p kiln-core --test real_comfy -- --ignored --nocapture`

use std::{path::Path, time::{Duration, Instant}};

use kiln_core::{
    workflow::upscale_graph,
    autoset::{self, AutoInput},
    comfy::ComfyClient,
    parts,
    prompt::{self, BaseModel, Orientation},
    workflow::{GenParams, HIRES_LATENT, HiresSpec, InitImage, ModelKind, ModelParts, Workflow},
};

#[tokio::test(flavor = "multi_thread")]
#[ignore]
async fn fires_each_model() {
    let client = ComfyClient::new(std::env::var("KILN_COMFY_URL").expect("KILN_COMFY_URL"), "kiln-real-test");
    let out = std::path::PathBuf::from(std::env::var("KILN_REAL_OUT").expect("KILN_REAL_OUT"));
    std::fs::create_dir_all(&out).unwrap();
    println!("ComfyUI {:?}", client.system_stats().await.unwrap().comfyui_version);
    let (encoders, _) = client.text_encoder_options().await.unwrap();
    let vaes = client.list_vaes().await.unwrap();
    let known = client.list_checkpoints().await.unwrap();
    for item in std::env::var("KILN_REAL_MODELS").expect("KILN_REAL_MODELS").split(';').filter(|s| !s.is_empty()) {
        let (root, name) = item.split_once('|').expect("フォルダ|名前");
        let ckpt = known.iter().find(|k| k.replace('\\', "/") == name.replace('\\', "/")).unwrap_or_else(|| panic!("{name} が一覧にない: {known:?}")).clone();
        let contents = parts::inspect(&Path::new(root).join(name)).expect("見出し");
        let family = parts::family_of(&contents, None, name);
        let base = family.and_then(|f| f.base).unwrap_or(BaseModel::Illustrious);
        let r = autoset::recommend(&AutoInput { base_model: base, orientation: Orientation::Portrait, checkpoint: name.into(), checkpoint_base: None }, &[]);
        let body = if base.uses_tags() {
            "1girl, solo, umbrella, rain, night, street, upper body"
        } else {
            "A candid photo of a red umbrella leaning against a wooden bench in a quiet park after rain. Soft overcast light, shallow depth of field."
        };
        let text = prompt::compose(body, r.base_model, &[]);
        let part = contents.needs_parts().then(|| {
            let f = family.expect("種類");
            ModelParts {
                text_encoder: (!contents.text_encoder).then(|| f.pick_text_encoder(&encoders).expect("テキストエンコーダー").clone()),
                clip_type: f.clip_type.into(),
                vae: (!contents.vae).then(|| f.pick_vae(&vaes).expect("VAE").clone()),
            }
        });
        let params = GenParams {
            positive: text.positive, negative: text.negative, steps: r.steps, cfg: r.cfg, sampler_name: r.sampler, scheduler: r.scheduler,
            width: r.width, height: r.height, checkpoint: Some(ckpt), parts: part, kind: ModelKind::of(&contents, family, name), ..Default::default()
        };
        let stem = Path::new(name).file_stem().unwrap().to_string_lossy().into_owned();
        println!("## {stem} {:?} {}x{} steps={} cfg={} {}/{} parts={:?}", params.kind, params.width, params.height, params.steps, params.cfg, params.sampler_name, params.scheduler, params.parts);
        let fire = async |p: GenParams, label: &str| {
            let t = Instant::now();
            let (_, images) = client.run_collect(&Workflow::default_txt2img().apply(&p), Duration::from_millis(250), Duration::from_secs(1800), |_| {}).await.unwrap_or_else(|e| panic!("{stem} {label}: {e}"));
            let secs = t.elapsed().as_secs_f32();
            let png = client.fetch_image(&images[0].file).await.unwrap();
            let file = out.join(format!("{stem}-{label}.png"));
            std::fs::write(&file, &png).unwrap();
            let size = image::load_from_memory(&png).map(|i| (i.width(), i.height())).unwrap();
            println!("{label}: {secs:.1}s {size:?}");
            (file, size)
        };
        // 1 枚目は読み込みを含む。2・3 枚目が続けて焼くときの時間
        let mut first = None;
        for seed in 1..=3u64 {
            let (file, size) = fire(GenParams { seed, ..params.clone() }, &format!("{seed}")).await;
            assert_eq!(size, (params.width, params.height));
            first.get_or_insert(file);
        }
        if std::env::var("KILN_REAL_HIRES").is_ok() {
            let hires = HiresSpec { scale: 1.5, steps: 0, denoise: 0.4, cfg: None, upscaler: HIRES_LATENT.into() };
            let (_, size) = fire(GenParams { seed: 1, hires: Some(hires.clone()), ..params.clone() }, "hires").await;
            assert_eq!(size, hires.target_size(params.width, params.height), "高解像度化の大きさ");
            let up = client.upload_image(std::fs::read(first.unwrap()).unwrap(), "real-init.png", "kiln").await.unwrap();
            if let Some(model) = client.list_upscale_models().await.unwrap().first() {
                let spec = HiresSpec { upscaler: model.clone(), ..hires };
                fire(GenParams { seed: 1, hires: Some(spec), ..params.clone() }, "hires-model").await;
                let t = Instant::now();
                let (_, images) = client.run_collect(&upscale_graph(&up, model, "kiln-real/up"), Duration::from_millis(250), Duration::from_secs(600), |_| {}).await.unwrap();
                let png = client.fetch_image(&images[0].file).await.unwrap();
                println!("upscale: {:.1}s {:?}", t.elapsed().as_secs_f32(), image::load_from_memory(&png).map(|i| (i.width(), i.height())).unwrap());
            }
            let init = InitImage { path: String::new(), denoise: 0.5, uploaded: Some(up) };
            fire(GenParams { seed: 2, init_image: Some(init), ..params.clone() }, "img2img").await;
        }
    }
}
