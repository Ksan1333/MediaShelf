//! ComfyUI のモデルフォルダの扱い: 種類ごとの配置先、ファイル名の無害化、手持ちの一覧、付随情報（サイドカー）。

use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};

/// Kiln が扱うモデルの種類と、ComfyUI の `models/` 以下のフォルダ名。
pub fn folder_for(kind: &str) -> Option<&'static str> {
    match kind.to_ascii_lowercase().as_str() {
        "checkpoint" => Some("checkpoints"),
        "lora" | "locon" | "dora" | "lycoris" => Some("loras"),
        "textualinversion" | "embedding" => Some("embeddings"),
        "vae" => Some("vae"),
        // 拡散モデルだけのモデル（Anima など）と一緒に読み込むテキストエンコーダー
        "textencoder" | "text_encoder" => Some("text_encoders"),
        "controlnet" => Some("controlnet"),
        "upscaler" => Some("upscale_models"),
        // 拡散モデルだけのファイル（ろくろの動画のモデルなど。GGUF も）
        "diffusionmodel" | "diffusion_model" | "diffusion_models" | "unet" => Some("diffusion_models"),
        _ => None,
    }
}

/// 読み込んでも任意のコードを実行されない形式か（safetensors と GGUF。どちらも重みのデータだけ）。
pub fn is_safe_format(name: &str) -> bool {
    let lower = name.to_ascii_lowercase();
    lower.ends_with(".safetensors") || lower.ends_with(".gguf")
}

/// 手持ちの一覧で見るフォルダ（表示名, フォルダ名）。
pub const LOCAL_FOLDERS: [(&str, &str); 8] = [
    ("Checkpoint", "checkpoints"),
    ("LORA", "loras"),
    ("TextualInversion", "embeddings"),
    ("VAE", "vae"),
    ("TextEncoder", "text_encoders"),
    ("Controlnet", "controlnet"),
    ("Upscaler", "upscale_models"),
    ("DiffusionModel", "diffusion_models"),
];

/// ファイル名やフォルダ名に使えない文字を置き換え、親フォルダへの移動（..）を防ぐ。
pub fn sanitize_name(raw: &str) -> String {
    let base = raw.rsplit(['/', '\\']).next().unwrap_or("");
    let cleaned: String = base
        .chars()
        .map(|c| {
            if c.is_control() || "<>:\"/\\|?*".contains(c) {
                '_'
            } else {
                c
            }
        })
        .collect();
    let trimmed = cleaned.trim().trim_matches('.').trim();
    if trimmed.is_empty() {
        "model".to_string()
    } else {
        trimmed.to_string()
    }
}

/// モデル名を比べるための形（区切りを / に、小文字に）。
pub fn name_key(name: &str) -> String {
    name.trim().replace('\\', "/").to_lowercase()
}

/// `name` を、ComfyUI が返した一覧の書き方に合わせる。
/// Windows の ComfyUI はサブフォルダを `\` で区切るので、Kiln が `/` で持っている名前はそのままでは通らない。
/// 一覧にない名前は None（ComfyUI に入っていない）。
///
/// 同じ書き方がなければ、フォルダを除いたファイル名が同じもの（1 つだけのとき）にする。
/// Civitai の画像から入れた、ダウンロード前の LoRA（ファイル名だけ分かっている）を、置かれたあとに当てはめるため。
pub fn resolve_name(name: &str, available: &[String]) -> Option<String> {
    if available.iter().any(|a| a == name) {
        return Some(name.to_string());
    }
    let key = name_key(name);
    if let Some(a) = available.iter().find(|a| name_key(a) == key) {
        return Some(a.clone());
    }
    let file = |s: &str| name_key(s).rsplit('/').next().unwrap_or_default().to_string();
    let want = file(name);
    let mut same = available.iter().filter(|a| file(a) == want);
    match (same.next(), same.next()) {
        (Some(a), None) => Some(a.clone()),
        _ => None,
    }
}

/// ベースモデル名をサブフォルダ名にする（例: "SDXL 1.0" → "SDXL_1.0"）。
pub fn base_folder(base_model: &str) -> String {
    sanitize_name(&base_model.replace(' ', "_"))
}

/// 配置先のフォルダ。種類が扱えなければ None。
pub fn destination_dir(
    models_root: &Path,
    kind: &str,
    base_model: &str,
    by_base: bool,
) -> Option<PathBuf> {
    let mut dir = models_root.join(folder_for(kind)?);
    if by_base && !base_model.trim().is_empty() {
        dir = dir.join(base_folder(base_model));
    }
    Some(dir)
}

/// ダウンロードしたモデルと一緒に保存する付随情報（`<ファイル名>.civitai.json`）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize, Default)]
#[serde(default, rename_all = "camelCase")]
pub struct Sidecar {
    pub model_id: u64,
    pub version_id: u64,
    pub model_name: String,
    pub version_name: String,
    pub kind: String,
    pub base_model: String,
    pub trained_words: Vec<String>,
    pub sha256: String,
    /// 例: 「商用利用可」「商用利用不可」
    pub license: String,
    pub url: String,
    pub preview_url: Option<String>,
    /// 作例の画像を 4 枚まで（素材の画面で参考に並べる）。前の版で書いた付随情報にはない（あとから足す）
    pub previews: Vec<String>,
    /// Civitai のタグ（カテゴリーを 1 つ含む。LoRA のジャンルを決めるのに使う）。
    /// まだ取っていなければ None（焼成の画面を開いたときに Civitai から取って足す。タグがなければ空）
    #[serde(skip_serializing_if = "Option::is_none")]
    pub tags: Option<Vec<String>>,
}

pub fn sidecar_path(model_file: &Path) -> PathBuf {
    let mut name = model_file.file_name().unwrap_or_default().to_os_string();
    name.push(".civitai.json");
    model_file.with_file_name(name)
}

pub fn read_sidecar(model_file: &Path) -> Option<Sidecar> {
    serde_json::from_str(&std::fs::read_to_string(sidecar_path(model_file)).ok()?).ok()
}

pub fn write_sidecar(model_file: &Path, s: &Sidecar) -> std::io::Result<()> {
    std::fs::write(
        sidecar_path(model_file),
        serde_json::to_string_pretty(s).unwrap_or_default(),
    )
}

/// 手持ちのモデル1件。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LocalModel {
    pub kind: String,
    /// ComfyUI で指定するときの名前（種類のフォルダからの相対パス、区切りは /）
    pub name: String,
    pub path: String,
    pub size: u64,
    pub sidecar: Option<Sidecar>,
    /// 退避先（OFF）にあるもの。ComfyUI からは見えない
    #[serde(default)]
    pub archived: bool,
    /// LoRA のジャンル（付随情報と名前から自動で決めたもの。genre.rs）。手で決めたものは設定の lora_genres にある
    #[serde(default)]
    pub genre: Option<String>,
    /// 付随情報にトリガー語がない LoRA の、ファイルの学習の情報から推定したトリガー語（lora_meta.rs）
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub file_triggers: Vec<String>,
}

const MODEL_EXTS: [&str; 6] = ["safetensors", "gguf", "ckpt", "pt", "pth", "bin"];

/// モデルのファイル（拡張子で見る）か。
pub fn is_model_file(p: &Path) -> bool {
    p.extension()
        .and_then(|x| x.to_str())
        .is_some_and(|e| MODEL_EXTS.contains(&e.to_ascii_lowercase().as_str()))
}

/// モデルのフォルダ（checkpoints・loras など）の更新日時を今にする。戻り値は更新できたフォルダの数。
///
/// ComfyUI はフォルダの更新日時が変わったときだけファイルの一覧を読み直す。
/// exFAT のドライブでは、ファイルを足してもフォルダの更新日時が変わらないため、ComfyUI を再起動するまで新しいモデルが出てこない。
/// 一覧を読む前にこれを呼べば、ComfyUI が読み直す。ファイルの中身には触れない。
pub fn touch_model_dirs(models_root: &Path) -> usize {
    LOCAL_FOLDERS
        .iter()
        .map(|(_, dir)| models_root.join(dir))
        .filter(|p| p.is_dir())
        .filter(|p| touch_dir(p).is_ok())
        .count()
}

fn touch_dir(dir: &Path) -> std::io::Result<()> {
    #[cfg(windows)]
    let f = {
        use std::os::windows::fs::OpenOptionsExt;
        // フォルダを開くには FILE_FLAG_BACKUP_SEMANTICS、日時を変えるには FILE_WRITE_ATTRIBUTES が要る
        const FILE_WRITE_ATTRIBUTES: u32 = 0x0100;
        const FILE_FLAG_BACKUP_SEMANTICS: u32 = 0x0200_0000;
        std::fs::OpenOptions::new()
            .access_mode(FILE_WRITE_ATTRIBUTES)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
            .open(dir)?
    };
    #[cfg(not(windows))]
    let f = std::fs::File::open(dir)?;
    f.set_modified(std::time::SystemTime::now())
}

/// `models_root` 以下の手持ちのモデルを種類ごとに集める（サブフォルダも含む）。
pub fn scan_models(models_root: &Path) -> Vec<LocalModel> {
    scan_tree(models_root, false)
}

/// 退避先（OFF にしたモデルの置き場。中は models と同じ並び）のモデルを集める。
pub fn scan_archive(archive_root: &Path) -> Vec<LocalModel> {
    scan_tree(archive_root, true)
}

/// モデルのファイルに付いているファイル（Kiln の付随情報、ほかのツールが置くプレビュー画像）のうち、あるもの。
/// モデルを動かす・消すときに一緒に扱う。
pub fn companion_files(model_file: &Path) -> Vec<PathBuf> {
    let mut out = vec![sidecar_path(model_file)];
    if let (Some(dir), Some(stem)) = (model_file.parent(), model_file.file_stem()) {
        for ext in ["preview.png", "preview.jpg", "preview.jpeg", "preview.webp"] {
            let mut name = stem.to_os_string();
            name.push(".");
            name.push(ext);
            out.push(dir.join(name));
        }
    }
    out.into_iter().filter(|p| p.is_file()).collect()
}

/// `path` が `root` の中にあれば、root からの場所（.. などを含まない）を返す。
pub fn relative_in(root: &Path, path: &Path) -> Option<PathBuf> {
    let rel = path.strip_prefix(root).ok()?;
    let ok = rel.components().count() > 0
        && rel
            .components()
            .all(|c| matches!(c, std::path::Component::Normal(_)));
    ok.then(|| rel.to_path_buf())
}

fn scan_tree(models_root: &Path, archived: bool) -> Vec<LocalModel> {
    let mut out = Vec::new();
    for (kind, folder) in LOCAL_FOLDERS {
        let dir = models_root.join(folder);
        let mut stack = vec![dir.clone()];
        while let Some(d) = stack.pop() {
            let Ok(entries) = std::fs::read_dir(&d) else {
                continue;
            };
            for e in entries.flatten() {
                let p = e.path();
                if p.is_dir() {
                    stack.push(p);
                    continue;
                }
                let ext = p
                    .extension()
                    .and_then(|x| x.to_str())
                    .unwrap_or("")
                    .to_ascii_lowercase();
                if !MODEL_EXTS.contains(&ext.as_str()) {
                    continue;
                }
                let rel = p
                    .strip_prefix(&dir)
                    .unwrap_or(&p)
                    .to_string_lossy()
                    .replace('\\', "/");
                let sidecar = read_sidecar(&p);
                let genre = (kind == "LORA")
                    .then(|| crate::genre::auto_genre(&rel, sidecar.as_ref()))
                    .flatten()
                    .map(str::to_string);
                // Civitai にトリガー語がない LoRA は、ファイルの見出しから推定する（2026-11-20）
                let file_triggers = if kind == "LORA"
                    && sidecar.as_ref().is_none_or(|s| s.trained_words.iter().all(|w| w.trim().is_empty()))
                {
                    crate::lora_meta::file_triggers(&p, &rel)
                } else {
                    Vec::new()
                };
                out.push(LocalModel {
                    kind: kind.to_string(),
                    name: rel,
                    path: p.display().to_string(),
                    size: e.metadata().map(|m| m.len()).unwrap_or(0),
                    sidecar,
                    archived,
                    genre,
                    file_triggers,
                });
            }
        }
    }
    out.sort_by(|a, b| {
        (a.kind.as_str(), a.name.to_lowercase()).cmp(&(b.kind.as_str(), b.name.to_lowercase()))
    });
    out
}

#[cfg(test)]
mod archive_tests {
    use super::*;

    #[test]
    fn lists_archived_models_with_their_companions() {
        let root = std::env::temp_dir().join(format!("kiln-archive-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let lora = root.join("loras").join("Illustrious");
        std::fs::create_dir_all(&lora).unwrap();
        let file = lora.join("style.safetensors");
        std::fs::write(&file, b"weights").unwrap();
        std::fs::write(lora.join("style.safetensors.civitai.json"), b"{}").unwrap();
        std::fs::write(lora.join("style.preview.png"), b"png").unwrap();
        std::fs::write(lora.join("style2.safetensors"), b"other").unwrap();

        let list = scan_archive(&root);
        assert_eq!(list.len(), 2);
        assert!(list.iter().all(|m| m.archived && m.kind == "LORA"));
        assert_eq!(list[0].name, "Illustrious/style.safetensors");
        assert!(!scan_models(&root)[0].archived);

        let mut c = companion_files(&file);
        c.sort();
        assert_eq!(
            c,
            vec![lora.join("style.preview.png"), lora.join("style.safetensors.civitai.json")]
        );
        assert_eq!(
            relative_in(&root, &file),
            Some(PathBuf::from("loras").join("Illustrious").join("style.safetensors"))
        );
        assert_eq!(relative_in(&root, &root), None);
        assert_eq!(relative_in(&lora, &root.join("checkpoints").join("a.safetensors")), None);
        let _ = std::fs::remove_dir_all(&root);
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn touches_model_folders() {
        let root = std::env::temp_dir().join(format!("kiln-touch-{}", std::process::id()));
        std::fs::create_dir_all(root.join("checkpoints")).unwrap();
        std::fs::create_dir_all(root.join("loras")).unwrap();
        let old = std::time::SystemTime::UNIX_EPOCH + std::time::Duration::from_secs(1_700_000_000);
        super::touch_dir(&root.join("checkpoints")).unwrap();
        // いったん古い日時にしてから、今に戻るかを見る
        #[cfg(windows)]
        {
            use std::os::windows::fs::OpenOptionsExt;
            let f = std::fs::OpenOptions::new()
                .access_mode(0x0100)
                .custom_flags(0x0200_0000)
                .open(root.join("checkpoints"))
                .unwrap();
            f.set_modified(old).unwrap();
        }
        #[cfg(not(windows))]
        std::fs::File::open(root.join("checkpoints")).unwrap().set_modified(old).unwrap();
        assert_eq!(super::touch_model_dirs(&root), 2, "あるフォルダだけ");
        let m = std::fs::metadata(root.join("checkpoints")).unwrap().modified().unwrap();
        assert!(m > old + std::time::Duration::from_secs(60));
        std::fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn resolves_names_written_with_either_separator() {
        use super::resolve_name;
        let win = vec![
            "Illustrious\\mina.safetensors".to_string(),
            "base.safetensors".to_string(),
        ];
        assert_eq!(
            resolve_name("Illustrious/mina.safetensors", &win).as_deref(),
            Some("Illustrious\\mina.safetensors")
        );
        assert_eq!(
            resolve_name("illustrious/MINA.safetensors", &win).as_deref(),
            Some("Illustrious\\mina.safetensors")
        );
        assert_eq!(
            resolve_name("base.safetensors", &win).as_deref(),
            Some("base.safetensors")
        );
        assert_eq!(resolve_name("missing.safetensors", &win), None);
        let unix = vec!["Illustrious/mina.safetensors".to_string()];
        assert_eq!(
            resolve_name("Illustrious\\mina.safetensors", &unix).as_deref(),
            Some("Illustrious/mina.safetensors")
        );
        // フォルダが分からなくても、ファイル名が同じものが 1 つだけなら当てはめる（ダウンロード前に入れた LoRA）
        assert_eq!(
            resolve_name("MINA.safetensors", &win).as_deref(),
            Some("Illustrious\\mina.safetensors")
        );
        let twice = vec!["Pony\\style.safetensors".to_string(), "Illustrious\\style.safetensors".to_string()];
        assert_eq!(resolve_name("style.safetensors", &twice), None);
        assert_eq!(
            resolve_name("Pony/style.safetensors", &twice).as_deref(),
            Some("Pony\\style.safetensors")
        );
    }

    use super::*;

    #[test]
    fn maps_kinds_to_comfy_folders() {
        assert_eq!(folder_for("Checkpoint"), Some("checkpoints"));
        assert_eq!(folder_for("LORA"), Some("loras"));
        assert_eq!(folder_for("LoCon"), Some("loras"));
        assert_eq!(folder_for("TextualInversion"), Some("embeddings"));
        assert_eq!(folder_for("Upscaler"), Some("upscale_models"));
        assert_eq!(folder_for("TextEncoder"), Some("text_encoders"));
        assert_eq!(folder_for("Workflows"), None);
    }

    #[test]
    fn sanitizes_names_and_blocks_traversal() {
        assert_eq!(sanitize_name("../../evil.safetensors"), "evil.safetensors");
        assert_eq!(sanitize_name("C:\\x\\a?b*.safetensors"), "a_b_.safetensors");
        assert_eq!(sanitize_name(".."), "model");
        assert_eq!(base_folder("SDXL 1.0"), "SDXL_1.0");
    }

    #[test]
    fn destination_uses_base_subfolder_when_asked() {
        let root = Path::new("/comfy/models");
        assert_eq!(
            destination_dir(root, "LORA", "Illustrious", true).unwrap(),
            root.join("loras").join("Illustrious")
        );
        assert_eq!(
            destination_dir(root, "Checkpoint", "Pony", false).unwrap(),
            root.join("checkpoints")
        );
        assert_eq!(destination_dir(root, "Other", "x", true), None);
    }

    #[test]
    fn scans_models_with_sidecars() {
        let root = std::env::temp_dir().join(format!("kiln-models-{}", std::process::id()));
        let lora_dir = root.join("loras").join("Illustrious");
        std::fs::create_dir_all(&lora_dir).unwrap();
        std::fs::create_dir_all(root.join("checkpoints")).unwrap();
        std::fs::write(root.join("checkpoints").join("b.safetensors"), b"12345").unwrap();
        let lora = lora_dir.join("rain.safetensors");
        std::fs::write(&lora, b"1").unwrap();
        std::fs::write(lora_dir.join("notes.txt"), b"x").unwrap();
        write_sidecar(
            &lora,
            &Sidecar {
                trained_words: vec!["rain".into()],
                ..Default::default()
            },
        )
        .unwrap();

        let list = scan_models(&root);
        assert_eq!(list.len(), 2, "モデル以外のファイルは含めない");
        assert_eq!(
            (list[0].kind.as_str(), list[0].name.as_str(), list[0].size),
            ("Checkpoint", "b.safetensors", 5)
        );
        assert_eq!(list[1].name, "Illustrious/rain.safetensors");
        assert_eq!(
            list[1].sidecar.as_ref().unwrap().trained_words,
            vec!["rain"]
        );
        // LoRA にはジャンルを付ける（分からなければ None）。チェックポイントには付けない
        assert_eq!((list[0].genre.as_deref(), list[1].genre.as_deref()), (None, None));
        std::fs::remove_dir_all(&root).ok();
    }
}
