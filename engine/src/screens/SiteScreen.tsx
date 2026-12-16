// サイトの画面: Civitai・Hugging Face・AI 画像の投稿サイトを Kiln の中で開く。
// サムネイルの右上に重ねた「DL」「保存」で、モデルのダウンロードと配置・作例の保存を、この画面だけで済ませる。
// サイトは Kiln の画面より手前に描かれる（子の WebView）ので、ダイアログ・メニューを出す間とほかの画面の間は隠す。
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type FormEvent, type KeyboardEvent as ReactKeyboardEvent, type PointerEvent as ReactPointerEvent } from "react";
import { openUrl as openExternal } from "@tauri-apps/plugin-opener";
import { Icon } from "../components/icons";
import { dismissToast, toast, useOverlayOpen, useToasts } from "../components/Overlay";
import { openRefViewer, useRefViewerOpen } from "../components/RefViewer";
import { ActivityList, isLive } from "../components/site/Activity";
import { CivitaiView, type PanelCtx } from "../components/site/CivitaiView";
import { HfRepoView } from "../components/site/HfRepoView";
import { SavedPanel } from "../components/site/SavedPanel";
import {
  api,
  inTauri,
  onEvent,
  type DownloadUpdate,
  type FirePreset,
  type ImportResult,
  type LocalModel,
  type MoveUpdate,
  type RefSaveRequest,
  type SaveUpdate,
  type Settings,
  type SiteAction,
  type SiteBounds,
  type SiteDownload,
  type SitePage,
} from "../lib/api";
import { ADULT_NOTE, buttonStates, civitaiItem, hfRepoOf, itemKey, localIndex, memory, siteOfUrl, SITES, type CivitaiItem } from "../lib/site";

export type SitePanel = "page" | "saved" | "activity";

/** ほかの画面から、ページや右の欄を開く */
export interface SiteRequest {
  url?: string;
  panel?: SitePanel;
  nonce: number;
}

interface Props {
  active: boolean;
  settings: Settings;
  downloads: DownloadUpdate[];
  refJobs: SaveUpdate[];
  moves: MoveUpdate[];
  request: SiteRequest | null;
  onUse: (preset: FirePreset) => void;
  onSaveRefs: (req: RefSaveRequest) => void;
  onToggle: (path: string, active: boolean) => void;
  onClearDone: () => void;
  onOpenSettings: () => void;
}

/** Civitai のおすすめの探し方（押すとその条件の一覧を開く） */
const PICKS: { label: string; note: string; q: string }[] = [
  { label: "NSFW対応モデル（Illustrious）", note: "裸も出せる人気の Checkpoint", q: "types=Checkpoint&baseModels=Illustrious&sort=Most%20Downloaded&period=AllTime" },
  { label: "NSFW対応モデル（Pony）", note: "Pony 系の人気 Checkpoint", q: "types=Checkpoint&baseModels=Pony&sort=Most%20Downloaded&period=AllTime" },
  { label: "NSFW対応モデル（SDXL・写実）", note: "Lustify など写真寄りの Checkpoint", q: "types=Checkpoint&baseModels=SDXL%201.0&sort=Most%20Downloaded&period=AllTime" },
  { label: "NSFW の LoRA（Illustrious）", note: "体型・ポーズなどを足す LoRA", q: "types=LORA&baseModels=Illustrious&sort=Most%20Downloaded&period=AllTime" },
  { label: "評価の高いモデル（Illustrious）", note: "評価順の Checkpoint", q: "types=Checkpoint&baseModels=Illustrious&sort=Highest%20Rated&period=AllTime" },
];

/** 右の欄に出すもの: ページの品物か、ページで押したもの */
type Focus = { kind: "civitai"; item: CivitaiItem } | { kind: "hf"; repo: string; file: string | null };

const PANEL_MIN = 320;
const PANEL_MAX = 680;
const clampWidth = (w: number) => Math.round(Math.max(PANEL_MIN, Math.min(PANEL_MAX, w)));

export function SiteScreen({ active, settings, downloads, refJobs, moves, request, onUse, onSaveRefs, onToggle, onClearDone, onOpenSettings }: Props) {
  const base = (settings.civitai_base || "https://civitai.red").replace(/\/+$/, "");
  const hasComfyDir = settings.comfy_dir.trim() !== "";
  const hasArchive = settings.model_archive_dir.trim() !== "";
  const tauri = inTauri();
  const overlayOpen = useOverlayOpen();
  // 作例のビュワーを開いている間も、サイト（別の WebView で、Kiln の画面の上に重なる）を隠す
  const viewerOpen = useRefViewerOpen();
  const visible = active && !overlayOpen && !viewerOpen && tauri;

  const [site, setSite] = useState(() => (SITES.some((s) => s.id === memory.site()) ? memory.site() : "civitai"));
  const def = SITES.find((s) => s.id === site) ?? SITES[0];
  const [page, setPage] = useState<{ url: string; title: string }>({ url: "", title: "" });
  const [address, setAddress] = useState("");
  const editingAddress = useRef(false);
  const [panelOpen, setPanelOpen] = useState(memory.panelOpen);
  const [panelWidth, setPanelWidth] = useState(() => clampWidth(memory.panelWidth()));
  const [panel, setPanel] = useState<SitePanel>("page");
  const [focus, setFocus] = useState<Focus | null>(null);
  const [result, setResult] = useState<{ key: string; data: ImportResult | null; error: string | null } | null>(null);
  const [local, setLocal] = useState<LocalModel[]>([]);
  const [error, setError] = useState<string | null>(null);
  // 押されて、ダウンロードを頼む前・頼めなかったモデル
  const [pending, setPending] = useState<Set<number>>(new Set());
  const [failed, setFailed] = useState<Set<number>>(new Set());
  // 作例に保存済みの画像（見えた画像だけを Kiln に聞く）
  const saved = useRef<Set<number>>(new Set());
  const checked = useRef<Set<number>>(new Set());
  const [savedTick, setSavedTick] = useState(0);
  const resultCache = useRef(new Map<string, ImportResult>());
  // 「もう一度読み込む」を押した回数（覚えた結果を使わずに取り直す）
  const [reloadTick, setReloadTick] = useState(0);

  const slot = useRef<HTMLDivElement>(null);
  const created = useRef(new Set<string>());
  // 見せるときに開くページ（サイトを切り替える前に頼まれたもの）
  const nextUrl = useRef<{ site: string; url: string } | null>(null);
  const [showTick, setShowTick] = useState(0);
  const lastBounds = useRef("");
  const lastPush = useRef("");
  // サイトへの命令（見せる・隠す・移る・位置）は、頼んだ順に 1 つずつ（見せる途中で隠すと、隠したあとに見えてしまう）
  const chain = useRef<Promise<unknown>>(Promise.resolve());
  const run = useCallback(<T,>(f: () => Promise<T>): Promise<T> => {
    const p = chain.current.then(f, f);
    chain.current = p.catch(() => {});
    return p;
  }, []);

  // ---- 手持ち（ON・OFF）----

  const loadLocal = useCallback(() => {
    if (!tauri || !hasComfyDir) return;
    Promise.all([api.localModels(), api.archivedModels().catch(() => [] as LocalModel[])])
      .then(([on, off]) => {
        setLocal([...on, ...off]);
        resultCache.current.clear();
      })
      .catch(() => {});
  }, [tauri, hasComfyDir]);
  const finishedCount = downloads.filter((d) => d.state === "done").length + moves.filter((m) => m.state === "done").length;
  useEffect(() => {
    if (active) loadLocal();
  }, [active, finishedCount, loadLocal]);
  const index = useMemo(() => localIndex(local), [local]);

  // ---- 作例に保存済みか ----

  const ensureKnown = useCallback(
    (ids: number[]) => {
      const unknown = ids.filter((id) => !checked.current.has(id));
      if (unknown.length === 0 || !tauri) return;
      unknown.forEach((id) => checked.current.add(id));
      api
        .refsSavedIds(unknown.map(String))
        .then((list) => {
          if (list.length === 0) return;
          list.forEach((id) => saved.current.add(Number(id)));
          setSavedTick((n) => n + 1);
        })
        .catch(() => unknown.forEach((id) => checked.current.delete(id)));
    },
    [tauri],
  );
  // 保存が進んだら、保存済みに足す
  useEffect(() => {
    let added = false;
    for (const j of refJobs)
      for (const id of j.savedIds)
        if (!saved.current.has(id)) {
          saved.current.add(id);
          added = true;
        }
    if (added) setSavedTick((n) => n + 1);
  }, [refJobs]);
  // 窯出しの作例で消したかもしれないので、画面を開き直したら聞き直す
  useEffect(() => {
    if (!active) return;
    saved.current = new Set();
    checked.current = new Set();
    setSavedTick((n) => n + 1);
  }, [active]);

  // ---- 枠の位置（サイトを重ねる場所）----

  const bounds = useCallback((): SiteBounds => {
    const r = slot.current?.getBoundingClientRect();
    return r ? { x: Math.round(r.left), y: Math.round(r.top), width: Math.round(r.width), height: Math.round(r.height) } : { x: 0, y: 0, width: 0, height: 0 };
  }, []);

  const measure = useCallback(() => {
    if (!visible || !created.current.has(site)) return;
    const b = bounds();
    const key = JSON.stringify(b);
    if (key === lastBounds.current) return;
    lastBounds.current = key;
    run(() => api.siteBounds(site, b)).catch(() => {});
  }, [visible, site, bounds, run]);

  useLayoutEffect(() => {
    measure();
  });

  useEffect(() => {
    const el = slot.current;
    if (!el) return;
    const ro = new ResizeObserver(() => measure());
    ro.observe(el);
    window.addEventListener("resize", measure);
    return () => {
      ro.disconnect();
      window.removeEventListener("resize", measure);
    };
  }, [measure]);

  // ---- ページを開く ----

  const openUrl = useCallback(
    (url: string) => {
      const target = siteOfUrl(url)?.id ?? site;
      if (target === site && visible && created.current.has(site)) {
        run(() => api.siteNavigate(site, url)).catch((e) => toast(String(e), "bad"));
        return;
      }
      // 見せるときに開く
      nextUrl.current = { site: target, url };
      if (target !== site) {
        setSite(target);
        memory.setSite(target);
        setFocus(null);
        setPage({ url, title: "" });
      } else setShowTick((n) => n + 1);
    },
    [site, visible, run],
  );

  function switchSite(id: string) {
    if (id === site) return;
    setSite(id);
    memory.setSite(id);
    setFocus(null);
    setPage({ url: memory.urls()[id] ?? "", title: "" });
  }

  // ほかの画面から頼まれたこと（見せるより先に、開くページを決めておく）
  useEffect(() => {
    if (!request) return;
    if (request.panel) {
      setPanel(request.panel);
      setPanelOpen(true);
    }
    if (request.url) openUrl(request.url);
  }, [request?.nonce]);

  // 見せる・隠す
  useEffect(() => {
    if (!tauri) return;
    if (!visible) {
      run(() => api.siteHide()).catch(() => {});
      lastBounds.current = "";
      return;
    }
    const b = bounds();
    let url: string | null = null;
    if (nextUrl.current?.site === site) {
      url = nextUrl.current.url;
      nextUrl.current = null;
    } else if (!created.current.has(site)) url = memory.urls()[site] || def.home(base);
    lastBounds.current = JSON.stringify(b);
    lastPush.current = "";
    run(() => api.siteShow(site, url, b))
      .then(() => {
        created.current.add(site);
        setError(null);
        // 作っている間に枠が動いたかもしれない
        lastBounds.current = "";
        measure();
      })
      .catch((e) => setError(String(e)));
  }, [visible, site, showTick]);

  // ---- ページで押されたもの ----

  const startModel = useCallback(
    async (modelId: number | null, load: () => Promise<ImportResult>) => {
      if (modelId != null) setPending((cur) => new Set(cur).add(modelId));
      try {
        const r = await load();
        if (r.kind !== "model") throw new Error("モデルではありませんでした");
        const item: CivitaiItem = { kind: "model", id: r.model.id, versionId: r.versionId };
        resultCache.current.set(itemKey(item), r);
        setFocus({ kind: "civitai", item });
        setPanel("page");
        const vid = String(r.versionId);
        const version = r.model.versions.find((v) => v.id === r.versionId);
        const name = `${r.model.name}${version ? `（${version.name}）` : ""}`;
        if (r.installed[vid]) toast(`「${name}」は手持ちにあります`, "info");
        else if (r.archived[vid]) {
          toast(`「${name}」は退避中（OFF）です。右の欄の「ON にする」で ComfyUI に戻せます`, "info");
          setPanelOpen(true);
        } else {
          await api.civitaiDownload(r.model, r.versionId);
          toast(`「${name}」のダウンロードを始めました`, "good");
        }
        setFailed((cur) => {
          const next = new Set(cur);
          next.delete(r.model.id);
          return next;
        });
      } catch (e) {
        if (modelId != null) setFailed((cur) => new Set(cur).add(modelId));
        toast(String(e instanceof Error ? e.message : e), "bad");
      } finally {
        if (modelId != null)
          setPending((cur) => {
            const next = new Set(cur);
            next.delete(modelId);
            return next;
          });
      }
    },
    [],
  );

  const handleAction = useCallback(
    (a: SiteAction) => {
      if (a.t === "model") {
        if (index.on.has(a.id) || index.off.has(a.id)) {
          // 手持ち・退避中のモデルは、右の欄で見せる
          setFocus({ kind: "civitai", item: { kind: "model", id: a.id, versionId: a.v } });
          setPanel("page");
          setPanelOpen(true);
          return;
        }
        startModel(a.id, () => api.civitaiImport(`${base}/models/${a.id}${a.v ? `?modelVersionId=${a.v}` : ""}`));
      } else if (a.t === "version") {
        startModel(null, () => api.civitaiImportVersion(a.id));
      } else if (a.t === "image") {
        // サイトの画像のボタンは「1 枚保存」と「投稿ごと」の 2 つ。押したほうで保存する
        onSaveRefs({ imageIds: [a.id], wholePost: a.whole === true });
      } else if (a.t === "hf") {
        setFocus({ kind: "hf", repo: a.repo, file: a.path });
        setPanel("page");
        setPanelOpen(true);
        toast("右の欄で種類を選んで「ダウンロードして配置」を押してください", "info");
      } else if (a.t === "go") {
        run(() => api.siteGo(site, a.action)).catch(() => {});
      } else if (a.t === "external") {
        // 外のブラウザで開くのは http・https だけ
        if (/^https?:\/\//i.test(a.url)) openExternal(a.url).catch((e) => toast(String(e), "bad"));
      } else if (a.t === "prompt") {
        onUse({ body: a.text, label: "サイトで選んだ文字" });
      } else if (a.t === "paste") {
        api.sitePaste(site).catch((e) => toast(String(e), "info"));
      } else if (a.t === "search") {
        const civitai = SITES.find((s) => s.id === "civitai");
        if (civitai?.search) openUrl(civitai.search(base, a.text));
      }
    },
    [index, base, startModel, onSaveRefs, run, site, onUse, openUrl],
  );

  // サイトのダウンロード（サイトのボタン）を Kiln が引き取ったもの
  const handleRef = useRef(handleAction);
  handleRef.current = handleAction;
  useEffect(
    () =>
      onEvent<SiteDownload>("site-download", (d) => {
        if (d.kind === "civitaiVersion") handleRef.current({ t: "version", id: d.versionId });
        else handleRef.current({ t: "hf", repo: d.repo, path: d.path });
      }),
    [],
  );

  // ---- ページを見張る（URL・押されたボタン）と、ボタンの状態を渡す ----

  const latest = useRef({ handleAction, ensureKnown, downloads, refJobs, pending, failed, index });
  latest.current = { handleAction, ensureKnown, downloads, refJobs, pending, failed, index };

  useEffect(() => {
    if (!visible) return;
    let alive = true;
    let timer = 0;
    const tick = async () => {
      let p: SitePage | null = null;
      try {
        p = await api.sitePoll(site);
      } catch {
        p = null;
      }
      if (!alive) return;
      if (p) {
        const L = latest.current;
        if (p.url && p.url !== "about:blank") {
          setPage((cur) => (cur.url === p!.url && cur.title === p!.title ? cur : { url: p!.url, title: p!.title }));
          if (!editingAddress.current) setAddress(p.url);
          const urls = memory.urls();
          if (urls[site] !== p.url) memory.setUrls({ ...urls, [site]: p.url });
        }
        p.actions.forEach((a) => L.handleAction(a));
        const imageIds = p.keys.filter((k) => k.startsWith("i:")).map((k) => Number(k.slice(2)));
        if (imageIds.length) L.ensureKnown(imageIds);
        const states = buttonStates(p.keys, {
          ...L.index,
          downloads: L.downloads,
          pendingModels: L.pending,
          failedModels: L.failed,
          saved: saved.current,
          refJobs: L.refJobs,
        });
        const json = JSON.stringify(states);
        // 押されたボタンは、ページの側で「待機中」にしているので、変わっていなくても渡し直す
        if (json !== lastPush.current || p.actions.length > 0) {
          lastPush.current = json;
          run(() => api.sitePush(site, states)).catch(() => {});
        }
      }
      timer = window.setTimeout(tick, 400);
    };
    tick();
    return () => {
      alive = false;
      clearTimeout(timer);
    };
  }, [visible, site, run]);

  // ---- 右の欄の中身 ----

  const pageFocus: Focus | null = (() => {
    const c = civitaiItem(page.url);
    if (c) return { kind: "civitai", item: c };
    const h = hfRepoOf(page.url);
    if (h) return { kind: "hf", repo: h.repo, file: h.file };
    return null;
  })();
  // ページを移ったら、押したものではなくページの品物を見せる
  const lastUrl = useRef(page.url);
  useEffect(() => {
    if (lastUrl.current !== page.url) {
      lastUrl.current = page.url;
      setFocus(null);
    }
  }, [page.url]);
  const shown = focus ?? pageFocus;
  const shownKey = shown?.kind === "civitai" ? itemKey(shown.item) : null;

  useEffect(() => {
    if (!shown || shown.kind !== "civitai" || !shownKey || !tauri) return;
    const cached = resultCache.current.get(shownKey);
    if (cached) {
      setResult({ key: shownKey, data: cached, error: null });
      return;
    }
    let alive = true;
    setResult({ key: shownKey, data: null, error: null });
    const it = shown.item;
    const url =
      it.kind === "model" ? `${base}/models/${it.id}${it.versionId ? `?modelVersionId=${it.versionId}` : ""}` : it.kind === "image" ? `${base}/images/${it.id}` : `${base}/posts/${it.id}`;
    api
      .civitaiImport(url)
      .then((r) => {
        if (!alive) return;
        resultCache.current.set(shownKey, r);
        setResult({ key: shownKey, data: r, error: null });
        if (r.kind === "post") ensureKnown(r.images.map((g) => g.imageId));
        if (r.kind === "image") ensureKnown([r.image.imageId]);
      })
      .catch((e) => alive && setResult({ key: shownKey, data: null, error: String(e) }));
    return () => {
      alive = false;
    };
  }, [shownKey, base, tauri, local, reloadTick]);

  /** 右の欄の中身を Civitai から取り直す */
  const reloadShown = () => {
    if (shownKey) resultCache.current.delete(shownKey);
    setReloadTick((n) => n + 1);
  };

  const ctx: PanelCtx = {
    base,
    hasComfyDir,
    hasArchive,
    downloads,
    refJobs,
    saved: saved.current,
    onUse,
    onOpenUrl: openUrl,
    onSaveRefs,
    onToggle,
    onSeen: ensureKnown,
    onReload: reloadShown,
    pageModelId: (() => {
      const c = civitaiItem(page.url);
      return c?.kind === "model" ? c.id : null;
    })(),
  };
  void savedTick;

  // ---- 右の欄の幅 ----

  const drag = useRef<{ x: number; w: number } | null>(null);
  function onDragStart(e: ReactPointerEvent<HTMLDivElement>) {
    drag.current = { x: e.clientX, w: panelWidth };
    e.currentTarget.setPointerCapture(e.pointerId);
  }
  function onDragMove(e: ReactPointerEvent<HTMLDivElement>) {
    if (!drag.current) return;
    setPanelWidth(clampWidth(drag.current.w + (drag.current.x - e.clientX)));
  }
  function onDragEnd() {
    if (!drag.current) return;
    drag.current = null;
    memory.setPanelWidth(panelWidth);
  }
  function onDragKey(e: ReactKeyboardEvent<HTMLDivElement>) {
    const step = e.key === "ArrowLeft" ? 24 : e.key === "ArrowRight" ? -24 : 0;
    if (!step) return;
    e.preventDefault();
    const w = clampWidth(panelWidth + step);
    setPanelWidth(w);
    memory.setPanelWidth(w);
  }
  function togglePanel() {
    setPanelOpen((v) => {
      memory.setPanelOpen(!v);
      return !v;
    });
  }

  function submitAddress(e: FormEvent) {
    e.preventDefault();
    const raw = address.trim();
    if (!raw) return;
    // URL でなければ、そのサイトで探す（探すページが分かっているサイトだけ）
    const looksUrl = /^(https?:\/\/)?[\w-]+(\.[\w-]+)+(\/|$)/i.test(raw);
    if (!looksUrl && !def.search) {
      // 入れた言葉は残して、直せるようにする
      toast(`${def.name}では、ページの中の検索欄で探してください（アドレス欄には URL を入れます）`, "info");
      return;
    }
    editingAddress.current = false;
    openUrl(looksUrl ? raw : def.search!(base, raw));
  }

  const live = [...downloads, ...refJobs, ...moves].filter(isLive);
  const toasts = useToasts();
  const lastToast = toasts.length ? toasts[toasts.length - 1] : null;
  const liveText = [
    downloads.filter(isLive).length ? `ダウンロード ${downloads.filter(isLive).length}` : null,
    refJobs.filter(isLive).length ? `作例の保存 ${refJobs.filter(isLive).length}` : null,
    moves.filter(isLive).length ? `移動 ${moves.filter(isLive).length}` : null,
  ]
    .filter(Boolean)
    .join("・");

  return (
    <div className="site-screen">
      <div className="site-top">
        <div className="site-tabs" role="tablist" aria-label="サイト">
          {SITES.map((s) => (
            <button key={s.id} type="button" role="tab" aria-selected={s.id === site} title={s.note} onClick={() => switchSite(s.id)}>
              {s.name}
            </button>
          ))}
        </div>
        <form className="site-nav" onSubmit={submitAddress}>
          <button type="button" className="nav-btn" title="戻る" aria-label="戻る" onClick={() => run(() => api.siteGo(site, "back")).catch(() => {})}>
            <Icon name="back" />
          </button>
          <button type="button" className="nav-btn" title="進む" aria-label="進む" onClick={() => run(() => api.siteGo(site, "forward")).catch(() => {})}>
            <Icon name="forward" />
          </button>
          <button type="button" className="nav-btn" title="読み直す" aria-label="読み直す" onClick={() => run(() => api.siteGo(site, "reload")).catch(() => {})}>
            <Icon name="reload" />
          </button>
          <label htmlFor="site-address" className="visually-hidden">
            URL・探す言葉
          </label>
          <input
            id="site-address"
            className="input site-address"
            value={address}
            placeholder={def.search ? `URL か、${def.name}で探す言葉` : "URL"}
            title={page.title}
            spellCheck={false}
            onFocus={(e) => {
              editingAddress.current = true;
              e.currentTarget.select();
            }}
            onBlur={() => {
              editingAddress.current = false;
              setAddress(page.url);
            }}
            onChange={(e) => setAddress(e.target.value)}
          />
          <button type="button" className="nav-btn" title="既定のブラウザで開く" aria-label="既定のブラウザで開く" disabled={!page.url} onClick={() => openExternal(page.url).catch((e) => toast(String(e), "bad"))}>
            <Icon name="external" />
          </button>
          <button type="button" className={`nav-btn${panelOpen ? " on" : ""}`} title={panelOpen ? "右の欄を閉じる" : "右の欄を開く"} aria-label="右の欄" aria-pressed={panelOpen} onClick={togglePanel}>
            <Icon name="panel" />
          </button>
        </form>
      </div>

      <div className="site-body">
        <div className="site-slot" ref={slot}>
          {!tauri ? (
            <p className="muted">サイトは Kiln のアプリの中で表示されます（ブラウザでの表示では出ません）。</p>
          ) : error ? (
            <p className="error">{error}</p>
          ) : (
            <p className="muted">{active && overlayOpen ? "ダイアログを閉じると、サイトに戻ります。" : "読み込んでいます…"}</p>
          )}
        </div>
        {panelOpen && (
          <>
            <div
              className="site-resizer"
              role="separator"
              aria-orientation="vertical"
              aria-label="右の欄の幅"
              aria-valuemin={PANEL_MIN}
              aria-valuemax={PANEL_MAX}
              aria-valuenow={panelWidth}
              tabIndex={0}
              onPointerDown={onDragStart}
              onPointerMove={onDragMove}
              onPointerUp={onDragEnd}
              onLostPointerCapture={onDragEnd}
              onKeyDown={onDragKey}
            />
            <aside className="site-side" style={{ width: `min(${panelWidth}px, 46%)` }} aria-label="右の欄">
              <div className="side-tabs" role="tablist" aria-label="右の欄">
                <button type="button" role="tab" aria-selected={panel === "page"} onClick={() => setPanel("page")}>
                  このページ
                </button>
                <button type="button" role="tab" aria-selected={panel === "saved"} onClick={() => setPanel("saved")}>
                  保存したもの
                </button>
                <button type="button" role="tab" aria-selected={panel === "activity"} onClick={() => setPanel("activity")}>
                  進み具合{live.length > 0 && <span className="tab-count">{live.length}</span>}
                </button>
              </div>
              <div className="side-body">
                {panel === "activity" ? (
                  <ActivityList downloads={downloads} refJobs={refJobs} moves={moves} onClearDone={onClearDone} />
                ) : panel === "saved" ? (
                  <SavedPanel
                    hasComfyDir={hasComfyDir}
                    hasArchive={hasArchive}
                    saved={saved.current}
                    onSaveRefs={onSaveRefs}
                    onOpenSettings={onOpenSettings}
                    onOpenUrl={openUrl}
                    base={base}
                  />
                ) : shown?.kind === "hf" ? (
                  <HfRepoView repo={shown.repo} focus={shown.file} hasComfyDir={hasComfyDir} downloads={downloads} hfOn={index.hfOn} hfOff={index.hfOff} />
                ) : shown?.kind === "civitai" && result?.key === shownKey ? (
                  result.data ? (
                    <CivitaiView result={result.data} ctx={ctx} />
                  ) : result.error ? (
                    <div className="side-error">
                      <p className="error">{result.error}</p>
                      <button type="button" className="btn small" onClick={reloadShown}>
                        もう一度読み込む
                      </button>
                    </div>
                  ) : (
                    <p className="muted" style={{ margin: 0 }}>
                      読み込んでいます…
                    </p>
                  )
                ) : (
                  <SiteGuide siteId={site} onOpenUrl={openUrl} onSaved={() => setPanel("saved")} base={base} />
                )}
              </div>
            </aside>
          </>
        )}
      </div>

      <div className={`site-status${lastToast ? ` ${lastToast.kind}` : ""}`} role="status" aria-live="polite">
        {lastToast ? (
          <>
            <span className="toast-dot" aria-hidden="true" />
            <span className="site-status-text" title={lastToast.message}>
              {lastToast.message}
            </span>
            <button type="button" className="toast-close" aria-label="お知らせを閉じる" onClick={() => dismissToast(lastToast.id)}>
              ×
            </button>
          </>
        ) : (
          <span className="site-status-text muted">{liveText ? `進めているもの: ${liveText}` : def.note}</span>
        )}
        {liveText && lastToast && <span className="muted site-status-live">{liveText}</span>}
        {live.length > 0 && (
          <button
            type="button"
            className="btn small"
            onClick={() => {
              setPanel("activity");
              setPanelOpen(true);
            }}
          >
            進み具合
          </button>
        )}
      </div>
    </div>
  );
}

/** 品物のページではないとき: 使い方と、おすすめの探し方 */
function SiteGuide({ siteId, onOpenUrl, onSaved, base }: { siteId: string; onOpenUrl: (url: string) => void; onSaved: () => void; base: string }) {
  const def = SITES.find((s) => s.id === siteId) ?? SITES[0];
  return (
    <section className="side-sec" aria-label="使い方">
      <h3 className="side-title">{def.name}</h3>
      <p className="muted" style={{ margin: 0 }}>
        {def.note}
      </p>
      {siteId === "civitai" && (
        <>
          <ul className="guide-list">
            <li>
              サムネイルの右上の <strong className="text">DL</strong> で、モデルを ComfyUI に配置します（手持ちなら「手持ち」、退避中なら「OFF」と出ます）。
            </li>
            <li>
              画像・動画の <strong className="text">保存</strong> の「1 枚保存」でその 1 枚を、「投稿ごと」でその投稿の画像・動画をまるごと（投稿者の名前・アイコンも）、プロンプト・設定ごと作例に保存します。右の欄にも同じ 2 つのボタンがあります。
            </li>
            <li>モデル・画像・投稿のページを開くと、ここに中身（版・作例・使われたモデル）が出ます。</li>
          </ul>
          <h4 className="side-h4">おすすめ</h4>
          <div className="pick-list">
            {PICKS.map((p) => (
              <button key={p.label} type="button" className="btn small" title={p.note} onClick={() => onOpenUrl(`${base}/models?${p.q}`)}>
                {p.label}
              </button>
            ))}
          </div>
          <div className="pick-list">
            <button type="button" className="btn" onClick={onSaved}>
              アカウントの保存したものを読み込む
            </button>
            <button type="button" className="btn" onClick={() => openRefViewer()} title="Kiln に保存した作例を、ビュワーで見ます">
              保存した作例を見る
            </button>
          </div>
        </>
      )}
      {siteId === "hf" && (
        <ul className="guide-list">
          <li>リポジトリのページを開くと、ここにモデルのファイルの一覧が出ます。</li>
          <li>「Files」の一覧では、モデルのファイルの横の「Kiln で配置」を押すと、ここで種類を選んで配置できます。</li>
        </ul>
      )}
      <p className="muted" style={{ margin: 0 }}>
        {ADULT_NOTE}
      </p>
    </section>
  );
}
