//! VRAM の持ち主。ローカル LLM と ComfyUI を同時に載せず、順番に切り替える。
//!
//! 生成の 1 枚・動画の 1 本・LLM への 1 回ごとに順番を取り、終わったら次へ渡す（先に待ったものから）。
//! 持ち主が替わるときは、前の持ち主を降ろしてから次を載せる。LLM や ComfyUI が別の PC にあるなら何もしない。

use std::sync::{
    LazyLock,
    atomic::{AtomicU8, Ordering},
};

use kiln_core::{comfy::ComfyClient, settings::Settings};
use tokio::sync::{Mutex, MutexGuard};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u8)]
pub enum Owner {
    None = 0,
    Llm = 1,
    Image = 2,
    Video = 3,
}

static LAST: LazyLock<Mutex<Owner>> = LazyLock::new(|| Mutex::new(Owner::None));
/// いま順番を持っているもの（画面用）
static NOW: AtomicU8 = AtomicU8::new(0);

/// 順番。手放すと次の人に回る。
pub struct Turn(#[allow(dead_code)] MutexGuard<'static, Owner>);

impl Drop for Turn {
    fn drop(&mut self) {
        NOW.store(0, Ordering::SeqCst);
    }
}

/// いまの持ち主の名前（"none"・"llm"・"image"・"video"）。
pub fn now() -> &'static str {
    ["none", "llm", "image", "video"][NOW.load(Ordering::SeqCst).min(3) as usize]
}

pub(crate) fn is_local(url: &str) -> bool {
    let Some(host) = reqwest::Url::parse(url).ok().and_then(|u| u.host_str().map(str::to_owned)) else {
        return false;
    };
    host.eq_ignore_ascii_case("localhost") || host.trim_matches(['[', ']']).parse::<std::net::IpAddr>().is_ok_and(|ip| ip.is_loopback() || ip.is_unspecified())
}

/// LLM を使う順番を取る。ComfyUI がモデルを載せたままなら降ろしてもらい、Ollama が動いていなければ起動する。
pub async fn llm(settings: &Settings) -> Turn {
    let mut last = LAST.lock().await;
    if matches!(*last, Owner::Image | Owner::Video) && is_local(&settings.llm.base_url) && is_local(&settings.comfy_url) {
        let _ = ComfyClient::new(&settings.comfy_url, "kiln").free_models().await;
        tokio::time::sleep(std::time::Duration::from_secs(1)).await;
    }
    #[cfg(not(test))]
    if !settings.llm.model.trim().is_empty() || !settings.vision_model.trim().is_empty() {
        crate::ollama_proc::ensure(&settings.llm).await;
    }
    *last = Owner::Llm;
    NOW.store(Owner::Llm as u8, Ordering::SeqCst);
    Turn(last)
}

/// ComfyUI で生成する順番を取る。LLM が載ったままなら降ろす。
pub async fn comfy(settings: &Settings, owner: Owner) -> Turn {
    let mut last = LAST.lock().await;
    if *last == Owner::Llm {
        crate::runner::unload_kiln_llm(settings).await;
    }
    *last = owner;
    NOW.store(owner as u8, Ordering::SeqCst);
    Turn(last)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn only_one_owner_at_a_time() {
        // 接続先がない設定にして、降ろす依頼を出さない
        let s = Settings { comfy_url: "http://example.invalid".into(), ..Default::default() };
        let a = comfy(&s, Owner::Image).await;
        assert_eq!(now(), "image");
        let s2 = s.clone();
        let waiting = tokio::spawn(async move {
            let _t = llm(&s2).await;
            now()
        });
        tokio::time::sleep(std::time::Duration::from_millis(50)).await;
        assert!(!waiting.is_finished(), "生成の 1 枚が終わるまで待つ");
        drop(a);
        assert_eq!(waiting.await.unwrap(), "llm");
        assert_eq!(now(), "none");
    }

    #[test]
    fn tells_local_addresses() {
        assert!(is_local("http://127.0.0.1:8188") && is_local("http://localhost:11434") && is_local("http://[::1]:1"));
        assert!(!is_local("http://192.0.2.1:8188") && !is_local(""));
    }
}
