//! 実行ファイルを起動し、本物の名前付きパイプでやり取りする（ComfyUI・GPU は使わない）。
#![cfg(windows)]

use std::{
    io::{Read, Write},
    process::{Child, Command, Stdio},
    time::{Duration, Instant},
};

use serde_json::{Value, json};

fn sid() -> String {
    let out = Command::new("whoami").args(["/user", "/fo", "csv", "/nh"]).output().unwrap();
    String::from_utf8_lossy(&out.stdout).split('"').find(|s| s.starts_with("S-1-")).unwrap().to_owned()
}

struct Engine {
    child: Child,
    pipe: std::fs::File,
}

fn start(home: &std::path::Path, name: &str, idle: u64) -> Child {
    let mut child = Command::new(env!("CARGO_BIN_EXE_kiln-engine"))
        .arg("serve")
        .env("KSANHUB_HOME", home)
        .env("MEDIASHELF_CREATE_DIR", home.join("MediaShelf").join("create"))
        .env("APPDATA", home.join("appdata"))
        .stdin(Stdio::piped())
        .spawn()
        .unwrap();
    let line = json!({ "pipe": name, "token": "test-token", "sid": sid(), "idleSecs": idle }).to_string() + "\n";
    child.stdin.as_mut().unwrap().write_all(line.as_bytes()).unwrap();
    child
}

fn open(name: &str) -> std::fs::File {
    let until = Instant::now() + Duration::from_secs(20);
    loop {
        match std::fs::OpenOptions::new().read(true).write(true).open(format!(r"\\.\pipe\{name}")) {
            Ok(f) => return f,
            Err(e) if Instant::now() > until => panic!("つながりません: {e}"),
            Err(_) => std::thread::sleep(Duration::from_millis(50)),
        }
    }
}

fn send(f: &mut std::fs::File, v: &Value) {
    let b = v.to_string().into_bytes();
    let mut m = (b.len() as u32).to_le_bytes().to_vec();
    m.extend(b);
    f.write_all(&m).unwrap();
}

fn recv(f: &mut std::fs::File) -> std::io::Result<Value> {
    let mut n = [0; 4];
    f.read_exact(&mut n)?;
    let mut b = vec![0; u32::from_le_bytes(n) as usize];
    f.read_exact(&mut b)?;
    Ok(serde_json::from_slice(&b).unwrap())
}

impl Engine {
    fn call(&mut self, id: u64, cmd: &str, args: Value) -> Result<Value, String> {
        send(&mut self.pipe, &json!({ "id": id, "cmd": cmd, "args": args }));
        loop {
            let v = recv(&mut self.pipe).unwrap();
            if v["id"] == id {
                return match v.get("err") {
                    Some(e) => Err(e.as_str().unwrap().to_owned()),
                    None => Ok(v["ok"].clone()),
                };
            }
        }
    }
}

fn exits(child: &mut Child, secs: u64) -> bool {
    let until = Instant::now() + Duration::from_secs(secs);
    while Instant::now() < until {
        if child.try_wait().unwrap().is_some() {
            return true;
        }
        std::thread::sleep(Duration::from_millis(100));
    }
    let _ = child.kill();
    false
}

#[test]
fn talks_over_a_real_pipe_and_ends_with_its_parent() {
    let home = tempfile::tempdir().unwrap();
    let name = format!("mediashelf-engine-test-{}", std::process::id());
    let mut child = start(home.path(), &name, 0);

    // 合言葉が違えば、何も答えずに切る
    let mut bad = open(&name);
    send(&mut bad, &json!({ "token": "wrong", "protocol": 1 }));
    assert!(recv(&mut bad).is_err());
    drop(bad);

    let mut pipe = open(&name);
    send(&mut pipe, &json!({ "token": "test-token", "protocol": 1 }));
    let hello = recv(&mut pipe).unwrap();
    assert_eq!(hello["hello"]["protocol"], 1);
    assert_eq!(hello["hello"]["schema"], 16);

    let mut e = Engine { child, pipe };
    assert_eq!(e.call(1, "engine_status", json!({})).unwrap()["busy"], false);
    assert_eq!(e.call(2, "recommended_size", json!({ "baseModel": "sdxl", "orientation": "square" })).unwrap(), json!([1024, 1024]));
    assert!(e.call(3, "no_such_command", json!({})).unwrap_err().contains("no_such_command"));
    assert!(e.call(4, "recommended_size", json!({ "baseModel": "?" })).unwrap_err().contains("baseModel"));

    // 一時停止は、エンジンを起動し直しても残る
    e.call(5, "set_queue_paused", json!({ "paused": true })).unwrap();
    // 同じデータで 2 つ目は動かない
    let mut second = start(home.path(), &(name.clone() + "-2"), 0);
    assert!(exits(&mut second, 10) && !second.wait().unwrap().success());

    // 親がいなくなる（標準入力が閉じる）と終わる
    drop(e.child.stdin.take());
    assert!(exits(&mut e.child, 10));
    child = start(home.path(), &name, 0);
    let mut pipe = open(&name);
    send(&mut pipe, &json!({ "token": "test-token", "protocol": 1 }));
    recv(&mut pipe).unwrap();
    let mut e = Engine { child, pipe };
    assert_eq!(e.call(1, "list_queue", json!({})).unwrap()["paused"], true);
    e.call(2, "engine_stop", json!({})).unwrap();
    assert!(exits(&mut e.child, 10));
}

#[test]
fn ends_by_itself_when_idle() {
    let home = tempfile::tempdir().unwrap();
    let name = format!("mediashelf-engine-idle-{}", std::process::id());
    let mut child = start(home.path(), &name, 1);
    let mut pipe = open(&name);
    send(&mut pipe, &json!({ "token": "test-token", "protocol": 1 }));
    recv(&mut pipe).unwrap();
    assert_eq!(recv(&mut pipe).unwrap()["data"]["reason"], "idle");
    assert!(exits(&mut child, 10));
}
