import { useEffect, useState } from "react";
import { Icon, type IconName } from "./components/icons";
import { KilnIcon } from "./components/kiln";
import { OverlayHost, suppressDefaultContextMenu, toast } from "./components/Overlay";
import type { ModelCtx } from "./components/RefInfo";
import { RefViewerHost } from "./components/RefViewer";
import { isLive } from "./components/site/Activity";
import { FireScreen } from "./screens/FireScreen";
import { HeatScreen } from "./screens/HeatScreen";
import { KilnOutScreen } from "./screens/KilnOutScreen";
import { LibraryScreen } from "./screens/LibraryScreen";
import { MaterialsScreen } from "./screens/MaterialsScreen";
import { SettingsScreen, type SettingsTab } from "./screens/SettingsScreen";
import { SiteScreen, type SitePanel, type SiteRequest } from "./screens/SiteScreen";
import {
  api,
  applyTheme,
  DEFAULT_SETTINGS,
  inTauri,
  onEvent,
  type CivitaiSyncUpdate,
  type DownloadUpdate,
  type FirePreset,
  type GpuReading,
  type MoveUpdate,
  type ProcStatus,
  type RefSaveRequest,
  type RunUpdate,
  type SaveUpdate,
  type Settings,
} from "./lib/api";
import { syncMessage } from "./lib/civitaiSync";
import { forgetResolved } from "./lib/refs";
import { useKilnActivity } from "./lib/kiln";

type ScreenId = "fire" | "recipes" | "kilnout" | "site" | "materials" | "heat" | "settings";

const SCREENS: { id: ScreenId; label: string; icon: IconName; note: string }[] = [
  { id: "fire", label: "焼成", icon: "fire", note: "依頼文から本文を作って焼く" },
  { id: "recipes", label: "レシピ帳", icon: "book", note: "保存したプロンプトとキャラクター" },
  { id: "kilnout", label: "窯出し", icon: "images", note: "焼き上がった画像" },
  { id: "site", label: "サイト", icon: "globe", note: "Civitai・Hugging Face・投稿サイトを見て、モデルの DL・作例の保存" },
  { id: "materials", label: "素材", icon: "box", note: "手持ちのモデル・LoRA の ON / OFF・削除" },
  { id: "heat", label: "窯の温度", icon: "thermo", note: "GPU の温度と負荷" },
  { id: "settings", label: "設定", icon: "sliders", note: "接続・判定・保存先など" },
];

const HEAT_COLORS = ["#7C2D12", "#B4501C", "#F08A4B", "#FBBF24", "#FDE68A"];

export default function App() {
  const [screen, setScreen] = useState<ScreenId>("fire");
  // 設定画面のタブ。ほかの画面へ行って戻っても、同じタブを開く
  const [settingsTab, setSettingsTab] = useState<SettingsTab>("doctor");
  const openSettings = (tab: SettingsTab) => {
    setSettingsTab(tab);
    setScreen("settings");
  };
  const [settings, setSettings] = useState<Settings>(DEFAULT_SETTINGS);
  const [connection, setConnection] = useState<"checking" | "ok" | "ng" | "browser">("checking");
  const [gpu, setGpu] = useState<GpuReading | null>(null);
  const [incoming, setIncoming] = useState<{ preset: FirePreset; nonce: number } | null>(null);
  const sendToFire = (preset: FirePreset) => {
    setIncoming({ preset, nonce: Date.now() });
    setScreen("fire");
  };
  // サイトの画面で開くページ・右の欄（ほかの画面から）
  const [siteRequest, setSiteRequest] = useState<SiteRequest | null>(null);
  const openSite = (url?: string, panel?: SitePanel) => {
    setSiteRequest({ url, panel, nonce: Date.now() });
    setScreen("site");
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
  const [downloads, setDownloads] = useState<DownloadUpdate[]>([]);
  const baseUrl = settings.comfy_url;

  // ダウンロードの進み具合は、素材画面を閉じていても受け取り続ける
  useEffect(
    () =>
      onEvent<DownloadUpdate>("download-update", (u) => {
        // 手持ちのモデルが変わったら、作例に使われたモデルを調べた結果を忘れる（手持ちか・OFF かが変わる）
        if (u.state === "done") forgetResolved();
        setDownloads((cur) => (cur.some((d) => d.key === u.key) ? cur.map((d) => (d.key === u.key ? u : d)) : [u, ...cur]));
      }),
    [],
  );
  const activeDownloads = downloads.filter((d) => d.state === "waiting" || d.state === "downloading").length;

  // 作例の保存の進み具合（サイトの画面を閉じていても受け取る）
  const [refJobs, setRefJobs] = useState<SaveUpdate[]>([]);
  useEffect(
    () =>
      onEvent<SaveUpdate>("refs-save", (u) => {
        setRefJobs((cur) => (cur.some((j) => j.key === u.key) ? cur.map((j) => (j.key === u.key ? u : j)) : [u, ...cur]));
        if (u.state === "done")
          toast(
            `作例に保存しました（${u.label}・新しく ${u.saved} 枚${u.skipped ? `・保存済みなどで飛ばした ${u.skipped} 枚` : ""}${u.failed ? `・失敗 ${u.failed} 件: ${u.message ?? ""}` : ""}）`,
            u.failed > 0 ? "warn" : "good",
          );
        else if (u.state === "error") toast(u.message ?? "作例を保存できませんでした", "bad");
      }),
    [],
  );
  // 保存・ダウンロードしたものを Civitai のアカウントにも反映した結果（設定の「Civitai でも」）
  useEffect(
    () =>
      onEvent<CivitaiSyncUpdate>("civitai-sync", (u) => {
        const m = syncMessage(u);
        if (m.text) toast(m.text, m.kind);
      }),
    [],
  );
  async function saveRefs(req: RefSaveRequest) {
    try {
      await api.refsSave(req);
    } catch (e) {
      toast(String(e), "bad");
    }
  }

  // モデルの移動（ON / OFF）の進み具合
  const [moves, setMoves] = useState<MoveUpdate[]>([]);
  useEffect(
    () =>
      onEvent<MoveUpdate>("model-move", (u) => {
        setMoves((cur) => (cur.some((m) => m.key === u.key) ? cur.map((m) => (m.key === u.key ? u : m)) : [u, ...cur]));
        if (u.state === "done") forgetResolved();
        if (u.state === "done") toast(`「${u.name}」を${u.toArchive ? "OFF（退避先）" : "ON（ComfyUI）"}にしました`, "good");
        else if (u.state === "error") toast(`「${u.name}」を移せませんでした: ${u.message ?? ""}`, "bad");
      }),
    [],
  );
  async function toggleModel(path: string, active: boolean) {
    try {
      await api.modelSetActive(path, active);
    } catch (e) {
      toast(String(e), "bad");
    }
  }
  /** 終わったダウンロード・保存・移動を一覧から消す */
  function clearDone() {
    setDownloads((cur) => cur.filter(isLive));
    setRefJobs((cur) => cur.filter(isLive));
    setMoves((cur) => cur.filter(isLive));
  }
  const activeSite = activeDownloads + refJobs.filter(isLive).length;
  /** 作例の「使われたモデル」で、ダウンロード・ON にするのに要るもの */
  const modelCtx: ModelCtx = { hasComfyDir: settings.comfy_dir.trim() !== "", downloads, moves, onToggle: (path, active) => void toggleModel(path, active) };
  const activeMoves = moves.filter(isLive).length;

  // 窯が使われているか（サイドバーの焼成に印を出す）
  const kiln = useKilnActivity();
  // 窯出しを開いていない間に焼き上がった枚数（窯出しに印を出す）
  const [newFired, setNewFired] = useState(0);
  useEffect(
    () =>
      onEvent<RunUpdate>("run-update", (u) => {
        if (u.last?.verdict === "fired") setNewFired((n) => n + 1);
      }),
    [],
  );
  useEffect(() => {
    if (screen === "kilnout") setNewFired(0);
  }, [screen, newFired]);

  // 入力欄の外では WebView 既定の右クリックメニュー（戻る・再読み込みなど）を出さない。開発中は残す
  useEffect(() => (import.meta.env.DEV ? undefined : suppressDefaultContextMenu()), []);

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

  // 起動したときのお知らせ（データの場所を移したあとに ComfyUI の場所を直した、など）
  useEffect(() => {
    if (!inTauri()) return;
    api
      .takeNotices()
      .then((list) => list.forEach((text) => toast(text, "warn")))
      .catch(() => {});
  }, []);

  // サイドバーの火力ゲージ用に GPU 温度を見る
  useEffect(() => {
    if (!inTauri()) return;
    const poll = () => api.gpuStatus().then(setGpu).catch(() => setGpu(null));
    poll();
    const timer = setInterval(poll, 3000);
    return () => clearInterval(timer);
  }, []);

  // 40°C で0段、95°C で5段
  const lit = gpu ? Math.max(0, Math.min(5, Math.round(((gpu.tempC - 40) / 55) * 5))) : 0;

  /** サイドバーの項目の右に出す印 */
  function badge(id: ScreenId) {
    if (id === "fire" && kiln) {
      const text = kiln.kind === "xy" ? "試し焼き" : kiln.total > 0 ? `${kiln.done}/${kiln.total}` : "焼成中";
      return (
        <span className={`nav-badge live${kiln.paused ? " paused" : ""}`} title={kiln.paused ? "冷めるのを待っています" : "窯に火が入っています"}>
          <span className="live-dot" aria-hidden="true" />
          {text}
        </span>
      );
    }
    if (id === "kilnout" && newFired > 0) return <span className="nav-badge" title="新しく焼き上がった枚数">+{newFired}</span>;
    if (id === "site" && activeSite > 0) return <span className="nav-badge" title="進行中のダウンロード・作例の保存">↓{activeSite}</span>;
    if (id === "materials" && activeMoves > 0) return <span className="nav-badge" title="移動中のモデル（ON / OFF）">⇄{activeMoves}</span>;
    return null;
  }

  return (
    <div className={`app${screen === "site" ? " site-mode" : ""}`}>
      <nav className="sidebar" aria-label="メインメニュー">
        <div className="brand">
          <KilnIcon size={30} />
          Kiln
        </div>
        {SCREENS.map((s) => (
          <button key={s.id} type="button" className="nav-item" aria-current={screen === s.id ? "page" : undefined} title={s.note} onClick={() => setScreen(s.id)}>
            <Icon name={s.icon} className="nav-icon" />
            <span className="nav-label">{s.label}</span>
            {badge(s.id)}
          </button>
        ))}
        {connection === "ng" && !crash && (
          <div className="side-conn" role="status">
            <strong>ComfyUI に接続できません</strong>
            <span className="muted">{baseUrl} が動いていません。</span>
            <button type="button" className="btn primary flame-btn" onClick={startComfy} disabled={starting || procState === "starting"}>
              {starting || procState === "starting" ? "起動しています…" : "ComfyUI を起動する"}
            </button>
            {(starting || procState === "starting") && <span className="muted">モデルの読み込みに数十秒かかります。</span>}
            <button type="button" className="btn" onClick={() => openSettings("doctor")}>
              動作の確認
            </button>
          </div>
        )}
        <button type="button" className="heat" onClick={() => setScreen("heat")} title="窯の温度を開く">
          <span className="heat-label">窯の温度（GPU）</span>
          <span className="heat-temp">{gpu ? `${gpu.tempC.toFixed(0)}°C` : "—"}</span>
          <span className={`heat-conn ${connection}`}>
            <span className="conn-dot" aria-hidden="true" />
            ComfyUI: {{ checking: "確認中…", ok: "接続中", ng: "未接続", browser: "ブラウザ表示" }[connection]}
          </span>
          <span className="heat-bar" aria-hidden="true">
            {HEAT_COLORS.map((c, i) => (
              <span key={c} style={i < lit ? { background: c } : undefined} />
            ))}
          </span>
        </button>
      </nav>

      <main className={`main${screen === "site" ? " site-main" : ""}`}>
        {crash && (
          <div className="card alert-card" role="alert">
            <h2>ComfyUI が止まりました</h2>
            <p className="muted" style={{ margin: 0 }}>
              {crash}
            </p>
            <div className="row-actions">
              <button type="button" className="btn primary" onClick={startComfy} disabled={starting}>
                もう一度起動する
              </button>
              <button type="button" className="btn" onClick={() => openSettings("connect")}>
                出力を見る（設定）
              </button>
              <button type="button" className="btn" onClick={() => setCrash(null)}>
                閉じる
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
            active={screen === "fire"}
            onStartComfy={startComfy}
            comfyStarting={starting || procState === "starting"}
            onOpenKilnOut={() => setScreen("kilnout")}
          />
        </div>
        {screen === "recipes" && (
          <LibraryScreen
            onUse={(recipe) => sendToFire({ body: recipe.body, baseModel: recipe.baseModel, recipeId: recipe.id, label: `レシピ「${recipe.name}」` })}
            onUseCharacter={(character) => sendToFire({ character })}
            onUsePreset={sendToFire}
            onOpenSite={openSite}
            models={modelCtx}
          />
        )}
        {screen === "kilnout" && (
          <KilnOutScreen baseUrl={baseUrl} connected={connection === "ok"} settings={settings} onSettingsSaved={setSettings} onRegenerate={sendToFire} />
        )}
        {/* サイトの画面は、開いたサイト・右の欄の中身を残すため、ほかの画面を開いている間も残しておく */}
        <div style={{ display: screen === "site" ? "contents" : "none" }}>
          <SiteScreen
            active={screen === "site"}
            settings={settings}
            downloads={downloads}
            refJobs={refJobs}
            moves={moves}
            request={siteRequest}
            onUse={sendToFire}
            onSaveRefs={saveRefs}
            onToggle={toggleModel}
            onClearDone={clearDone}
            onOpenSettings={() => openSettings("connect")}
          />
        </div>
        {screen === "materials" && (
          <MaterialsScreen
            downloads={downloads}
            moves={moves}
            refJobs={refJobs}
            settings={settings}
            onSettingsSaved={setSettings}
            onUse={sendToFire}
            onOpenSettings={() => openSettings("connect")}
            onOpenSite={openSite}
            onToggle={toggleModel}
            onClearDone={clearDone}
          />
        )}
        {screen === "heat" && <HeatScreen thermal={settings.thermal} onOpenSettings={() => openSettings("heat")} />}
        {screen === "settings" && <SettingsScreen settings={settings} onSaved={setSettings} tab={settingsTab} onTab={setSettingsTab} />}
      </main>
      {/* 作例のビュワー（どの画面からでも開く。お知らせ・メニューより下に重ねる） */}
      <RefViewerHost onUse={sendToFire} onOpenSite={(url) => openSite(url)} models={modelCtx} />
      <OverlayHost />
    </div>
  );
}
