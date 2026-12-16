//! エンジンの土台。状態の置き場・知らせ・裏の仕事と、名前でコマンドを呼ぶ仕組み。
//!
//! もとは Tauri が受け持っていた部分で、使い方（`AppHandle`・`State`・`emit`）はそのままにしてある。

use std::{
    any::{Any, TypeId},
    collections::HashMap,
    future::Future,
    ops::Deref,
    pin::Pin,
    sync::{Arc, Mutex, RwLock},
};

use serde::{Serialize, de::DeserializeOwned};
use serde_json::Value;

pub use engine_macros::command;

type Listener = Box<dyn Fn(&Value) + Send + Sync>;
type Sink = Box<dyn Fn(&str, &Value) + Send + Sync>;

#[derive(Default)]
struct Inner {
    states: RwLock<HashMap<TypeId, &'static (dyn Any + Send + Sync)>>,
    listeners: RwLock<HashMap<String, Vec<Listener>>>,
    sink: Mutex<Option<Sink>>,
}

/// エンジン全体への取っ手（写しても同じもの）。
#[derive(Clone, Default)]
pub struct AppHandle(Arc<Inner>);

/// 置いてある状態への参照。
pub struct State<'a, T: 'static>(&'a T);

impl<T> Deref for State<'_, T> {
    type Target = T;
    fn deref(&self) -> &T {
        self.0
    }
}

impl AppHandle {
    /// 状態を置く。エンジンが終わるまで使うので、解放しない。
    pub fn manage<T: Send + Sync + 'static>(&self, value: T) {
        self.0.states.write().unwrap().insert(TypeId::of::<T>(), Box::leak(Box::new(value)));
    }

    pub fn try_state<T: Send + Sync + 'static>(&self) -> Option<State<'static, T>> {
        let s = *self.0.states.read().unwrap().get(&TypeId::of::<T>())?;
        s.downcast_ref::<T>().map(State)
    }

    pub fn state<T: Send + Sync + 'static>(&self) -> State<'static, T> {
        self.try_state().expect("置いていない状態です")
    }

    /// 知らせを出す（つながっている MediaShelf と、中で聞いているものへ）。
    pub fn emit<P: Serialize>(&self, event: &str, payload: P) -> Result<(), String> {
        let v = serde_json::to_value(payload).map_err(|e| e.to_string())?;
        if let Some(list) = self.0.listeners.read().unwrap().get(event) {
            list.iter().for_each(|f| f(&v));
        }
        if let Some(sink) = self.0.sink.lock().unwrap().as_ref() {
            sink(event, &v);
        }
        Ok(())
    }

    /// 中で知らせを聞く。
    pub fn listen_any(&self, event: &str, f: impl Fn(&Value) + Send + Sync + 'static) {
        self.0.listeners.write().unwrap().entry(event.into()).or_default().push(Box::new(f));
    }

    /// 知らせの送り先を決める（前の送り先は外れる）。
    pub fn set_sink(&self, sink: Option<Sink>) {
        *self.0.sink.lock().unwrap() = sink;
    }
}

/// コマンドの引数（JSON のオブジェクト）。
pub type Args = serde_json::Map<String, Value>;
/// コマンドの答え。
pub type Reply = Pin<Box<dyn Future<Output = Result<Value, String>> + Send>>;

/// 引数を 1 つ読む。ないものは null として読む（`Option` なら None になる）。
pub fn arg<T: DeserializeOwned>(args: &mut Args, key: &str) -> Result<T, String> {
    serde_json::from_value(args.remove(key).unwrap_or(Value::Null)).map_err(|e| format!("引数 {key} が正しくありません: {e}"))
}

pub fn to_value<T: Serialize>(v: T) -> Result<Value, String> {
    serde_json::to_value(v).map_err(|e| e.to_string())
}

/// 裏の仕事（画面のスレッドがない所からも始められるように、エンジンの実行環境を覚えておく）。
pub mod async_runtime {
    use std::{future::Future, sync::OnceLock};
    use tokio::{runtime::Handle, task::JoinHandle};

    static HANDLE: OnceLock<Handle> = OnceLock::new();

    pub fn set(handle: Handle) {
        let _ = HANDLE.set(handle);
    }

    fn handle() -> Handle {
        Handle::try_current().unwrap_or_else(|_| HANDLE.get().expect("実行環境がまだありません").clone())
    }

    pub fn spawn<F>(f: F) -> JoinHandle<F::Output>
    where
        F: Future + Send + 'static,
        F::Output: Send + 'static,
    {
        handle().spawn(f)
    }

    pub fn spawn_blocking<T: Send + 'static>(f: impl FnOnce() -> T + Send + 'static) -> JoinHandle<T> {
        handle().spawn_blocking(f)
    }
}
