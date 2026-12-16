//! Kiln の中核ロジック。
//!
//! UI（Tauri）に依存しない処理をここに集め、単体でテストできるようにしている。
//!
//! - [`workflow`]: ComfyUI の API 形式ワークフローの読み込み、スロット検出、値の差し込み
//! - [`comfy`]: ComfyUI サーバーとの通信（投入、履歴、画像取得、中断）
//! - [`comfy_ws`]: ComfyUI の WebSocket で生成の進み具合（ステップ）を受け取る
//! - [`metadata`]: PNG に埋め込まれた生成情報の読み取り
//! - [`prompt`]: ベースモデル別の品質タグとネガティブプロンプトの補完
//! - [`gate`]: 品質ゲート（焼き上がり / ひび割れ / 素焼き の判定）
//! - [`run`]: 目標枚数モードの進行管理
//! - [`thermal`]: 温度による一時停止・再開の判断
//! - [`vram`]: GPU のメモリが足りるまで焼き始めない判断
//! - [`template`]: テンプレート変数とワイルドカードの展開
//! - [`llm`]: ローカル LLM による本文づくり
//! - [`settings`]: アプリの設定
//! - [`store`]: 保存（SQLite）

pub mod autoset;
pub mod backup;
pub mod check;
pub mod clip_gate;
pub mod clips;
pub mod compat;
pub mod civitai;
pub mod civitai_page;
pub mod civitai_sync;
pub mod comfy;
pub mod comfy_ws;
pub mod crack;
pub mod disk;
pub mod download;
pub mod explore;
pub mod export;
pub mod gate;
pub mod genre;
pub mod huggingface;
pub mod insight;
pub mod launch;
pub mod llm;
pub mod lora_meta;
pub mod metadata;
pub mod models;
pub mod parts;
pub mod prompt;
pub mod rokuro;
pub mod run;
pub mod settings;
pub mod similar;
pub mod store;
pub mod template;
pub mod thermal;
pub mod thumbnail;
pub mod trend;
pub mod vram;
pub mod workflow;
pub mod xy;
