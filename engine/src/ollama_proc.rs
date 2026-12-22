//! Ollama が動いていなければ、窓を出さずに起動する（入れてあるものを使う）。生成エンジンが終わるときに、起動したものだけ止める。
//! LM Studio などや、別の PC の Ollama には何もしない。

use std::{
    process::{Child, Command, Stdio},
    sync::Mutex,
    time::{Duration, Instant},
};

use kiln_core::llm::{LlmConfig, LlmProvider};

static CHILD: Mutex<Option<Child>> = Mutex::new(None);

/// モデルが眠っている外付けの HDD にあると、起動だけで 30 秒を超えることがある
const START: Duration = Duration::from_secs(90);

/// つなぐ先（`127.0.0.1:11434`）。この PC の Ollama でなければ None
fn local_host(cfg: &LlmConfig) -> Option<String> {
    if cfg.provider != LlmProvider::Ollama || !crate::vram::is_local(&cfg.base_url) {
        return None;
    }
    let url = reqwest::Url::parse(&cfg.base_url).ok()?;
    Some(format!("{}:{}", url.host_str()?, url.port_or_known_default()?))
}

async fn answers(host: &str) -> bool {
    let Ok(client) = reqwest::Client::builder().no_proxy().timeout(Duration::from_secs(3)).build() else {
        return false;
    };
    client.get(format!("http://{host}/api/version")).send().await.is_ok_and(|r| r.status().is_success())
}

/// 使える状態にする。起動できなくても、理由は続く LLM への頼みが返すので、ここでは止めない。
pub async fn ensure(cfg: &LlmConfig) {
    let Some(host) = local_host(cfg) else { return };
    if answers(&host).await {
        return;
    }
    let Some(exe) = crate::tool_install::ollama_exe() else { return };
    let mut cmd = Command::new(exe);
    cmd.arg("serve").env("OLLAMA_HOST", &host).stdin(Stdio::null()).stdout(Stdio::null()).stderr(Stdio::null());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        cmd.creation_flags(0x0800_0000); // CREATE_NO_WINDOW
    }
    stop(); // 前に起動して、返事をしなくなったもの
    let Ok(child) = cmd.spawn() else { return };
    *CHILD.lock().unwrap() = Some(child);
    let until = Instant::now() + START;
    while Instant::now() < until && !answers(&host).await {
        let ended = CHILD.lock().unwrap().as_mut().is_none_or(|c| !matches!(c.try_wait(), Ok(None)));
        if ended {
            return;
        }
        tokio::time::sleep(Duration::from_millis(400)).await;
    }
}

/// ここで起動した Ollama を、モデルを動かしている子ごと止める。
pub fn stop() {
    let Some(mut child) = CHILD.lock().unwrap().take() else { return };
    if !matches!(child.try_wait(), Ok(None)) {
        return; // もう終わっている（番号は、ほかのものに使われているかもしれない）
    }
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        let _ = Command::new("taskkill").args(["/PID", &child.id().to_string(), "/T", "/F"]).creation_flags(0x0800_0000).status();
    }
    let _ = child.kill();
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn starts_only_ollama_on_this_pc() {
        let of = |provider, url: &str| local_host(&LlmConfig { provider, base_url: url.into(), ..Default::default() });
        assert_eq!(of(LlmProvider::Ollama, "http://127.0.0.1:11434/").as_deref(), Some("127.0.0.1:11434"));
        assert_eq!(of(LlmProvider::Ollama, "http://localhost:8080").as_deref(), Some("localhost:8080"));
        assert_eq!(of(LlmProvider::Ollama, "http://192.0.2.1:11434"), None);
        assert_eq!(of(LlmProvider::OpenAiCompatible, "http://127.0.0.1:1234"), None);
    }
}
