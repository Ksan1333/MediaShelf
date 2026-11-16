//! Kiln で保存したものを、Civitai のアカウントにも反映する（画像に 👍 を付ける）。
//!
//! Civitai の 👍 は付け外しの切り替え（`reaction.toggle`）しかないので、付いているものに使うと外れてしまう。
//! 先に自分の 👍 を確かめ、付いていないものにだけ使う。確かめた直後に付けられた（読み取りの遅れも含む）ために
//! 外してしまったときは、付け直す。
//!
//! Civitai には 👍 の回数の制限（1 分に 60・10 分に 300・1 時間に 1000 など）があるので、1 回ごとに
//! 呼び出し側の `pace` で間をあける。制限に当たったら `retry_after` だけ待って 1 度だけやり直す。

use std::{future::Future, time::Duration};

use crate::civitai::{CivitaiClient, CivitaiError, Toggled};

/// 👍 を付けた結果。
#[derive(Debug, Clone, Default, PartialEq)]
pub struct LikeReport {
    /// 新しく付けた
    pub liked: usize,
    /// もう付いていた（そのままにした）
    pub already: usize,
    /// 付けられなかった
    pub failed: usize,
    /// 付けられなかった最初の理由
    pub error: Option<String>,
}

/// 続けても同じ結果になる（キー・権限・制限・接続の問題）なら true。
fn stops_the_rest(e: &CivitaiError) -> bool {
    matches!(
        e,
        CivitaiError::MissingScope(_)
            | CivitaiError::TokenRejected
            | CivitaiError::NeedAccountToken
            | CivitaiError::RateLimited
            | CivitaiError::Unreachable(_)
    )
}

/// 画像に 👍 を付ける。もう付いているものはそのまま。同じ id は 1 度だけ。
pub async fn like_images<P, F>(
    client: &CivitaiClient,
    ids: &[u64],
    pace: P,
    retry_after: Duration,
) -> LikeReport
where
    P: Fn() -> F,
    F: Future<Output = ()>,
{
    let mut ids: Vec<u64> = ids.to_vec();
    ids.sort_unstable();
    ids.dedup();
    let mut r = LikeReport::default();
    if ids.is_empty() {
        return r;
    }
    let liked = match client.my_liked_images(&ids).await {
        Ok(v) => v,
        Err(e) => {
            // 確かめられないまま切り替えると、付いているものを外してしまう
            r.failed = ids.len();
            r.error = Some(e.to_string());
            return r;
        }
    };
    let todo: Vec<u64> = ids.iter().copied().filter(|id| !liked.contains(id)).collect();
    r.already = ids.len() - todo.len();

    for (i, id) in todo.iter().copied().enumerate() {
        pace().await;
        let mut got = client.toggle_like(id).await;
        if matches!(got, Err(CivitaiError::RateLimited)) {
            tokio::time::sleep(retry_after).await;
            pace().await;
            got = client.toggle_like(id).await;
        }
        match got {
            Ok(Toggled::Created) => r.liked += 1,
            // 付いていた（確かめたあとに付いた・読み取りの遅れ）。外れたので付け直す
            Ok(Toggled::Removed) => {
                pace().await;
                match client.toggle_like(id).await {
                    Ok(Toggled::Created) => r.already += 1,
                    other => {
                        r.failed += 1;
                        let why = match other {
                            Err(e) => e.to_string(),
                            Ok(_) => "Civitai が受け付けませんでした".into(),
                        };
                        r.error.get_or_insert(format!(
                            "画像 #{id} は 👍 が付いていたため外れ、付け直せませんでした（{why}）。Civitai で付け直してください"
                        ));
                    }
                }
            }
            Ok(Toggled::Nothing) => {
                r.failed += 1;
                r.error
                    .get_or_insert(format!("画像 #{id} の 👍 は、Civitai が受け付けませんでした"));
            }
            Err(e) if stops_the_rest(&e) => {
                r.failed += todo.len() - i;
                r.error.get_or_insert(e.to_string());
                break;
            }
            Err(e) => {
                r.failed += 1;
                r.error.get_or_insert(format!("画像 #{id}: {e}"));
            }
        }
    }
    r
}
