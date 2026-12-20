//! ろくろを準備する（動画のモデルと拡張ノード）。
//!
//! - 状態: 段ごとに、要るモデルが ComfyUI の models にあるか（ON）・退避先にあるか（OFF）・ないか、
//!   要るノードが ComfyUI にあるか、置き場所の空き
//! - モデル: Hugging Face から、グラフで使う名前のまま `models\<フォルダ>\` に入れる（今のダウンロードの仕組み。再開・SHA-256 の照合・中止）。
//!   OFF のものは ON に戻す（素材の ON / OFF と同じ）
//! - 拡張ノード ComfyUI-GGUF（高画質の段だけ）: 決めた版（コミット）のアーカイブを GitHub から取り、Kiln に書いた SHA-256 と照らしてから
//!   `custom_nodes\ComfyUI-GGUF\` に展開し、ポータブル版の `python_embeded` で requirements を入れる。入れたら ComfyUI の再起動が要る

use std::{
    io::Read,
    path::{Path, PathBuf},
    sync::atomic::AtomicBool,
};

use kiln_core::{
    comfy::ComfyClient,
    rokuro::{self, ModelFile, Tier},
};
use serde::Serialize;
use sha2::{Digest, Sha256};
use crate::host::AppHandle;

use crate::{AppState, archive, materials, tool_install};

/// 入れるもののまとまり。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Set {
    /// 標準と試し（TI2V-5B）
    Standard,
    /// 高画質（I2V-A14B の GGUF）
    High,
    /// 速く挽く（Lightning の LoRA）
    Fast,
}

impl Set {
    pub fn from_key(s: &str) -> Option<Self> {
        match s {
            "standard" => Some(Set::Standard),
            "high" => Some(Set::High),
            "fast" => Some(Set::Fast),
            _ => None,
        }
    }

    fn files(self) -> Vec<ModelFile> {
        match self {
            Set::Standard => rokuro::tier_files(Tier::Standard),
            Set::High => rokuro::tier_files(Tier::High),
            Set::Fast => rokuro::fast_files(),
        }
    }
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct FileState {
    #[serde(flatten)]
    pub file: ModelFile,
    /// on（ComfyUI の models にある）・off（退避先にある）・missing
    pub state: &'static str,
    /// 今ある場所
    pub path: Option<String>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SetState {
    pub key: &'static str,
    pub label: &'static str,
    pub files: Vec<FileState>,
    /// 入れるのに要る大きさ（ないものの合計）
    pub need_bytes: u64,
    /// ComfyUI にないノード（ComfyUI に届かなければ空）
    pub missing_nodes: Vec<String>,
    /// すぐ挽ける（ファイルが ON で、ノードがある）
    pub ready: bool,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SetupStatus {
    pub comfy_reachable: bool,
    pub comfy_version: Option<String>,
    /// ComfyUI のインストール先が設定されている（モデルを入れられる）
    pub has_models_root: bool,
    pub models_root: Option<String>,
    /// models のあるドライブの空き
    pub free_bytes: Option<u64>,
    pub sets: Vec<SetState>,
    /// 拡張ノード ComfyUI-GGUF のフォルダがあるか（入れたが、ComfyUI を再起動していないこともある）
    pub gguf_installed: bool,
    pub gguf: rokuro::CustomNode,
}

fn custom_nodes_dir(models_root: &Path) -> PathBuf {
    models_root.parent().unwrap_or(models_root).join("custom_nodes")
}

/// ポータブル版の python（`<ComfyUI のフォルダ>\..\python_embeded\python.exe`）。
fn embedded_python(models_root: &Path) -> Option<PathBuf> {
    let comfy = models_root.parent()?;
    [comfy.join("python_embeded"), comfy.parent()?.join("python_embeded")]
        .into_iter()
        .map(|d| d.join("python.exe"))
        .find(|p| p.is_file())
}

pub async fn status(app: &AppHandle) -> SetupStatus {
    let settings = app.state::<AppState>().store.lock().unwrap().settings().unwrap_or_default();
    let root = settings.models_root();
    let archive = settings.archive_root();
    let client = ComfyClient::new(&settings.comfy_url, "kiln");
    let stats = client.system_stats().await.ok();
    let mut sets = Vec::new();
    for (key, label, set, tier) in [
        ("standard", "標準・試し（TI2V-5B）", Set::Standard, Some(Tier::Standard)),
        ("high", "高画質（I2V-A14B の GGUF）", Set::High, Some(Tier::High)),
        ("fast", "高速（高画質の段の Lightning の LoRA）", Set::Fast, None),
    ] {
        let files: Vec<FileState> = set
            .files()
            .into_iter()
            .map(|file| {
                let on = root.as_ref().map(|r| r.join(file.folder).join(file.name));
                let off = archive.as_ref().map(|r| r.join(file.folder).join(file.name));
                let (state, path) = match (on, off) {
                    (Some(p), _) if p.is_file() => ("on", Some(p)),
                    (_, Some(p)) if p.is_file() => ("off", Some(p)),
                    _ => ("missing", None),
                };
                FileState { file, state, path: path.map(|p| p.display().to_string()) }
            })
            .collect();
        let need_bytes = files.iter().filter(|f| f.state == "missing").map(|f| f.file.bytes).sum();
        let missing_nodes = match (tier, &stats) {
            (Some(t), Some(_)) => client.missing_nodes(rokuro::required_nodes(t)).await.unwrap_or_default(),
            _ => Vec::new(),
        };
        let ready = stats.is_some() && files.iter().all(|f| f.state == "on") && missing_nodes.is_empty();
        sets.push(SetState { key, label, files, need_bytes, missing_nodes, ready });
    }
    SetupStatus {
        comfy_reachable: stats.is_some(),
        comfy_version: stats.and_then(|s| s.comfyui_version),
        has_models_root: root.is_some(),
        models_root: root.as_ref().map(|r| r.display().to_string()),
        free_bytes: root.as_ref().and_then(|r| archive::free_space(r)),
        gguf_installed: root
            .as_ref()
            .is_some_and(|r| custom_nodes_dir(r).join(rokuro::comfyui_gguf().folder).join("__init__.py").is_file()),
        gguf: rokuro::comfyui_gguf(),
        sets,
    }
}

fn kind_of(folder: &str) -> &'static str {
    match folder {
        "vae" => "VAE",
        "text_encoders" => "TextEncoder",
        "loras" => "LORA",
        _ => "DiffusionModel",
    }
}

/// まとまりのモデルを入れる。ないものはダウンロードし、OFF のものは ON に戻す。返すのはダウンロードのキー。
pub fn install_models(app: &AppHandle, set: Set) -> Result<Vec<String>, String> {
    let settings = app.state::<AppState>().store.lock().unwrap().settings().unwrap_or_default();
    let root = settings
        .models_root()
        .ok_or("設定画面で ComfyUI のインストール先を指定してください（動画のモデルの置き場です）")?;
    let archive_root = settings.archive_root();
    let files = set.files();
    let missing: Vec<&ModelFile> = files
        .iter()
        .filter(|f| {
            !root.join(f.folder).join(f.name).is_file()
                && !archive_root.as_ref().is_some_and(|a| a.join(f.folder).join(f.name).is_file())
        })
        .collect();
    let need: u64 = missing.iter().map(|f| f.bytes).sum();
    if let Some(free) = archive::free_space(&root) {
        // 入れたあとも 2GB は残す
        if need + (2 << 30) > free {
            return Err(format!(
                "空きが足りません（要るのは約 {:.1}GB、空きは {:.1}GB）。モデルの ON / OFF でほかのモデルを退避するか、ドライブを空けてください",
                need as f64 / 1e9,
                free as f64 / 1e9
            ));
        }
    }
    // OFF のものは ON に戻す
    if let Some(a) = &archive_root {
        for f in &files {
            let off = a.join(f.folder).join(f.name);
            if off.is_file() && !root.join(f.folder).join(f.name).is_file() {
                archive::set_active(app.clone(), off.display().to_string(), true)?;
            }
        }
    }
    let mut keys = Vec::new();
    for f in missing {
        let req = materials::HfDownloadRequest {
            repo: f.repo.into(),
            path: f.path.into(),
            kind: kind_of(f.folder).into(),
            base_model: "Wan 2.2".into(),
            sha256: Some(f.sha256.into()),
            license: Some("Apache-2.0".into()),
        };
        match materials::hf_download_to(app.clone(), req, root.join(f.folder).join(f.name)) {
            Ok(k) => keys.push(k),
            // すでにダウンロード中なら、それを待てばよい
            Err(e) if e.contains("ダウンロード中") => {}
            Err(e) => return Err(e),
        }
    }
    Ok(keys)
}

static GGUF_BUSY: AtomicBool = AtomicBool::new(false);

/// 拡張ノードの要るもの（requirements.txt）を、ComfyUI の Python に入れる（pip が PyPI から取る）。
pub fn install_requirements(python: &Path, node: &Path) -> Result<(), String> {
    let req = node.join("requirements.txt");
    let status = tool_install::run_hidden(
        python,
        &["-s", "-m", "pip", "install", "--disable-pip-version-check", "-r", &req.display().to_string()],
        Some(node),
    )
    .map_err(|e| format!("pip を動かせませんでした: {e}"))?;
    if !status.success() {
        return Err(format!(
            "拡張ノードの要るもの（gguf など）を pip で入れられませんでした（終了コード {}）。ネットにつながっているかを確かめて、もう一度試してください",
            status.code().unwrap_or(-1)
        ));
    }
    Ok(())
}

/// 拡張ノード ComfyUI-GGUF を入れる（時間がかかるので、呼ぶ側で裏で動かす）。入れたら ComfyUI の再起動が要る。
pub fn install_gguf_node(app: &AppHandle) -> Result<String, String> {
    let settings = app.state::<AppState>().store.lock().unwrap().settings().unwrap_or_default();
    let root = settings
        .models_root()
        .ok_or("設定画面で ComfyUI のインストール先を指定してください")?;
    let python = embedded_python(&root).ok_or(
        "ComfyUI のポータブル版の python（python_embeded）が見つかりません。MediaShelf が入れた ComfyUI か、ポータブル版で使ってください",
    )?;
    let cancel = AtomicBool::new(false);
    let _claim = tool_install::claim(&GGUF_BUSY, &cancel)?;
    let node = rokuro::comfyui_gguf();
    // 取って照らす（照らす前のものは、展開も実行もしない）
    let mut body = Vec::new();
    tool_install::web_agent()
        .get(&node.archive_url())
        .call()
        .map_err(|e| format!("GitHub から取れませんでした: {e}"))?
        .into_reader()
        .take(50 << 20)
        .read_to_end(&mut body)
        .map_err(|e| format!("GitHub から取れませんでした: {e}"))?;
    let got = format!("{:x}", Sha256::digest(&body));
    if !got.eq_ignore_ascii_case(&node.archive_sha256) {
        return Err(format!(
            "取ったアーカイブが、決めた版と違います（SHA-256 が合いません）。入れずにやめました（{got}）"
        ));
    }
    let work = tool_install::work_dir("comfyui-gguf");
    std::fs::create_dir_all(&work).map_err(tool_install::disk_error)?;
    let zip = work.join(format!("{}.zip", node.commit));
    std::fs::write(&zip, &body).map_err(tool_install::disk_error)?;
    let dest = custom_nodes_dir(&root).join(&node.folder);
    // 前の版があれば、横に退けてから入れる（失敗したら戻す）
    let old = custom_nodes_dir(&root).join(format!("{}.old", node.folder));
    let _ = std::fs::remove_dir_all(&old);
    let had_old = dest.is_dir();
    if had_old {
        std::fs::rename(&dest, &old).map_err(|e| format!("前の版の {} を入れ替えられません。ComfyUI を止めてから、もう一度試してください（{e}）", node.folder))?;
    }
    let put_back = || {
        let _ = std::fs::remove_dir_all(&dest);
        if had_old {
            let _ = std::fs::rename(&old, &dest);
        }
    };
    let prefix = format!("ComfyUI-GGUF-{}", node.commit);
    let extracted = tool_install::extract_zip(
        &zip,
        &dest,
        &|rel: &Path| rel.strip_prefix(&prefix).ok().map(Path::to_path_buf).filter(|p| !p.as_os_str().is_empty()),
        &cancel,
        &mut |_, _| {},
    );
    let _ = std::fs::remove_file(&zip);
    if let Err(e) = extracted {
        put_back();
        return Err(format!("展開できませんでした: {e}"));
    }
    let _ = std::fs::write(dest.join(".kiln-commit"), &node.commit);
    if let Err(e) = install_requirements(&python, &dest) {
        put_back();
        return Err(e);
    }
    if had_old {
        let _ = std::fs::remove_dir_all(&old);
    }
    Ok(format!(
        "{}（{}）を入れました。ComfyUI を再起動すると使えます",
        node.name,
        &node.commit[..7]
    ))
}
