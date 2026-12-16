//! 動作の確認（自己診断）。Kiln が使うものがそろっているかを一度に確かめ、直し方を添えて返す。
//!
//! 実機で初めて動かすときに、どこで止まっているかを切り分けるためのもの。
//! 外部への問い合わせは時間を区切り、どれかが遅くても全体が止まらないようにする。

use std::{future::Future, time::Duration};

use kiln_core::{comfy::ComfyClient, llm, settings::Settings};
use serde::Serialize;
use crate::host::AppHandle;

use crate::AppState;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Level {
    /// 問題なし
    Ok,
    /// 使えるが、一部の機能が使えない（任意の機能など）
    Warn,
    /// 焼成に必要なものが欠けている
    Ng,
    /// 前の確認が通らないため、確かめていない
    Skip,
}

#[derive(Debug, Clone, Serialize)]
pub struct Check {
    pub label: &'static str,
    pub level: Level,
    pub detail: String,
    /// 直し方（問題がなければ空）
    pub fix: String,
}

fn check(
    label: &'static str,
    level: Level,
    detail: impl Into<String>,
    fix: impl Into<String>,
) -> Check {
    Check {
        label,
        level,
        detail: detail.into(),
        fix: fix.into(),
    }
}

/// 時間を区切って待つ。間に合わなければ Err。
async fn within<T>(secs: u64, f: impl Future<Output = T>) -> Result<T, String> {
    tokio::time::timeout(Duration::from_secs(secs), f)
        .await
        .map_err(|_| format!("{secs} 秒待っても応答がありません"))
}

pub async fn run(app: &AppHandle) -> Vec<Check> {
    let state = app.state::<AppState>();
    let settings: Settings = state.store.lock().unwrap().settings().unwrap_or_default();
    let mut out = Vec::new();

    // 保存先
    let probe = state.images_dir().join(".kiln-write-test");
    out.push(
        match std::fs::write(&probe, b"ok").and_then(|_| std::fs::remove_file(&probe)) {
            Ok(()) => check(
                "画像の保存先",
                Level::Ok,
                state.images_dir().display().to_string(),
                "",
            ),
            Err(e) => check(
                "画像の保存先",
                Level::Ng,
                format!("{} に書き込めません: {e}", state.images_dir().display()),
                "ウイルス対策ソフトや、フォルダのアクセス許可を確認してください",
            ),
        },
    );

    // GPU
    let gpu = state.gpu.lock().unwrap().read();
    out.push(match gpu {
        Some(g) => check(
            "GPU の温度",
            Level::Ok,
            format!("{}・{:.0}°C・VRAM {:.1} / {:.1} GB", g.name, g.temp_c, g.vram_used as f64 / 1e9, g.vram_total as f64 / 1e9),
            "",
        ),
        None => check(
            "GPU の温度",
            Level::Warn,
            "NVIDIA GPU の温度を読めません",
            "NVIDIA のドライバーを入れ直してください。読めないあいだは温度による自動停止の代わりに、設定の「温度を読めないときの休憩」で時間ごとに休みます",
        ),
    });

    // ComfyUI のインストール先
    match settings.models_root() {
        Some(root) if root.is_dir() => out.push(check("ComfyUI のインストール先", Level::Ok, root.display().to_string(), "")),
        Some(root) => out.push(check(
            "ComfyUI のインストール先",
            Level::Warn,
            format!("{} がありません", root.display()),
            "設定画面の「インストール先」に、models フォルダを含む ComfyUI のフォルダを入れてください（モデルのダウンロードと起動に使います）",
        )),
        None => out.push(check(
            "ComfyUI のインストール先",
            Level::Warn,
            "設定されていません",
            "設定画面の「インストール先」に入れると、MediaShelf から ComfyUI を起動したり、モデルを配置したりできます",
        )),
    }

    // ComfyUI の接続
    let client = ComfyClient::new(&settings.comfy_url, "kiln");
    let stats = within(8, client.system_stats())
        .await
        .and_then(|r| r.map_err(|e| e.to_string()));
    let connected = stats.is_ok();
    out.push(match &stats {
        Ok(s) => check(
            "ComfyUI に接続",
            Level::Ok,
            format!(
                "{}（バージョン {}）",
                s.devices.first().map(|d| d.name.as_str()).unwrap_or("デバイス不明"),
                s.comfyui_version.as_deref().unwrap_or("不明")
            ),
            "",
        ),
        Err(e) => check(
            "ComfyUI に接続",
            Level::Ng,
            format!("{}: {e}", settings.comfy_url),
            "ComfyUI を起動してください（設定画面の「ComfyUI の起動」からも起動できます）。ComfyUI Desktop（アプリ版）は 127.0.0.1:8000 で動くので、接続先をそちらに直してください",
        ),
    });

    if connected {
        let (ckpts, samplers, tagger, upscalers) = tokio::join!(
            within(8, client.list_checkpoints()),
            within(8, client.sampler_options()),
            within(8, client.tagger_models()),
            within(8, client.list_upscale_models()),
        );
        out.push(match ckpts.and_then(|r| r.map_err(|e| e.to_string())) {
            Ok(list) if !list.is_empty() => check(
                "チェックポイント",
                Level::Ok,
                format!("{} 個（例: {}）", list.len(), list[0]),
                "",
            ),
            Ok(_) => check(
                "チェックポイント",
                Level::Ng,
                "ComfyUI にモデルが1つもありません",
                "models/checkpoints にモデルを置くか、モデルの画面で Civitai から入れてください",
            ),
            Err(e) => check(
                "チェックポイント",
                Level::Ng,
                e,
                "ComfyUI の画面でエラーが出ていないか確認してください",
            ),
        });
        out.push(match samplers.and_then(|r| r.map_err(|e| e.to_string())) {
            Ok((s, _)) if !s.is_empty() => check(
                "KSampler ノード",
                Level::Ok,
                format!("サンプラー {} 種類", s.len()),
                "",
            ),
            Ok(_) | Err(_) => check(
                "KSampler ノード",
                Level::Ng,
                "KSampler の情報を読めません",
                "ComfyUI を最新に更新してください",
            ),
        });
        out.push(match tagger.and_then(|r| r.map_err(|e| e.to_string())) {
            Ok(m) if !m.is_empty() => {
                let pick = settings.tagger.pick_model(&m).unwrap_or_else(|| m[0].clone());
                check("タグ判定（WD14 Tagger）", Level::Ok, format!("使うモデル: {pick}"), "")
            }
            _ => check(
                "タグ判定（WD14 Tagger）",
                Level::Warn,
                "ComfyUI-WD14-Tagger が見つかりません",
                "ComfyUI Manager で「ComfyUI-WD14-Tagger」を入れると、指示不足と破綻のタグ判定が使えます",
            ),
        });
        out.push(match upscalers.and_then(|r| r.map_err(|e| e.to_string())) {
            Ok(m) if !m.is_empty() => check("アップスケールモデル", Level::Ok, format!("{} 個", m.len()), ""),
            _ => check(
                "アップスケールモデル",
                Level::Warn,
                "models/upscale_models にモデルがありません",
                "アップスケールを使うなら、4x-UltraSharp などを models/upscale_models に置いてください",
            ),
        });
    } else {
        for label in [
            "チェックポイント",
            "KSampler ノード",
            "タグ判定（WD14 Tagger）",
            "アップスケールモデル",
        ] {
            out.push(check(
                label,
                Level::Skip,
                "ComfyUI に接続できないため確かめていません",
                "",
            ));
        }
    }

    // ローカル LLM（任意）
    let models = within(6, llm::list_models(&settings.llm))
        .await
        .and_then(|r| r.map_err(|e| e.to_string()));
    out.push(match &models {
        Ok(list) if settings.llm.model.trim().is_empty() => check(
            "ローカル LLM",
            Level::Warn,
            format!("接続できます（モデル {} 個）が、使うモデルが選ばれていません", list.len()),
            "設定画面の「ローカル LLM」でモデルを選んでください",
        ),
        Ok(list) if !list.iter().any(|m| m == &settings.llm.model) => check(
            "ローカル LLM",
            Level::Warn,
            format!("選んだモデル「{}」が見つかりません", settings.llm.model),
            "ollama pull でモデルを入れるか、一覧から選び直してください",
        ),
        Ok(_) => check("ローカル LLM", Level::Ok, format!("{}（{}）", settings.llm.model, settings.llm.base_url), ""),
        Err(e) => check(
            "ローカル LLM",
            Level::Warn,
            format!("{} に接続できません: {e}", settings.llm.base_url),
            "本文づくりと改善案を使うなら、Ollama か LM Studio を起動してください（なくても生成はできます）",
        ),
    });
    if !settings.vision_model.trim().is_empty() {
        let found = models
            .as_ref()
            .map(|l| l.iter().any(|m| m == &settings.vision_model))
            .unwrap_or(false);
        out.push(if found {
            check(
                "画像レビュー用の LLM",
                Level::Ok,
                settings.vision_model.clone(),
                "",
            )
        } else {
            check(
                "画像レビュー用の LLM",
                Level::Warn,
                format!("「{}」が見つかりません", settings.vision_model),
                "画像を読めるモデル（qwen2.5vl など）を入れて、設定画面で選び直してください",
            )
        });
    }

    // ろくろ（任意。動画のモデルと拡張ノード）
    out.extend(rokuro_checks(&crate::rokuro_setup::status(app).await));

    // Civitai（任意）
    out.push(if crate::materials::token().is_some() {
        check("Civitai の API トークン", Level::Ok, "保存されています", "")
    } else {
        check(
            "Civitai の API トークン",
            Level::Warn,
            "保存されていません",
            "一部のモデルのダウンロードに必要です。Civitai（civitai.red）のアカウント設定で発行し、設定画面で保存してください",
        )
    });

    out
}

/// ろくろの段ごとの確かめ（標準は入れていなくても注意だけ。高画質は、入れかけのときだけ出す）。
fn rokuro_checks(st: &crate::rokuro_setup::SetupStatus) -> Vec<Check> {
    let mut out = Vec::new();
    for set in &st.sets {
        let any = set.files.iter().any(|f| f.state != "missing");
        let label = match set.key {
            "standard" => "img2vidの標準の段",
            "high" => "img2vid の高画質の段",
            _ => "img2vid の高速",
        };
        if set.key != "standard" && !any && !(set.key == "high" && st.gguf_installed) {
            continue;
        }
        if set.ready {
            out.push(check(label, Level::Ok, "モデルとノードがそろっています", ""));
            continue;
        }
        let mut what = Vec::new();
        let missing: Vec<&str> = set.files.iter().filter(|f| f.state == "missing").map(|f| f.file.name).collect();
        let off: Vec<&str> = set.files.iter().filter(|f| f.state == "off").map(|f| f.file.name).collect();
        if !missing.is_empty() {
            what.push(format!("ないモデル: {}", missing.join("・")));
        }
        if !off.is_empty() {
            what.push(format!("OFF（退避中）: {}", off.join("・")));
        }
        if !set.missing_nodes.is_empty() {
            what.push(format!("ComfyUI にないノード: {}", set.missing_nodes.join("・")));
        }
        if !st.comfy_reachable {
            what.push("ComfyUI に接続できないため、ノードは確かめていません".into());
        }
        let fix = if set.missing_nodes.iter().any(|n| n == "UnetLoaderGGUF") && st.gguf_installed {
            "拡張ノード ComfyUI-GGUF は入っています。ComfyUI を再起動してください".to_string()
        } else if set.key == "standard" && !any {
            "動画を作るときは、生成の画面の img2vid のタブの「動画の準備をする」で入れてください（約 18GB）".to_string()
        } else {
            "生成の画面の img2vid のタブの「動画の準備をする」で入れる（OFF のものは ON に戻す）か、ComfyUI を新しくしてください".to_string()
        };
        out.push(check(label, Level::Warn, what.join("。"), fix));
    }
    out
}
