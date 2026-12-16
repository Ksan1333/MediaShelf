//! Civitai のアカウントで「保存」したもの（コレクション: モデル・投稿・画像）を読む。
//! サイトの画面の右の欄の「保存したもの」が使う。
//!
//! - 読むのは、設定画面で登録した API トークンの持ち主のアカウント（公開の API にはないので、
//!   サイトが使う内部の API をトークンで呼ぶ。トークンに Collections の読み取りの権限が要る）
//! - 画像・投稿は作例に保存し（refs）、モデルはダウンロードして配置する（materials）。ここでは一覧だけを作る

use kiln_core::{
    civitai::{CivitaiAccount, CivitaiClient, CivitaiCollection, CivitaiModel, CollectionItems},
    civitai_page, models,
};
use serde::Serialize;
use tauri::{AppHandle, Emitter};

use crate::{civitai_import, materials};

/// コレクション 1 つと、その中身。
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SavedCollection {
    #[serde(flatten)]
    pub info: CivitaiCollection,
    /// 自分のコレクション（false ならフォローしているほかの人のもの）
    pub own: bool,
    #[serde(flatten)]
    pub items: CollectionItems,
    /// 中身を読めなかったときの理由
    pub error: Option<String>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SavedOverview {
    pub account: CivitaiAccount,
    pub collections: Vec<SavedCollection>,
}

/// 読んでいる途中の知らせ（`civitai-saved-scan`）。
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
struct ScanProgress {
    done: usize,
    total: usize,
    name: String,
}

/// 保存したモデル 1 つ（ダウンロードの前に、大きさと手持ちかを見せる）。
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SavedModel {
    pub model: CivitaiModel,
    /// ダウンロードする版（いちばん新しい版）
    pub version_id: u64,
    /// 本体のファイルの大きさ（KB）
    pub size_kb: f64,
    /// この版が手持ちにあるか: "on"（ComfyUI にある）/ "off"（退避中）
    pub local: Option<&'static str>,
    /// ほかの版が手持ちにある
    pub other_version_local: bool,
    /// Kiln が配置できる種類か（Checkpoint・LoRA など）
    pub placeable: bool,
    /// safetensors 以外（既定ではダウンロードしない）
    pub unsafe_format: bool,
}

fn client(app: &AppHandle) -> CivitaiClient {
    CivitaiClient::new(materials::settings(app).civitai_base, materials::token())
}

/// アカウントのコレクションと、それぞれの中身。
pub async fn overview(app: &AppHandle) -> Result<SavedOverview, String> {
    let client = client(app);
    let account = client.me().await.map_err(|e| e.to_string())?;
    let list = client.my_collections().await.map_err(|e| e.to_string())?;
    let total = list.len();
    let mut collections = Vec::with_capacity(total);
    for (i, info) in list.into_iter().enumerate() {
        let _ = app.emit(
            "civitai-saved-scan",
            ScanProgress {
                done: i,
                total,
                name: info.name.clone(),
            },
        );
        let (items, error) = match client.collection_items(info.id).await {
            Ok(items) => (items, None),
            Err(e) => (CollectionItems::default(), Some(e.to_string())),
        };
        collections.push(SavedCollection {
            own: info.user_id == account.id,
            info,
            items,
            error,
        });
    }
    // 自分のものを先に（並びは Civitai の順のまま）
    collections.sort_by_key(|c| !c.own);
    Ok(SavedOverview {
        account,
        collections,
    })
}

/// モデルをまとめて読み、ダウンロードする版・大きさ・手持ちかを添える。
pub async fn models(app: &AppHandle, ids: Vec<u64>) -> Result<Vec<SavedModel>, String> {
    let list = client(app)
        .models_by_ids(&ids)
        .await
        .map_err(|e| e.to_string())?;
    let locals = civitai_import::locals(app).await;
    Ok(list
        .into_iter()
        .filter_map(|model| {
            let kind = civitai_page::normalize_kind(&model.kind);
            let v = model.versions.first()?.clone();
            let file = v.main_file().cloned();
            let local = locals.state_of(&kind, &v);
            let other_version_local = local.is_none()
                && model
                    .versions
                    .iter()
                    .skip(1)
                    .any(|x| locals.state_of(&kind, x).is_some());
            Some(SavedModel {
                version_id: v.id,
                size_kb: file.as_ref().map(|f| f.size_kb).unwrap_or(0.0),
                local,
                other_version_local,
                placeable: models::folder_for(&model.kind).is_some(),
                unsafe_format: file.as_ref().is_some_and(|f| !f.is_safe()),
                model,
            })
        })
        .collect())
}
