import { useEffect, useState } from "react";
import { KilnIcon } from "./components/kiln";
import { FireScreen } from "./screens/FireScreen";
import { HeatScreen } from "./screens/HeatScreen";
import { KilnOutScreen } from "./screens/KilnOutScreen";
import { LibraryScreen } from "./screens/LibraryScreen";
import { MaterialsScreen } from "./screens/MaterialsScreen";
import { SettingsScreen } from "./screens/SettingsScreen";
import { TryOutScreen } from "./screens/TryOutScreen";
import { api, applyTheme, DEFAULT_SETTINGS, inTauri, onEvent, type DownloadUpdate, type FirePreset, type GpuReading, type ProcStatus, type Settings, type XyBase } from "./lib/api";

type ScreenId = "fire" | "tryout" | "recipes" | "kilnout" | "materials" | "heat" | "settings";

const SCREENS: { id: ScreenId; label: string; note: string; phase: string }[] = [
  { id: "fire", label: "焼成", note: "", phase: "" },
  { id: "tryout", label: "試し焼き", note: "", phase: "" },
  { id: "recipes", label: "レシピ帳", note: "", phase: "" },
  { id: "kilnout", label: "窯出し", note: "", phase: "" },
  { id: "materials", label: "素材", note: "", phase: "" },
  { id: "heat", label: "窯の温度", note: "", phase: "" },
  { id: "settings", label: "設定", note: "", phase: "" },
];

const HEAT_COLORS = ["#7C2D12", "#B4501C", "#F08A4B", "#FBBF24", "#FDE68A"];

export default function App() {
  const [screen, setScreen] = useState<ScreenId>("fire");
  const [settings, setSettings] = useState<Settings>(DEFAULT_SETTINGS);
  const [connection, setConnection] = useState<"checking" | "ok" | "ng" | "browser">("checking");
  const [gpu, setGpu] = useState<GpuReading | null>(null);
  const [incoming, setIncoming] = useState<{ preset: FirePreset; nonce: number } | null>(null);
  const sendToFire = (preset: FirePreset) => {
    setIncoming({ preset, nonce: Date.now() });
    setScreen("fire");
  };
  const [crash, setCrash] = useState<string | null>(null);
  const [starting, setStarting] = useState(false);
  const [procState, setProcState] = useState<ProcStatus["state"]>("stopped");
  // Kiln から起動した ComfyUI が落ちたら知らせる
  useEffect(
    () =>
      onEvent<ProcStatus>("comfy-process", (p) => {
        setProcState(p.state);
        if (p.state === "crashed") setCrash(p.reason ?? `終了コード ${p.code ?? "不明"}`);
        else if (p.state === "starting" || p.state === "running") setCrash(null);
      }),
    [],
  );
  async function startComfy() {
    setStarting(true);
    try {
      await api.comfyStart();
      setCrash(null);
    } catch (e) {
      setCrash(String(e));
    } finally {
      setStarting(false);
    }
  }
  const [xyBase, setXyBase] = useState<XyBase | null>(null);
  const [downloads, setDownloads] = useState<DownloadUpdate[]>([]);
  const baseUrl = settings.comfy_url;

  // ダウンロードの進み具合は、素材画面を閉じていても受け取り続ける
  useEffect(
    () =>
      onEvent<DownloadUpdate>("download-update", (u) =>
        setDownloads((cur) => (cur.some((d) => d.key === u.key) ? cur.map((d) => (d.key === u.key ? u : d)) : [u, ...cur])),
      ),
    [],
  );

  // 保存済みの設定を読み込み、テーマを反映する
  useEffect(() => {
    applyTheme(DEFAULT_SETTINGS.theme);
    api
      .getSettings()
      .then((s) => {
        setSettings(s);
        applyTheme(s.theme);
      })
      .catch(() => {});
  }, []);

  // 「OSに合わせる」のときは OS 側の切り替えにも追従する
  useEffect(() => {
    if (settings.theme !== "system") return;
    const mq = window.matchMedia("(prefers-color-scheme: dark)");
    const onChange = () => applyTheme("system");
    mq.addEventListener("change", onChange);
    return () => mq.removeEventListener("change", onChange);
  }, [settings.theme]);

  useEffect(() => {
    if (!inTauri()) {
      setConnection("browser");
      return;
    }
    let alive = true;
    const check = () =>
      api
        .comfyStatus(baseUrl)
        .then(() => alive && setConnection("ok"))
        .catch(() => alive && setConnection("ng"));
    setConnection("checking");
    check();
    const timer = setInterval(check, 10000);
    return () => {
      alive = false;
      clearInterval(timer);
    };
  }, [baseUrl]);

  // サイドバーの火力ゲージ用に GPU 温度を見る
  useEffect(() => {
    if (!inTauri()) return;
    const poll = () => api.gpuStatus().then(setGpu).catch(() => setGpu(null));
    poll();
    const timer = setInterval(poll, 3000);
    return () => clearInterval(timer);
  }, []);

  const current = SCREENS.find((s) => s.id === screen)!;
  // 40°C で0段、95°C で5段
  const lit = gpu ? Math.max(0, Math.min(5, Math.round(((gpu.tempC - 40) / 55) * 5))) : 0;

  return (
    <div className="app">
      <nav className="sidebar" aria-label="メインメニュー">
        <div className="brand">
          <KilnIcon />
          Kiln
        </div>
        {SCREENS.map((s) => (
          <button key={s.id} type="button" className="nav-item" aria-current={screen === s.id ? "page" : undefined} onClick={() => setScreen(s.id)}>
            {s.label}
          </button>
        ))}
        <button type="button" className="heat" style={{ border: "none", textAlign: "left", cursor: "pointer" }} onClick={() => setScreen("heat")}>
          <div className="muted">窯の温度（GPU）</div>
          <div style={{ fontSize: 18, fontWeight: 700 }}>{gpu ? `${gpu.tempC.toFixed(0)}°C` : "—"}</div>
          <div className="muted">ComfyUI: {{ checking: "確認中…", ok: "接続中", ng: "未接続", browser: "ブラウザ表示" }[connection]}</div>
          <div className="heat-bar" aria-hidden="true">
            {HEAT_COLORS.map((c, i) => (
              <span key={c} style={i < lit ? { background: c } : undefined} />
            ))}
          </div>
        </button>
      </nav>

      <main className="main">
        {crash && (
          <div className="card" role="alert">
            <h2>ComfyUI が止まりました</h2>
            <p className="muted" style={{ margin: 0 }}>{crash}</p>
            <div style={{ display: "flex", gap: 8 }}>
              <button type="button" className="btn primary" onClick={startComfy} disabled={starting}>
                もう一度起動する
              </button>
              <button type="button" className="btn" onClick={() => setScreen("settings")}>
                出力を見る（設定）
              </button>
              <button type="button" className="btn" onClick={() => setCrash(null)}>
                閉じる
              </button>
            </div>
          </div>
        )}
        {connection === "ng" && !crash && screen !== "settings" && (
          <div className="card" role="status">
            <h2>ComfyUI に接続できません</h2>
            <p className="muted" style={{ margin: 0 }}>
              ComfyUI（{baseUrl}）が動いていません。Kiln から起動するか、ご自分で起動してください。接続先が違う場合は設定画面で直せます。
            </p>
            <div style={{ display: "flex", gap: 8 }}>
              <button type="button" className="btn primary flame-btn" onClick={startComfy} disabled={starting || procState === "starting"}>
                {starting || procState === "starting" ? "起動しています…（モデルの読み込みに数十秒かかります）" : "ComfyUI を起動する"}
              </button>
              <button type="button" className="btn" onClick={() => setScreen("settings")}>
                設定と動作の確認を開く
              </button>
            </div>
          </div>
        )}

        {/* 焼成画面は裏で進行を受け取り続けるため、ほかの画面を開いている間も残しておく */}
        <div style={{ display: screen === "fire" ? "contents" : "none" }}>
          <FireScreen
            baseUrl={baseUrl}
            connected={connection === "ok"}
            defaultTarget={settings.default_target}
            attemptsFactor={settings.attempts_factor}
            incoming={incoming}
            negativePresets={settings.negative_presets}
            onTryOut={(base) => {
              setXyBase(base);
              setScreen("tryout");
            }}
          />
        </div>
        {screen === "recipes" && (
          <LibraryScreen
            onUse={(recipe) => sendToFire({ body: recipe.body, baseModel: recipe.baseModel, recipeId: recipe.id })}
            onUseCharacter={(character) => sendToFire({ character })}
          />
        )}
        {screen === "tryout" && (
          <TryOutScreen baseUrl={baseUrl} connected={connection === "ok"} base={xyBase} onSend={sendToFire} onOpenFire={() => setScreen("fire")} />
        )}
        {screen === "kilnout" && (
          <KilnOutScreen baseUrl={baseUrl} connected={connection === "ok"} settings={settings} onSettingsSaved={setSettings} onRegenerate={sendToFire} />
        )}
        {screen === "materials" && (
          <MaterialsScreen downloads={downloads} hasComfyDir={settings.comfy_dir.trim() !== ""} onUse={sendToFire} onOpenSettings={() => setScreen("settings")} />
        )}
        {screen === "heat" && <HeatScreen />}
        {screen === "settings" && <SettingsScreen settings={settings} onSaved={setSettings} />}
        {current.phase && (
          <>
            <h1 className="page-title">
              {current.label}
              <small>{current.note}</small>
            </h1>
            <section className="card">
              <h2>準備中</h2>
              <p className="muted" style={{ margin: 0 }}>
                この画面は {current.phase} で作ります。デザイン案はキャンバス「Kiln デザイン」を参照してください。
              </p>
            </section>
          </>
        )}
      </main>
    </div>
  );
}
