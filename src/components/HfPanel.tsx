// 素材画面の「Hugging Face で探す」: リポジトリの検索（名前や URL を直接入れても開ける）、ファイルの一覧、ダウンロードして配置。
import { useState } from "react";
import { api, formatBytes, parseHfRef, type HfFile, type HfModel, type HfRepo, type HfSearchQuery } from "../lib/api";

const KINDS = [
  { value: "Checkpoint", label: "Checkpoint" },
  { value: "LORA", label: "LoRA" },
  { value: "VAE", label: "VAE" },
  { value: "Upscaler", label: "Upscaler" },
  { value: "TextualInversion", label: "Embedding" },
  { value: "Controlnet", label: "ControlNet" },
];
const BASES = ["", "Illustrious", "Pony", "SDXL 1.0", "Flux.1 D", "SD 1.5"];
const SORTS = [
  { value: "downloads", label: "ダウンロード数" },
  { value: "likes", label: "いいね" },
  { value: "lastModified", label: "更新日" },
];

interface Opened {
  repo: HfRepo | null;
  loading: boolean;
  error: string | null;
  kind: string;
  base: string;
  /** URL で指定されたファイル（目立たせる） */
  focus: string | null;
}

const isSafe = (f: HfFile) => f.path.toLowerCase().endsWith(".safetensors");

export function HfPanel({ hasComfyDir }: { hasComfyDir: boolean }) {
  const [query, setQuery] = useState<HfSearchQuery>({ query: "", kind: "Checkpoint", sort: "downloads", cursor: null });
  const [results, setResults] = useState<HfModel[]>([]);
  const [next, setNext] = useState<string | null>(null);
  const [searching, setSearching] = useState(false);
  const [searched, setSearched] = useState(false);
  const [opened, setOpened] = useState<Record<string, Opened>>({});
  const [error, setError] = useState<string | null>(null);
  const [started, setStarted] = useState<Record<string, boolean>>({});

  const set = (p: Partial<HfSearchQuery>) => setQuery((q) => ({ ...q, ...p }));

  async function open(id: string, focus: string | null = null) {
    setOpened((cur) => ({
      ...cur,
      [id]: { repo: cur[id]?.repo ?? null, loading: true, error: null, kind: cur[id]?.kind ?? (query.kind || "Checkpoint"), base: cur[id]?.base ?? "", focus },
    }));
    try {
      const repo = await api.hfRepo(id);
      setOpened((cur) => ({ ...cur, [id]: { ...cur[id], repo, loading: false, base: cur[id]?.base || repo.model.baseModel } }));
    } catch (e) {
      setOpened((cur) => ({ ...cur, [id]: { ...cur[id], loading: false, error: String(e) } }));
    }
  }

  function close(id: string) {
    setOpened((cur) => {
      const { [id]: _, ...rest } = cur;
      return rest;
    });
  }

  async function search(cursor: string | null) {
    setError(null);
    // 「持ち主/名前」や URL なら、検索せずにそのリポジトリを開く
    const ref = cursor ? null : parseHfRef(query.query);
    if (ref) {
      setResults([]);
      setNext(null);
      setSearched(true);
      await open(ref.repo, ref.file);
      return;
    }
    setSearching(true);
    try {
      const page = await api.hfSearch({ ...query, cursor });
      setResults((cur) => (cursor ? [...cur, ...page.items] : page.items));
      setNext(page.nextCursor);
      setSearched(true);
    } catch (e) {
      setError(String(e));
    } finally {
      setSearching(false);
    }
  }

  async function download(o: Opened, f: HfFile) {
    if (!o.repo) return;
    setError(null);
    try {
      await api.hfDownload({ repo: o.repo.model.id, path: f.path, kind: o.kind, baseModel: o.base, sha256: f.sha256, license: o.repo.model.license });
      setStarted((cur) => ({ ...cur, [`${o.repo!.model.id}/${f.path}`]: true }));
    } catch (e) {
      setError(String(e));
    }
  }

  // 検索結果にない（名前や URL で開いた）リポジトリも並べる
  const ids = [...Object.keys(opened).filter((id) => !results.some((m) => m.id === id)), ...results.map((m) => m.id)];

  return (
    <>
      <form
        className="card"
        onSubmit={(e) => {
          e.preventDefault();
          search(null);
        }}
      >
        <div style={{ display: "flex", gap: 10, flexWrap: "wrap", alignItems: "flex-end" }}>
          <div className="field" style={{ flex: "1 1 260px" }}>
            <label htmlFor="hq">キーワード、またはリポジトリ名・URL</label>
            <input
              id="hq"
              className="input"
              type="search"
              placeholder="例: animagine、cagliostrolab/animagine-xl-4.0"
              value={query.query}
              onChange={(e) => set({ query: e.target.value })}
            />
          </div>
          <div className="field">
            <label htmlFor="hk">種類</label>
            <select id="hk" className="select" value={query.kind} onChange={(e) => set({ kind: e.target.value })}>
              {KINDS.map((k) => (
                <option key={k.value} value={k.value}>
                  {k.label}
                </option>
              ))}
            </select>
          </div>
          <div className="field">
            <label htmlFor="hs">並び順</label>
            <select id="hs" className="select" value={query.sort} onChange={(e) => set({ sort: e.target.value })}>
              {SORTS.map((s) => (
                <option key={s.value} value={s.value}>
                  {s.label}
                </option>
              ))}
            </select>
          </div>
          <button type="submit" className="btn primary" disabled={searching}>
            {searching ? "検索中…" : "検索"}
          </button>
        </div>
        <span className="muted">
          公開のモデルはトークンなしでダウンロードできます。利用条件への同意が要るモデルは、Hugging Face のページで同意してから、設定の「接続」でトークンを登録してください。
        </span>
      </form>

      {error && <p className="error">{error}</p>}

      {ids.map((id) => {
        const m = results.find((x) => x.id === id) ?? opened[id]?.repo?.model;
        const o = opened[id];
        return (
          <article key={id} className="card">
            <div style={{ display: "flex", justifyContent: "space-between", gap: 10, alignItems: "flex-start", flexWrap: "wrap" }}>
              <div style={{ display: "grid", gap: 6, minWidth: 0 }}>
                <h2 style={{ fontSize: 15, overflowWrap: "anywhere" }}>{id}</h2>
                {m && (
                  <div style={{ display: "flex", flexWrap: "wrap", gap: 6 }}>
                    {m.baseModel && <span className="chip">{m.baseModel}</span>}
                    <span className="chip">{m.license ? `ライセンス: ${m.license}` : "ライセンスは要確認"}</span>
                    {m.gated && (
                      <span className="chip" style={{ color: "var(--warn)" }}>
                        利用条件への同意が必要
                      </span>
                    )}
                  </div>
                )}
                {m && (
                  <span className="muted">
                    DL {m.downloads.toLocaleString()}・いいね {m.likes.toLocaleString()}
                  </span>
                )}
              </div>
              <div style={{ display: "flex", gap: 8 }}>
                <a className="btn" style={{ display: "inline-flex", alignItems: "center", textDecoration: "none" }} href={`https://huggingface.co/${id}`} target="_blank" rel="noreferrer">
                  ページ
                </a>
                <button type="button" className="btn" onClick={() => (o ? close(id) : open(id))} aria-expanded={!!o}>
                  {o ? "閉じる" : "ファイルを見る"}
                </button>
              </div>
            </div>

            {o?.loading && <p className="muted" style={{ margin: 0 }}>ファイルの一覧を読み込んでいます…</p>}
            {o?.error && <p className="error">{o.error}</p>}
            {o?.repo && (
              <>
                <div className="grid-2">
                  <div className="field">
                    <label htmlFor={`hk-${id}`}>配置する種類</label>
                    <select id={`hk-${id}`} className="select" value={o.kind} onChange={(e) => setOpened((cur) => ({ ...cur, [id]: { ...o, kind: e.target.value } }))}>
                      {KINDS.map((k) => (
                        <option key={k.value} value={k.value}>
                          {k.label}
                        </option>
                      ))}
                    </select>
                  </div>
                  <div className="field">
                    <label htmlFor={`hb-${id}`}>ベースモデル</label>
                    <select id={`hb-${id}`} className="select" value={o.base} onChange={(e) => setOpened((cur) => ({ ...cur, [id]: { ...o, base: e.target.value } }))}>
                      {BASES.map((b) => (
                        <option key={b} value={b}>
                          {b || "わからない"}
                        </option>
                      ))}
                    </select>
                  </div>
                </div>
                {o.repo.files.length === 0 ? (
                  <p className="muted" style={{ margin: 0 }}>
                    モデルのファイル（.safetensors など）がありません。
                  </p>
                ) : (
                  <div style={{ overflowX: "auto" }}>
                    <table className="table">
                      <thead>
                        <tr>
                          <th>ファイル</th>
                          <th>大きさ</th>
                          <th></th>
                        </tr>
                      </thead>
                      <tbody>
                        {o.repo.files.map((f) => {
                          const key = `${id}/${f.path}`;
                          return (
                            <tr key={f.path} style={o.focus === f.path ? { background: "var(--panel-2)" } : undefined}>
                              <td style={{ overflowWrap: "anywhere" }}>
                                {f.path}
                                <div style={{ display: "flex", flexWrap: "wrap", gap: 6, marginTop: 4 }}>
                                  {!isSafe(f) && (
                                    <span className="chip" style={{ color: "var(--bad)" }}>
                                      safetensors 以外
                                    </span>
                                  )}
                                  {f.path.includes("/") && <span className="chip">部品（diffusers 形式）</span>}
                                </div>
                              </td>
                              <td style={{ whiteSpace: "nowrap" }}>{formatBytes(f.size)}</td>
                              <td>
                                <button type="button" className="btn primary" style={{ minHeight: 36, whiteSpace: "nowrap" }} onClick={() => download(o, f)} disabled={!hasComfyDir || started[key]}>
                                  {started[key] ? "受け付けました" : "ダウンロードして配置"}
                                </button>
                              </td>
                            </tr>
                          );
                        })}
                      </tbody>
                    </table>
                  </div>
                )}
                <span className="muted">
                  ComfyUI でそのまま使えるのは、ふつう直下の1ファイル（.safetensors）です。フォルダの中のファイル（unet/ など）は diffusers 形式の部品で、単体では読み込めないことがあります。
                </span>
              </>
            )}
          </article>
        );
      })}

      {next && (
        <button type="button" className="btn" onClick={() => search(next)} disabled={searching}>
          さらに読み込む
        </button>
      )}
      {searched && ids.length === 0 && !searching && <p className="muted">見つかりませんでした。</p>}
      {!searched && <p className="muted">キーワードで探すか、リポジトリ名（例: cagliostrolab/animagine-xl-4.0）や URL を入れてください。</p>}
    </>
  );
}
