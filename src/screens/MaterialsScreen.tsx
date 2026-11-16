// 素材画面: 手持ちのモデル・LoRA の一覧と照合、Civitai と Hugging Face での検索・ダウンロード・自動配置。
import { CivitaiImportPanel } from "../components/CivitaiImportPanel";
import { HfPanel } from "../components/HfPanel";
import { openMenu, toast } from "../components/Overlay";
import { PageHeader } from "../components/PageHeader";
import { useCallback, useEffect, useState, type MouseEvent as ReactMouseEvent } from "react";
import { revealItemInDir } from "@tauri-apps/plugin-opener";
import {
  api,
  formatBytes,
  mainFile,
  MODEL_BASES,
  MODEL_KINDS,
  type CivitaiModel,
  type DownloadUpdate,
  type FirePreset,
  type LocalModel,
  type SearchQuery,
} from "../lib/api";

interface Props {
  downloads: DownloadUpdate[];
  hasComfyDir: boolean;
  onUse: (preset: FirePreset) => void;
  onOpenSettings: () => void;
  /** Civitai のウィンドウの「Kiln に取り込む」で届いたページ */
  importRequest: { url: string; nonce: number } | null;
}

const KINDS = [{ value: "", label: "すべて" }, ...MODEL_KINDS];
const SORTS = [
  { value: "Most Downloaded", label: "ダウンロード数" },
  { value: "Highest Rated", label: "評価" },
  { value: "Newest", label: "新しい順" },
];

/** おすすめの探し方。押すとその条件で検索する */
const PICKS: { label: string; note: string; q: Omit<SearchQuery, "cursor" | "nsfw"> }[] = [
  {
    label: "NSFW対応モデル（Illustrious）",
    note: "裸も出せる人気の Checkpoint",
    q: { query: "", kind: "Checkpoint", baseModel: "Illustrious", sort: "Most Downloaded" },
  },
  {
    label: "NSFW対応モデル（Pony）",
    note: "Pony 系の人気 Checkpoint",
    q: { query: "", kind: "Checkpoint", baseModel: "Pony", sort: "Most Downloaded" },
  },
  {
    label: "NSFW対応モデル（SDXL・写実）",
    note: "Lustify など写真寄りの Checkpoint",
    q: { query: "", kind: "Checkpoint", baseModel: "SDXL 1.0", sort: "Most Downloaded" },
  },
  {
    label: "NSFW の LoRA（Illustrious）",
    note: "体型・ポーズなどを足す LoRA",
    q: { query: "", kind: "LORA", baseModel: "Illustrious", sort: "Most Downloaded" },
  },
  {
    label: "評価の高いモデル（Illustrious）",
    note: "評価順の Checkpoint",
    q: { query: "", kind: "Checkpoint", baseModel: "Illustrious", sort: "Highest Rated" },
  },
];

const KIND_LABEL: Record<string, string> = {
  Checkpoint: "モデル（Checkpoint）",
  LORA: "LoRA",
  VAE: "VAE",
  TextualInversion: "Embedding",
  Upscaler: "アップスケーラー",
  Controlnet: "ControlNet",
};

/** 種類ごとにまとめる（Checkpoint・LoRA を先に） */
function groupByKind(list: LocalModel[]): [string, LocalModel[]][] {
  const order = Object.keys(KIND_LABEL);
  const map = new Map<string, LocalModel[]>();
  for (const m of list) map.set(m.kind, [...(map.get(m.kind) ?? []), m]);
  const rank = (k: string) => (order.indexOf(k) < 0 ? order.length : order.indexOf(k));
  return [...map.entries()].sort((x, y) => rank(x[0]) - rank(y[0]));
}

type Tab = "local" | "import" | "civitai" | "hf";
const TAB_KEY = "kiln.materials.tab";

/** 前に開いていたタブ（この端末に覚えておく） */
function loadTab(): Tab {
  try {
    const v = localStorage.getItem(TAB_KEY);
    return v === "local" || v === "import" || v === "hf" ? v : "civitai";
  } catch {
    return "civitai";
  }
}

export function MaterialsScreen({ downloads, hasComfyDir, onUse, onOpenSettings, importRequest }: Props) {
  const [tab, setTabState] = useState<Tab>(() => (importRequest ? "import" : loadTab()));
  function setTab(t: Tab) {
    setTabState(t);
    try {
      localStorage.setItem(TAB_KEY, t);
    } catch {
      // 覚えられなくても切り替えはできる
    }
  }
  // Civitai のウィンドウから届いたら、取り込みのタブを開く
  useEffect(() => {
    if (importRequest) setTab("import");
  }, [importRequest]);
  const [query, setQuery] = useState<SearchQuery>({ query: "", kind: "LORA", baseModel: "Illustrious", sort: "Most Downloaded", cursor: null, nsfw: true });
  const [results, setResults] = useState<CivitaiModel[]>([]);
  const [next, setNext] = useState<string | null>(null);
  const [versionOf, setVersionOf] = useState<Record<number, number>>({});
  const [searching, setSearching] = useState(false);
  const [local, setLocal] = useState<LocalModel[]>([]);
  const [identifying, setIdentifying] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  async function search(cursor: string | null, q: SearchQuery = query) {
    setSearching(true);
    setError(null);
    try {
      const page = await api.civitaiSearch({ ...q, cursor });
      setResults((cur) => (cursor ? [...cur, ...page.items] : page.items));
      setNext(page.nextCursor);
    } catch (e) {
      setError(String(e));
    } finally {
      setSearching(false);
    }
  }

  const loadLocal = useCallback(() => {
    api
      .localModels()
      .then((l) => {
        setLocal(l);
        setError(null);
      })
      .catch((e) => setError(String(e)));
  }, []);

  useEffect(() => {
    if (tab === "local" && hasComfyDir) loadLocal();
  }, [tab, hasComfyDir, loadLocal]);

  // ダウンロードが終わったら手持ちを読み直す
  const doneCount = downloads.filter((d) => d.state === "done").length;
  useEffect(() => {
    if (tab === "local" && hasComfyDir && doneCount > 0) loadLocal();
  }, [doneCount, tab, hasComfyDir, loadLocal]);

  async function download(m: CivitaiModel) {
    const vid = versionOf[m.id] ?? m.versions[0]?.id;
    if (vid == null) return;
    setError(null);
    try {
      await api.civitaiDownload(m, vid);
    } catch (e) {
      setError(String(e));
    }
  }

  async function identify(m: LocalModel) {
    setIdentifying(m.path);
    setError(null);
    try {
      const found = await api.identifyModel(m.path);
      if (!found) setError(`「${m.name}」は Civitai で見つかりませんでした`);
      loadLocal();
    } catch (e) {
      setError(String(e));
    } finally {
      setIdentifying(null);
    }
  }

  function use(m: LocalModel) {
    if (m.kind === "Checkpoint") onUse({ checkpoint: m.name });
    else if (m.kind === "LORA") onUse({ addLora: { name: m.name, triggerWords: m.sidecar?.trainedWords ?? [] } });
  }

  /** 手持ちの素材の右クリックメニュー */
  function modelMenu(e: ReactMouseEvent, m: LocalModel) {
    const file = m.name.split(/[\\/]/).pop() ?? m.name;
    openMenu(e, [
      { label: "この素材で焼く", onSelect: () => use(m), disabled: m.kind !== "Checkpoint" && m.kind !== "LORA" },
      { label: m.sidecar ? "Civitai でもう一度照合する" : "照合する", onSelect: () => identify(m), disabled: identifying !== null },
      "separator",
      { label: "エクスプローラーで表示", onSelect: () => revealItemInDir(m.path).catch((err) => setError(`エクスプローラーで開けませんでした: ${String(err)}`)) },
      {
        label: "ファイル名をコピー",
        onSelect: () =>
          navigator.clipboard
            .writeText(file)
            .then(() => toast("ファイル名をコピーしました", "good"))
            .catch((err) => setError(`コピーできませんでした: ${String(err)}`)),
      },
    ]);
  }

  const set = (p: Partial<SearchQuery>) => setQuery((q) => ({ ...q, ...p }));
  const active = downloads.filter((d) => d.state === "waiting" || d.state === "downloading");

  return (
    <>
      <PageHeader title="素材" note="モデル・LoRA" />
      <div className="tabs" role="tablist" aria-label="素材の表示">
        <button type="button" role="tab" aria-selected={tab === "local"} onClick={() => setTab("local")}>
          手持ち {local.length > 0 ? local.length : ""}
        </button>
        <button type="button" role="tab" aria-selected={tab === "import"} onClick={() => setTab("import")}>
          Civitaiから取り込む
        </button>
        <button type="button" role="tab" aria-selected={tab === "civitai"} onClick={() => setTab("civitai")}>
          Civitaiで探す
        </button>
        <button type="button" role="tab" aria-selected={tab === "hf"} onClick={() => setTab("hf")}>
          Hugging Faceで探す
        </button>
      </div>

      {!hasComfyDir && (
        <section className="card">
          <h2>ComfyUI のインストール先が未設定です</h2>
          <p className="muted" style={{ margin: 0 }}>
            手持ちの一覧とダウンロードした素材の自動配置には、ComfyUI のフォルダ（models を含むフォルダ）の指定が必要です。
          </p>
          <div>
            <button type="button" className="btn" onClick={onOpenSettings}>
              設定を開く
            </button>
          </div>
        </section>
      )}
      {error && <p className="error">{error}</p>}

      <div className="columns">
        <div className="col-main" style={downloads.length === 0 ? { flexBasis: "100%" } : undefined}>
          {tab === "hf" ? (
            <HfPanel hasComfyDir={hasComfyDir} />
          ) : tab === "import" ? (
            <CivitaiImportPanel request={importRequest} downloads={downloads} hasComfyDir={hasComfyDir} onUse={onUse} />
          ) : tab === "civitai" ? (
            <>
              <form
                className="card"
                onSubmit={(e) => {
                  e.preventDefault();
                  search(null);
                }}
              >
                <div style={{ display: "flex", gap: 10, flexWrap: "wrap", alignItems: "flex-end" }}>
                  <div className="field" style={{ flex: "1 1 220px" }}>
                    <label htmlFor="cq">キーワード</label>
                    <input id="cq" className="input" type="search" value={query.query} onChange={(e) => set({ query: e.target.value })} />
                  </div>
                  <div className="field">
                    <label htmlFor="ck">種類</label>
                    <select id="ck" className="select" value={query.kind} onChange={(e) => set({ kind: e.target.value })}>
                      {KINDS.map((k) => (
                        <option key={k.value} value={k.value}>
                          {k.label}
                        </option>
                      ))}
                    </select>
                  </div>
                  <div className="field">
                    <label htmlFor="cb">ベース</label>
                    <select id="cb" className="select" value={query.baseModel} onChange={(e) => set({ baseModel: e.target.value })}>
                      {MODEL_BASES.map((b) => (
                        <option key={b} value={b}>
                          {b || "すべて"}
                        </option>
                      ))}
                    </select>
                  </div>
                  <div className="field">
                    <label htmlFor="cs">並び順</label>
                    <select id="cs" className="select" value={query.sort} onChange={(e) => set({ sort: e.target.value })}>
                      {SORTS.map((s) => (
                        <option key={s.value} value={s.value}>
                          {s.label}
                        </option>
                      ))}
                    </select>
                  </div>
                  <label style={{ display: "flex", alignItems: "center", gap: 6, minHeight: 40 }}>
                    <input type="checkbox" checked={query.nsfw} onChange={(e) => set({ nsfw: e.target.checked })} />
                    NSFW も含める
                  </label>
                  <button type="submit" className="btn primary" disabled={searching}>
                    {searching ? "検索中…" : "検索"}
                  </button>
                </div>
                <div style={{ display: "flex", flexDirection: "column", gap: 6 }}>
                  <span className="muted">おすすめ</span>
                  <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
                    {PICKS.map((p) => (
                      <button
                        key={p.label}
                        type="button"
                        className="btn"
                        title={p.note}
                        disabled={searching}
                        onClick={() => {
                          const q = { ...p.q, cursor: null, nsfw: query.nsfw };
                          setQuery(q);
                          search(null, q);
                        }}
                      >
                        {p.label}
                      </button>
                    ))}
                  </div>
                </div>
              </form>

              <div className="tile-grid" style={{ gridTemplateColumns: "repeat(auto-fill, minmax(230px, 1fr))" }}>
                {results.map((m) => {
                  const v = m.versions.find((x) => x.id === versionOf[m.id]) ?? m.versions[0];
                  const f = v ? mainFile(v) : undefined;
                  const safe = f ? f.format === "SafeTensor" || f.name.toLowerCase().endsWith(".safetensors") : false;
                  return (
                    <article key={m.id} className="card" style={{ padding: 0, overflow: "hidden", gap: 0 }}>
                      {v?.previewUrl ? (
                        <img src={v.previewUrl} alt="" loading="lazy" style={{ width: "100%", aspectRatio: "4 / 3", objectFit: "cover", display: "block" }} />
                      ) : (
                        <div style={{ aspectRatio: "4 / 3", background: "var(--panel-2)" }} aria-hidden="true" />
                      )}
                      <div style={{ padding: 14, display: "flex", flexDirection: "column", gap: 8 }}>
                        <h2 style={{ fontSize: 15 }}>{m.name}</h2>
                        <div style={{ display: "flex", flexWrap: "wrap", gap: 6 }}>
                          {m.nsfw && <span className="chip" style={{ color: "var(--bad)" }}>NSFW</span>}
                          <span className="chip">{m.kind}</span>
                          {v && <span className="chip">{v.baseModel}</span>}
                          <span className="chip" style={{ color: m.commercialOk ? "var(--good)" : "var(--warn)" }}>
                            {m.commercialOk === null ? "商用利用は要確認" : m.commercialOk ? "商用利用可" : "商用利用不可"}
                          </span>
                          {!safe && f && <span className="chip" style={{ color: "var(--bad)" }}>safetensors 以外</span>}
                        </div>
                        <span className="muted">
                          DL {m.downloads.toLocaleString()}
                          {f ? `・${formatBytes(f.sizeKb * 1024)}` : ""}
                          {m.creator ? `・${m.creator}` : ""}
                        </span>
                        {m.versions.length > 1 && (
                          <select
                            aria-label="バージョン"
                            className="select"
                            value={v?.id}
                            onChange={(e) => setVersionOf((cur) => ({ ...cur, [m.id]: Number(e.target.value) }))}
                          >
                            {m.versions.map((x) => (
                              <option key={x.id} value={x.id}>
                                {x.name}（{x.baseModel}）
                              </option>
                            ))}
                          </select>
                        )}
                        {v && v.trainedWords.length > 0 && <span className="muted">トリガー語: {v.trainedWords.join(", ")}</span>}
                        <button type="button" className="btn primary" onClick={() => download(m)} disabled={!hasComfyDir || !f}>
                          ダウンロードして配置
                        </button>
                        <button
                          type="button"
                          className="btn"
                          onClick={() => api.civitaiOpen(`https://civitai.com/models/${m.id}${v ? `?modelVersionId=${v.id}` : ""}`).catch((e) => setError(String(e)))}
                        >
                          Civitai で見る
                        </button>
                      </div>
                    </article>
                  );
                })}
              </div>
              {next && (
                <button type="button" className="btn" onClick={() => search(next)} disabled={searching}>
                  さらに読み込む
                </button>
              )}
              {results.length === 0 && !searching && <p className="muted">条件を選んで検索してください。</p>}
            </>
          ) : (
            <section className="card">
              {local.length === 0 ? (
                <p className="muted" style={{ margin: 0 }}>
                  {hasComfyDir ? "モデルが見つかりません。" : "ComfyUI のインストール先を設定すると表示されます。"}
                </p>
              ) : (
                <div className="model-groups">
                  {groupByKind(local).map(([kind, items]) => (
                    <section key={kind} aria-label={kind}>
                      <h3 className="model-group-head">
                        {KIND_LABEL[kind] ?? kind}
                        <span className="muted">{items.length}</span>
                      </h3>
                      <ul className="model-list">
                        {items.map((m) => {
                          const parts = m.name.split(/[\\/]/);
                          const file = parts.pop() ?? m.name;
                          const folder = parts.join(" / ");
                          return (
                            <li key={m.path} className="model-row" onContextMenu={(e) => modelMenu(e, m)}>
                              <div className="model-info">
                                <div className="model-name" title={m.name}>
                                  {file}
                                </div>
                                <div className="model-meta">
                                  {folder && <span>{folder}</span>}
                                  <span>{formatBytes(m.size)}</span>
                                  {m.sidecar && <span className="chip">{m.sidecar.baseModel}</span>}
                                  {m.sidecar && <span>出どころ: {m.sidecar.modelName}</span>}
                                </div>
                                {m.sidecar && m.sidecar.trainedWords.length > 0 && (
                                  <div className="model-meta">トリガー語: {m.sidecar.trainedWords.join(", ")}</div>
                                )}
                              </div>
                              <div className="model-actions">
                                {!m.sidecar && (
                                  <button type="button" className="btn" onClick={() => identify(m)} disabled={identifying !== null}>
                                    {identifying === m.path ? "照合中…" : "照合する"}
                                  </button>
                                )}
                                {(m.kind === "Checkpoint" || m.kind === "LORA") && (
                                  <button type="button" className="btn" onClick={() => use(m)}>
                                    この素材で焼く
                                  </button>
                                )}
                              </div>
                            </li>
                          );
                        })}
                      </ul>
                    </section>
                  ))}
                </div>
              )}
              <p className="muted" style={{ margin: 0 }}>
                「照合する」はファイルのハッシュを計算して Civitai で探します（Hugging Face から入れたものは、入れたときの情報を表示します）。大きなファイルは数十秒かかります。
              </p>
            </section>
          )}
        </div>

        {downloads.length > 0 && (
        <aside className="col-side">
          <section className="card" aria-label="ダウンロード">
            <h2>ダウンロード {active.length > 0 ? `（${active.length}件 進行中）` : ""}</h2>
            {downloads.map((d) => {
              const pct = d.total ? Math.round((d.received / d.total) * 100) : 0;
              const color = d.state === "done" ? "var(--good)" : d.state === "error" ? "var(--bad)" : "var(--accent)";
              const label = { waiting: "順番待ち", downloading: `${pct}%`, done: "配置済み", error: "失敗", cancelled: "中止" }[d.state];
              return (
                <div key={d.key} style={{ display: "flex", flexDirection: "column", gap: 6, paddingTop: 10, borderTop: "1px solid var(--line)" }}>
                  <div style={{ display: "flex", justifyContent: "space-between", gap: 8, fontSize: 14 }}>
                    <strong style={{ overflowWrap: "anywhere" }}>{d.name}</strong>
                    <span style={{ color, whiteSpace: "nowrap" }}>{label}</span>
                  </div>
                  <div
                    role="progressbar"
                    aria-label={`${d.name}の進捗`}
                    aria-valuemin={0}
                    aria-valuemax={100}
                    aria-valuenow={d.state === "done" ? 100 : pct}
                    style={{ height: 8, borderRadius: 999, background: "var(--bg)", overflow: "hidden" }}
                  >
                    <div style={{ width: `${d.state === "done" ? 100 : pct}%`, height: "100%", background: color }} />
                  </div>
                  <span className="muted" style={{ fontFamily: "ui-monospace, Consolas, monospace", overflowWrap: "anywhere" }}>
                    {d.dest}
                  </span>
                  {d.message && <span style={{ fontSize: 13, color: d.state === "error" ? "var(--bad)" : "var(--sub)" }}>{d.message}</span>}
                  {(d.state === "waiting" || d.state === "downloading") && (
                    <button type="button" className="btn" style={{ minHeight: 36 }} onClick={() => api.civitaiCancel(d.key)}>
                      中止
                    </button>
                  )}
                </div>
              );
            })}
            <p className="muted" style={{ margin: 0 }}>
              同時に2件まで進めます。SHA256 を照合してから配置し、配置後は ComfyUI のモデル一覧に自動で出ます。
            </p>
          </section>
        </aside>
        )}
      </div>
    </>
  );
}
