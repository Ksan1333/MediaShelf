import { useEffect, useState } from "react";
import { KilnIcon } from "./components/kiln";
import { FireScreen } from "./screens/FireScreen";
import { api, inTauri } from "./lib/api";

type ScreenId = "fire" | "recipes" | "kilnout" | "materials" | "heat" | "settings";

const SCREENS: { id: ScreenId; label: string; note: string; phase: string }[] = [
  { id: "fire", label: "焼成", note: "", phase: "P0" },
  { id: "recipes", label: "レシピ帳", note: "保存したプロンプト", phase: "P1" },
  { id: "kilnout", label: "窯出し", note: "焼き上がった画像", phase: "P1" },
  { id: "materials", label: "素材", note: "モデル・LoRA", phase: "P2" },
  { id: "heat", label: "窯の温度", note: "GPUの温度と負荷", phase: "P1" },
  { id: "settings", label: "設定", note: "接続先・品質ゲート・テーマ", phase: "P1" },
];

const DEFAULT_COMFY = "http://127.0.0.1:8188";

export default function App() {
  const [screen, setScreen] = useState<ScreenId>("fire");
  const [baseUrl, setBaseUrl] = useState(DEFAULT_COMFY);
  const [connection, setConnection] = useState<"checking" | "ok" | "ng" | "browser">("checking");
  const [gpu, setGpu] = useState<string>("");

  useEffect(() => {
    if (!inTauri()) {
      setConnection("browser");
      return;
    }
    setConnection("checking");
    api
      .comfyStatus(baseUrl)
      .then((s) => {
        setConnection("ok");
        const d = s.devices[0];
        setGpu(d ? `VRAM 空き ${(d.vram_free / 1024 ** 3).toFixed(1)} / ${(d.vram_total / 1024 ** 3).toFixed(1)} GB` : "");
      })
      .catch(() => setConnection("ng"));
  }, [baseUrl]);

  const current = SCREENS.find((s) => s.id === screen)!;

  return (
    <div className="app">
      <nav className="sidebar" aria-label="メインメニュー">
        <div className="brand">
          <KilnIcon />
          Kiln
        </div>
        {SCREENS.map((s) => (
          <button
            key={s.id}
            type="button"
            className="nav-item"
            aria-current={screen === s.id ? "page" : undefined}
            onClick={() => setScreen(s.id)}
          >
            {s.label}
          </button>
        ))}
        <div className="heat" aria-label="ComfyUI の接続状態">
          <div className="muted">窯（ComfyUI）</div>
          <div style={{ fontWeight: 700 }}>
            {{ checking: "確認中…", ok: "火が入っています", ng: "火が入っていません", browser: "ブラウザ表示" }[connection]}
          </div>
          {gpu && <div className="muted">{gpu}</div>}
          <div className="heat-bar" aria-hidden="true">
            {[0, 1, 2, 3, 4].map((i) => (
              <span key={i} style={connection === "ok" && i < 2 ? { background: ["#7C2D12", "#B4501C"][i] } : undefined} />
            ))}
          </div>
        </div>
      </nav>

      <main className="main">
        {connection === "ng" && (
          <div className="card" role="status">
            <h2>ComfyUI に接続できません</h2>
            <p className="muted" style={{ margin: 0 }}>
              ComfyUI を起動してから、接続先を確認してください。
            </p>
            <div className="field" style={{ maxWidth: 420 }}>
              <label htmlFor="url">接続先</label>
              <input id="url" className="input" value={baseUrl} onChange={(e) => setBaseUrl(e.target.value)} />
            </div>
          </div>
        )}
        {screen === "fire" ? (
          <FireScreen baseUrl={baseUrl} />
        ) : (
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
