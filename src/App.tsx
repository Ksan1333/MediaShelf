import { useEffect, useRef, useState, type CSSProperties } from "react";
import { Icon, type IconName } from "./components/icons";
import { MAKE_TABS, MakeTabs, type MakeTab } from "./components/MakeTabs";
import { OverlayHost, toast } from "./components/Overlay";
import { installAppContextMenu } from "./components/appMenu";
import type { ModelCtx } from "./components/RefInfo";
import { RefViewerHost } from "./components/RefViewer";
import { TitleBar, type TitleChip } from "./components/TitleBar";
import { isLive } from "./components/site/Activity";
import { FireScreen } from "./screens/FireScreen";
import { HeatScreen } from "./screens/HeatScreen";
import { GuideScreen } from "./screens/GuideScreen";
import { isOutTab, KilnOutScreen, OUT_SECTIONS, outSectionOf, type OutTab } from "./screens/KilnOutScreen";
import { MaterialsScreen } from "./screens/MaterialsScreen";
import { SettingsScreen, type SettingsTab } from "./screens/SettingsScreen";
import { RokuroScreen, type RokuroSource } from "./screens/RokuroScreen";
import { SiteScreen, type SitePanel, type SiteRequest } from "./screens/SiteScreen";
import {
  api,
  applyTheme,
  DEFAULT_SETTINGS,
  inTauri,
  onEvent,
  type CivitaiSyncUpdate,
  type ComfyDemand,
  type DownloadUpdate,
  type FirePreset,
  type GpuReading,
  type MoveUpdate,
  type ProcStatus,
  type RefSaveRequest,
  type RokuroUpdate,
  type RunUpdate,
  type SaveUpdate,
  type Settings,
} from "./lib/api";
import { syncMessage } from "./lib/civitaiSync";
import { forgetResolved } from "./lib/refs";
import { upscaleActive, upscaleOrdinal, upscaleSummary, upscaleText, useKilnActivity, useUpscaleQueue } from "./lib/kiln";

type ScreenId = "fire" | "kilnout" | "site" | "materials" | "heat" | "guide" | "settings";

/**
 * サイドバーの項目。MediaShelf と同じく、見出しごとにまとめ（group）、項目の左に色付きのタイル（tile）を置く。
 * 一番上は焼成（見出しなし）。その下に窯出し・見本・分析の見出しと項目（OUT_ITEMS。どれも窯出しの画面で開く）、
 * そのあとに「集める」。「foot」は一覧の下の段（ガイド・設定）。
 * タイルの色は Kiln の色（炎・釉薬・土）から選び、白いアイコンとの差を 3:1 以上にしてある。
 * 窯の温度の画面は一覧に並べない（下の窯の温度のカードから開く）
 */
const SCREENS: { id: ScreenId; label: string; icon: IconName; note: string; group: "make" | "gather" | "foot"; tile: string }[] = [
  { id: "fire", label: "焼成", icon: "fire", note: "txt2img・img2img・img2vid（ろくろ）・txt2vid を上のタブで切り替える", group: "make", tile: "#D9622B" },
  { id: "site", label: "サイト", icon: "globe", note: "Civitai・Hugging Face・投稿サイトを見て、モデルの DL・作例の保存", group: "gather", tile: "#4A7DBF" },
  { id: "materials", label: "素材", icon: "box", note: "手持ちのモデル・LoRA の ON / OFF・削除", group: "gather", tile: "#9A6440" },
  { id: "guide", label: "ガイド", icon: "bulb", note: "上手に焼くコツ（イラスト・実写）と、Kiln での進め方", group: "foot", tile: "#7A5BA6" },
  { id: "settings", label: "設定", icon: "sliders", note: "接続・判定・保存先など", group: "foot", tile: "#6F665C" },
];

/** サイドバーの窯出し・見本・分析の項目（見出しと並びは KilnOutScreen の OUT_SECTIONS） */
const OUT_ITEMS: Record<OutTab, { label: string; icon: IconName; note: string; tile: string }> = {
  all: { label: "すべて", icon: "images", note: "焼き上がった画像と作例をいっしょに", tile: "#3E8F82" },
  fired: { label: "焼き上がり", icon: "check", note: "焼き上がった画像", tile: "#2F7D5B" },
  refs: { label: "作例", icon: "camera", note: "サイトで保存した画像とプロンプト", tile: "#3D6FA8" },
  explore: { label: "夜なべ", icon: "moon", note: "寝ている間に焼いた組み合わせに★を付ける", tile: "#5B4E9C" },
  clips: { label: "動画", icon: "play", note: "ろくろで挽いた動画", tile: "#B0473A" },
  rejected: { label: "ひび割れ", icon: "crack", note: "ひび割れ・素焼きにした画像", tile: "#82634B" },
  recipes: { label: "レシピ", icon: "book", note: "保存したプロンプト（本文とベースモデル）", tile: "#B05A28" },
  groups: { label: "組", icon: "layers", note: "LoRA の組と言葉の組（夜なべで読み込んで、組ごとに 1 つずつ選んで焼く）", tile: "#6A7F3A" },
  wildcards: { label: "ワイルドカード", icon: "dice", note: "本文に __名前__ と書くと、1 枚ごとに候補から選ばれる言葉", tile: "#8D5A97" },
  characters: { label: "キャラクター", icon: "user", note: "キャラクターシート（見た目のタグと LoRA）", tile: "#B84A66" },
  trends: { label: "傾向", icon: "chart", note: "★の高い画像の傾向・LoRA ごとの棄却率と相性の悪い組み合わせ", tile: "#2B7898" },
};

/** サイドバーの見出し（窯出し・見本・分析は OUT_SECTIONS から） */
const NAV_GROUPS = [{ id: "gather", label: "集める" }] as const;

const HEAT_COLORS = ["#7C2D12", "#B4501C", "#F08A4B", "#FBBF24", "#FDE68A"];

export default function App() {
  const [screen, setScreen] = useState<ScreenId>("fire");
  // 焼成の画面のタブ（前に開いていたタブを覚えておく）
  const [makeTab, setMakeTabState] = useState<MakeTab>(() => {
    try {
      const v = localStorage.getItem("kiln.makeTab");
      if (MAKE_TABS.some((t) => t.id === v)) return v as MakeTab;
    } catch {
      /* 読めなければ txt2img */
    }
    return "txt2img";
  });
  const setMakeTab = (t: MakeTab) => {
    setMakeTabState(t);
    try {
      localStorage.setItem("kiln.makeTab", t);
    } catch {
      /* 覚えられなくても切り替えはする */
    }
  };
  const openMake = (t: MakeTab) => {
    setMakeTab(t);
    setScreen("fire");
  };
  const videoTab = makeTab === "img2vid" || makeTab === "txt2vid";
  // 窯出しの画面で開くもの（サイドバーの窯出し・見本・分析の項目。前に開いていたものを覚えておく）
  const [outTab, setOutTabState] = useState<OutTab>(() => {
    try {
      const v = localStorage.getItem("kiln.outTab");
      if (isOutTab(v)) return v;
    } catch {
      /* 読めなければ焼き上がり */
    }
    return "fired";
  });
  const setOutTab = (t: OutTab) => {
    setOutTabState(t);
    try {
      localStorage.setItem("kiln.outTab", t);
    } catch {
      /* 覚えられなくても切り替えはする */
    }
  };
  const openOut = (t: OutTab) => {
    setOutTab(t);
    setScreen("kilnout");
  };
  // 設定画面でいま見ている節。ほかの画面へ行って戻っても、同じ節を開く。
  // ほかの画面から節を指定して開いたときは settingsJump を変えて、その節へ送る
  const [settingsTab, setSettingsTab] = useState<SettingsTab>("doctor");
  const [settingsJump, setSettingsJump] = useState(0);
  // 節の中の欄まで送るとき（焼成の画面の「設定を開く」→ ローカル LLM のモデルの欄）。設定の画面を離れたら忘れる
  const [settingsFocus, setSettingsFocus] = useState<string | null>(null);
  const openSettings = (tab: SettingsTab, focus: string | null = null) => {
    setSettingsTab(tab);
    setSettingsFocus(focus);
    setSettingsJump((n) => n + 1);
    setScreen("settings");
  };
  useEffect(() => {
    if (screen !== "settings") setSettingsFocus(null);
  }, [screen]);
  const [settings, setSettings] = useState<Settings>(DEFAULT_SETTINGS);
  const [connection, setConnection] = useState<"checking" | "ok" | "ng" | "browser">("checking");
  const [gpu, setGpu] = useState<GpuReading | null>(null);
  const [incoming, setIncoming] = useState<{ preset: FirePreset; nonce: number } | null>(null);
  const sendToFire = (preset: FirePreset) => {
    setIncoming({ preset, nonce: Date.now() });
    setScreen("fire");
  };
  // ろくろに掛ける画像（ほかの画面から）
  const [rokuroIncoming, setRokuroIncoming] = useState<{ items: RokuroSource[]; nonce: number } | null>(null);
  const sendToRokuro = (items: RokuroSource[]) => {
    setRokuroIncoming({ items, nonce: Date.now() });
    openMake("img2vid");
  };
  // ろくろを回している間はサイドバーに印を出す
  const [rokuroLive, setRokuroLive] = useState<{ shaped: number; count: number; items: number; item: number } | null>(null);
  useEffect(() => {
    api.rokuroCurrent().then((id) => id != null && setRokuroLive({ shaped: 0, count: 0, items: 0, item: 0 })).catch(() => {});
    return onEvent<RokuroUpdate>("rokuro-update", (u) => {
      const end = u.phase === "done" || u.phase === "gave_up" || u.phase === "cancelled" || u.phase === "error";
      setRokuroLive(end ? null : { shaped: u.shaped, count: u.count, items: u.items, item: u.item });
      if (u.phase === "done") toast(u.message ?? "ろくろを挽き終えました", "good");
    });
  }, []);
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
  // 窯出しで押したアップスケールの順番待ち（焼いていない間は、サイドバーの焼成に印を出す）
  const upq = useUpscaleQueue();
  // 順番待ちが空になったら、どの画面を開いていても知らせる（窯出しの画面を閉じていても届くよう、ここで出す）
  const upWasActive = useRef(false);
  useEffect(() => {
    if (!upq) return;
    const active = upscaleActive(upq);
    if (upWasActive.current && !active) {
      const sum = upscaleSummary(upq);
      if (sum) toast(sum.message, sum.kind);
    }
    upWasActive.current = active;
  }, [upq]);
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
    if (screen === "kilnout" && (outTab === "fired" || outTab === "all")) setNewFired(0);
  }, [screen, outTab, newFired]);

  // 入力欄の外では WebView 既定の右クリックメニュー（戻る・再読み込みなど）を出さない。開発中は残す
  useEffect(() => installAppContextMenu(), []);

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

  // 接続を 10 秒ごとに見る。Kiln が隠れている（最小化など）あいだは見ない。
  // つながらないときは、必要になったら起動するか（on_demand）も聞く（ComfyUI は Kiln を開いただけでは起動しない）
  const [demand, setDemand] = useState<ComfyDemand | null>(null);
  const recheck = useRef<() => void>(() => {});
  useEffect(() => {
    if (!inTauri()) {
      setConnection("browser");
      return;
    }
    let alive = true;
    const check = () => {
      if (document.hidden) return;
      api
        .comfyStatus(baseUrl)
        .then(() => {
          if (!alive) return;
          setConnection("ok");
          setDemand("ready");
        })
        .catch(() => {
          if (!alive) return;
          setConnection("ng");
          api
            .comfyDemand(false)
            .then((d) => alive && setDemand(d))
            .catch(() => alive && setDemand(null));
        });
    };
    recheck.current = check;
    setConnection("checking");
    check();
    const timer = setInterval(check, 10000);
    // 隠れていたあいだの分は、見えたときにすぐ見直す
    const onVisible = () => {
      if (!document.hidden) check();
    };
    document.addEventListener("visibilitychange", onVisible);
    return () => {
      alive = false;
      clearInterval(timer);
      document.removeEventListener("visibilitychange", onVisible);
    };
  }, [baseUrl]);
  // Kiln が起動した ComfyUI が受け付けを始めた・止まったら、10 秒を待たずに見直す
  useEffect(() => {
    if (procState === "running" || procState === "stopped" || procState === "crashed") recheck.current();
  }, [procState]);
  // 必要になったときに ComfyUI を起動する（焼成の画面を使い始めたときなど）。必要なときに起動する設定でなければ何もしない
  const demandAsked = useRef(false);
  const needComfy = () => {
    if (connection === "ok" || demand !== "on_demand" || demandAsked.current) return;
    demandAsked.current = true;
    api
      .comfyDemand(true)
      .then(setDemand)
      .catch(() => {})
      .finally(() => {
        demandAsked.current = false;
      });
  };
  // つながっていなくても、必要になったら Kiln が起動するので使える
  const comfyUsable = connection === "ok" || demand === "on_demand" || demand === "starting";
  // 帯・サイドバーの印: 必要になったら起動する待機中は、赤（未接続）でなく灰色
  const connView = connection === "ng" && demand === "on_demand" && procState !== "starting" && !starting ? "idle" : connection;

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
    // Kiln が隠れているあいだは読まない（見えたらすぐ読む）
    const poll = () => {
      if (document.hidden) return;
      api.gpuStatus().then(setGpu).catch(() => setGpu(null));
    };
    poll();
    const timer = setInterval(poll, 3000);
    document.addEventListener("visibilitychange", poll);
    return () => {
      clearInterval(timer);
      document.removeEventListener("visibilitychange", poll);
    };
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
    if (id === "fire" && upscaleActive(upq)) {
      return (
        <span className={`nav-badge live${upq.current == null ? " paused" : ""}`} title={upscaleText(upq)}>
          <span className="live-dot" aria-hidden="true" />
          {upq.current != null ? `HD ${upscaleOrdinal(upq)}/${upq.total}` : `HD 待ち ${upq.pending.length}`}
        </span>
      );
    }
    if (id === "fire" && rokuroLive) {
      return (
        <span className="nav-badge live" title="ろくろを回しています">
          <span className="live-dot" aria-hidden="true" />
          {rokuroLive.count > 0 ? `${rokuroLive.shaped}/${rokuroLive.count}` : "回転中"}
        </span>
      );
    }
    if (id === "site" && activeSite > 0) return <span className="nav-badge" title="進行中のダウンロード・作例の保存">↓{activeSite}</span>;
    if (id === "materials" && activeMoves > 0) return <span className="nav-badge" title="移動中のモデル（ON / OFF）">⇄{activeMoves}</span>;
    return null;
  }

  /** サイドバーの項目（色付きのタイル・名前・右の印） */
  function navItem(s: (typeof SCREENS)[number]) {
    return (
      <button key={s.id} type="button" className="nav-item" aria-current={screen === s.id ? "page" : undefined} title={s.note} onClick={() => setScreen(s.id)}>
        <span className="nav-tile" style={{ "--tile": s.tile } as CSSProperties} aria-hidden="true">
          <Icon name={s.icon} size={16} />
        </span>
        <span className="nav-label">{s.label}</span>
        {badge(s.id)}
      </button>
    );
  }

  /** サイドバーの窯出し・見本・分析の項目（窯出しの画面で開く。焼き上がりには、窯出しを開いていない間に焼き上がった枚数） */
  function outItem(t: OutTab) {
    const it = OUT_ITEMS[t];
    return (
      <button key={t} type="button" className="nav-item nav-sub" aria-current={screen === "kilnout" && outTab === t ? "page" : undefined} title={it.note} onClick={() => openOut(t)}>
        <span className="nav-tile" style={{ "--tile": it.tile } as CSSProperties} aria-hidden="true">
          <Icon name={it.icon} size={14} />
        </span>
        <span className="nav-label">{it.label}</span>
        {t === "fired" && newFired > 0 && (
          <span className="nav-badge" title="新しく焼き上がった枚数">
            +{newFired}
          </span>
        )}
      </button>
    );
  }

  // 窓の上の帯に出す、動いているもの（押すとその画面へ）
  const chips: TitleChip[] = [];
  if (kiln) {
    const label = kiln.kind === "xy" ? "試し焼き" : "焼成";
    chips.push({
      key: "fire",
      icon: "fire",
      text: kiln.total > 0 ? `${label} ${kiln.done}/${kiln.total}${kiln.paused ? "（冷めるのを待っています）" : ""}` : `${label}中`,
      title: kiln.paused ? "窯が熱いので、冷めるのを待っています。押すと焼成の画面へ" : "窯に火が入っています。押すと焼成の画面へ",
      progress: kiln.total > 0 ? kiln.done / kiln.total : null,
      paused: kiln.paused,
      onClick: () => openMake(makeTab === "img2img" ? "img2img" : "txt2img"),
    });
  }
  if (rokuroLive) {
    chips.push({
      key: "rokuro",
      icon: "wheel",
      text: rokuroLive.count > 0 ? `ろくろ ${rokuroLive.shaped}/${rokuroLive.count}` : "ろくろ 回転中",
      title: "ろくろを回しています。押すと焼成の画面の img2vid のタブへ",
      progress: rokuroLive.count > 0 ? rokuroLive.shaped / rokuroLive.count : null,
      onClick: () => openMake("img2vid"),
    });
  }
  if (upq && upscaleActive(upq)) {
    chips.push({
      key: "upscale",
      icon: "images",
      text: upq.current != null ? `HD ${upscaleOrdinal(upq)}/${upq.total}` : `HD 待ち ${upq.pending.length}`,
      title: `${upscaleText(upq)}。押すと窯出しの画面へ`,
      progress: upq.current != null && upq.total > 0 ? (upscaleOrdinal(upq) - 1) / upq.total : null,
      paused: upq.current == null,
      onClick: () => setScreen("kilnout"),
    });
  }
  if (activeSite > 0) {
    chips.push({ key: "site", icon: "globe", text: `DL・保存 ${activeSite}`, title: "進行中のダウンロード・作例の保存。押すとサイトの画面へ", onClick: () => setScreen("site") });
  }
  if (activeMoves > 0) {
    chips.push({ key: "moves", icon: "box", text: `移動 ${activeMoves}`, title: "移動中のモデル（ON / OFF）。押すと素材の画面へ", onClick: () => setScreen("materials") });
  }
  const found = SCREENS.find((s) => s.id === screen);
  const here =
    screen === "kilnout"
      ? { ...OUT_ITEMS[outTab], label: `${outSectionOf(outTab).label}・${OUT_ITEMS[outTab].label}` }
      : found && screen === "fire"
        ? { ...found, label: `焼成・${makeTab}` }
        : found ?? { label: "窯の温度", icon: "fire" as IconName, tile: "#7C2D12", note: "GPU の温度と負荷" };

  return (
    <div className="shell">
    <TitleBar screen={here} chips={chips} connection={connView} gpu={gpu} onHeat={() => setScreen("heat")} />
    <div className={`app${screen === "site" ? " site-mode" : ""}`}>
      <nav className="sidebar" aria-label="メインメニュー">
        {SCREENS.filter((s) => s.group === "make").map(navItem)}
        {OUT_SECTIONS.map((g) => (
          <div key={g.id} className="nav-group" role="group" aria-labelledby={`nav-group-${g.id}`}>
            <div className="nav-heading" id={`nav-group-${g.id}`}>
              {g.label}
            </div>
            {g.tabs.map(outItem)}
          </div>
        ))}
        {NAV_GROUPS.map((g) => (
          <div key={g.id} className="nav-group" role="group" aria-labelledby={`nav-group-${g.id}`}>
            <div className="nav-heading" id={`nav-group-${g.id}`}>
              {g.label}
            </div>
            {SCREENS.filter((s) => s.group === g.id).map(navItem)}
          </div>
        ))}
        {connection === "ng" && !crash && (
          <div className={`side-conn${connView === "idle" || procState === "starting" || starting ? " idle" : ""}`} role="status">
            {procState === "starting" || starting ? (
              <strong>ComfyUI を起動しています</strong>
            ) : demand === "on_demand" ? (
              <>
                <strong>ComfyUI は待機中</strong>
                <span className="muted">メモリを使わないよう、焼成の画面を使い始めたときなど、必要になったら起動します。</span>
              </>
            ) : (
              <>
                <strong>ComfyUI に接続できません</strong>
                <span className="muted">{baseUrl} が動いていません。</span>
              </>
            )}
            <button type="button" className="btn primary flame-btn" onClick={startComfy} disabled={starting || procState === "starting"}>
              {starting || procState === "starting" ? "起動しています…" : demand === "on_demand" ? "今すぐ起動する" : "ComfyUI を起動する"}
            </button>
            {(starting || procState === "starting") && <span className="muted">モデルの読み込みに数十秒かかります。</span>}
            <button type="button" className="btn" onClick={() => openSettings("doctor")}>
              動作の確認
            </button>
          </div>
        )}
        <button type="button" className="heat" aria-current={screen === "heat" ? "page" : undefined} onClick={() => setScreen("heat")} title="窯の温度（GPU の温度と負荷）を開く">
          <span className="heat-label">窯の温度（GPU）</span>
          <span className="heat-temp">{gpu ? `${gpu.tempC.toFixed(0)}°C` : "—"}</span>
          <span className={`heat-conn ${connView}`}>
            <span className="conn-dot" aria-hidden="true" />
            ComfyUI: {connection === "ng" && procState === "starting" ? "起動中…" : connection === "ng" && demand === "on_demand" ? "待機中" : { checking: "確認中…", ok: "接続中", ng: "未接続", browser: "ブラウザ表示" }[connection]}
          </span>
          <span className="heat-bar" aria-hidden="true">
            {HEAT_COLORS.map((c, i) => (
              <span key={c} style={i < lit ? { background: c } : undefined} />
            ))}
          </span>
        </button>
        <div className="nav-foot">{SCREENS.filter((s) => s.group === "foot").map(navItem)}</div>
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

        {screen === "fire" && (
          <MakeTabs
            tab={makeTab}
            onTab={setMakeTab}
            firing={kiln ? (kiln.total > 0 ? `焼成 ${kiln.done}/${kiln.total}` : "焼成中") : null}
            firingImg2img={kiln ? kiln.img2img : null}
            turning={rokuroLive ? (rokuroLive.count > 0 ? `ろくろ ${rokuroLive.shaped}/${rokuroLive.count}` : "ろくろ 回転中") : null}
          />
        )}
        {/* 焼成画面は裏で進行を受け取り続けるため、ほかの画面・動画のタブを開いている間も残しておく */}
        <div style={{ display: screen === "fire" && !videoTab ? "contents" : "none" }} role="tabpanel" aria-labelledby={`make-tab-${makeTab}`}>
          <FireScreen
            baseUrl={baseUrl}
            connected={connection === "ok"}
            defaultTarget={settings.default_target}
            attemptsFactor={settings.attempts_factor}
            incoming={incoming}
            negativePresets={settings.negative_presets}
            active={screen === "fire" && !videoTab}
            genMode={makeTab === "img2img" ? "img2img" : "txt2img"}
            onMode={(m) => setMakeTab(m)}
            onStartComfy={startComfy}
            comfyStarting={starting || procState === "starting"}
            comfyOnDemand={demand === "on_demand"}
            onNeedComfy={needComfy}
            onOpenKilnOut={() => openOut("fired")}
            upscaleFactor={settings.upscale_factor}
            upscaleModel={settings.upscale_model}
            llmReady={settings.llm.model.trim() !== ""}
            onOpenLlmSettings={() => openSettings("connect", "llm-model")}
            rokuroTier={settings.rokuro.tier}
          />
        </div>
        {/* ろくろ（img2vid・txt2vid）も、進み具合を受け取り続けるため残しておく */}
        <div style={{ display: screen === "fire" && videoTab ? "contents" : "none" }} role="tabpanel" aria-labelledby={`make-tab-${makeTab}`}>
          <RokuroScreen
            settings={settings}
            connected={comfyUsable}
            onNeedComfy={needComfy}
            downloads={downloads}
            incoming={rokuroIncoming}
            active={screen === "fire" && videoTab}
            videoMode={makeTab === "txt2vid" ? "txt2vid" : "img2vid"}
            embedded
            onOpenKilnOut={() => openOut("fired")}
            onOpenSettings={() => openSettings("connect")}
          />
        </div>
        {screen === "kilnout" && (
          <KilnOutScreen
            onRokuro={sendToRokuro}
            onOpenRokuro={() => openMake("img2vid")}
            connected={comfyUsable}
            settings={settings}
            onSettingsSaved={setSettings}
            onRegenerate={sendToFire}
            onOpenSite={openSite}
            models={modelCtx}
            onUseRecipe={(recipe) => sendToFire({ body: recipe.body, baseModel: recipe.baseModel, recipeId: recipe.id, label: `レシピ「${recipe.name}」` })}
            onUseCharacter={(character) => sendToFire({ character })}
            tab={outTab}
            onTab={setOutTab}
          />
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
        {screen === "guide" && <GuideScreen />}
        {screen === "heat" && <HeatScreen thermal={settings.thermal} onOpenSettings={() => openSettings("heat")} />}
        {screen === "settings" && <SettingsScreen settings={settings} onSaved={setSettings} tab={settingsTab} jump={settingsJump} focus={settingsFocus} onTab={setSettingsTab} />}
      </main>
      {/* 作例のビュワー（どの画面からでも開く。お知らせ・メニューより下に重ねる） */}
      <RefViewerHost onUse={sendToFire} onOpenSite={(url) => openSite(url)} />
      <OverlayHost />
    </div>
    </div>
  );
}
