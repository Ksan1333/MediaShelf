// レシピ帳の「作例」: サイトの画面で保存した画像（Civitai の画像とプロンプト・設定）を見て、焼成に使う。
import { useCallback, useEffect, useState, type MouseEvent as ReactMouseEvent } from "react";
import { revealItemInDir } from "@tauri-apps/plugin-opener";
import { ask, openMenu, toast } from "./Overlay";
import { openRefViewer } from "./RefViewer";
import { api, BASE_MODELS, fileUrl, type BaseModel, type FirePreset, type RefView } from "../lib/api";
import { missingOf, settingRows, type ImageImport } from "../lib/civitai";
import { fmtSaved as fmtDate, guessBase, presetFromRef } from "../lib/refs";
import type { SitePanel } from "../screens/SiteScreen";

interface Props {
  onUse: (preset: FirePreset) => void;
  onOpenSite: (url?: string, panel?: SitePanel) => void;
}

const copy = (text: string, what: string) =>
  navigator.clipboard
    .writeText(text)
    .then(() => toast(`${what}をコピーしました`, "good"))
    .catch((e) => toast(`コピーできませんでした: ${String(e)}`, "bad"));

export function RefsPanel({ onUse, onOpenSite }: Props) {
  const [items, setItems] = useState<RefView[]>([]);
  const [loaded, setLoaded] = useState(false);
  const [text, setText] = useState("");
  const [sort, setSort] = useState<"new" | "old">("new");
  const [postId, setPostId] = useState<string | null>(null);
  const [selected, setSelected] = useState<number | null>(null);
  const [error, setError] = useState<string | null>(null);

  const reload = useCallback(() => {
    api
      .refsList({ text, postId, sort })
      .then((list) => {
        setItems(list);
        setLoaded(true);
        setError(null);
      })
      .catch((e) => setError(String(e)));
  }, [text, postId, sort]);

  useEffect(() => {
    const t = setTimeout(reload, 200);
    return () => clearTimeout(t);
  }, [reload]);

  const current = items.find((r) => r.id === selected) ?? null;

  /** 作例のビュワーで見る（いまの一覧の並び・絞り込みのまま） */
  const view = (r?: RefView | null) => openRefViewer({ items, startId: (r ?? current)?.id ?? null, onChanged: reload });
  const openFolder = () => api.refsOpenFolder().catch((e) => toast(String(e instanceof Error ? e.message : e), "bad"));

  async function remove(r: RefView) {
    const ok = await ask({ title: "この作例を削除しますか？", message: "保存した画像のファイルも消します（Civitai の元のページには残っています）。", ok: "削除する", danger: true });
    if (!ok) return;
    try {
      await api.refsDelete(r.id);
      if (selected === r.id) setSelected(null);
      reload();
      toast("作例を削除しました");
    } catch (e) {
      toast(String(e), "bad");
    }
  }

  function cardMenu(e: ReactMouseEvent, r: RefView) {
    openMenu(e, [
      { label: "ビュワーで見る", onSelect: () => view(r) },
      { label: "詳しく見る", onSelect: () => setSelected(r.id) },
      { label: "プロンプトをコピー", onSelect: () => copy(r.prompt, "プロンプト"), disabled: !r.prompt },
      { label: "元のページを開く（サイトの画面）", onSelect: () => onOpenSite(r.pageUrl) },
      ...(r.postId ? [{ label: "同じ投稿の作例だけを見る", onSelect: () => setPostId(r.postId) }] : []),
      "separator",
      { label: "エクスプローラーで表示", onSelect: () => revealItemInDir(r.filePath).catch((err) => toast(String(err), "bad")) },
      { label: "作例のフォルダを開く", onSelect: openFolder },
      "separator",
      { label: "削除", onSelect: () => remove(r), danger: true },
    ]);
  }

  return (
    <div className="columns">
      <div className="col-main">
        <div className="lib-toolbar">
          <label htmlFor="refs-q" className="visually-hidden">
            作例を検索
          </label>
          <input id="refs-q" className="input lib-search" type="search" placeholder="プロンプト・作者・モデルで検索" value={text} onChange={(e) => setText(e.target.value)} />
          <label htmlFor="refs-sort" className="visually-hidden">
            並び順
          </label>
          <select id="refs-sort" className="select" value={sort} onChange={(e) => setSort(e.target.value as "new" | "old")}>
            <option value="new">保存の新しい順</option>
            <option value="old">保存の古い順</option>
          </select>
          <button type="button" className="btn" onClick={() => onOpenSite(undefined, "saved")}>
            Civitai の保存したものを取り込む
          </button>
          <button type="button" className="btn" onClick={openFolder} title="作例の画像を置いているフォルダを、エクスプローラーで開きます">
            作例のフォルダを開く
          </button>
        </div>
        {postId && (
          <div className="filter-note">
            <span>投稿 #{postId} の作例だけを表示しています</span>
            <button type="button" className="btn small" onClick={() => setPostId(null)}>
              すべてに戻す
            </button>
          </div>
        )}
        {error && <p className="error">{error}</p>}
        {items.length === 0 ? (
          <section className="card">
            <p className="muted" style={{ margin: 0 }}>
              {!loaded
                ? "読み込んでいます…"
                : text || postId
                  ? "条件に合う作例はありません。"
                  : "作例はまだありません。サイトの画面で Civitai の画像の右上の「保存」を押すか、アカウントの「保存したもの」を取り込むと、画像とプロンプト・設定がここに入ります。"}
            </p>
            {loaded && !text && !postId && (
              <div>
                <button type="button" className="btn" onClick={() => onOpenSite()}>
                  サイトの画面を開く
                </button>
              </div>
            )}
          </section>
        ) : (
          <>
            <div className="refs-toolbar">
              <span className="muted">{items.length} 枚。ダブルクリック（Enter）で大きく見られます</span>
              <button type="button" className="btn small" onClick={() => view()}>
                ビュワーで見る
              </button>
            </div>
            <div className="refs-grid">
              {items.map((r) => (
                <button
                  key={r.id}
                  type="button"
                  className={`ref-card${selected === r.id ? " selected" : ""}`}
                  onClick={() => setSelected(r.id)}
                  onDoubleClick={() => view(r)}
                  onKeyDown={(e) => {
                    if (e.key !== "Enter" || e.repeat) return;
                    e.preventDefault();
                    setSelected(r.id);
                    view(r);
                  }}
                  onContextMenu={(e) => cardMenu(e, r)}
                  aria-pressed={selected === r.id}
                  title={r.prompt || "プロンプトなし"}
                >
                  <img src={fileUrl(r.thumbPath ?? r.filePath)} alt="" loading="lazy" />
                  <span className="ref-cap">
                    <span className="ref-base">{r.baseModel || "—"}</span>
                    <span className="ref-prompt">{r.prompt || "（プロンプトなし）"}</span>
                  </span>
                </button>
              ))}
            </div>
          </>
        )}
      </div>
      <aside className="col-side">
        {current ? (
          <RefDetail key={current.id} r={current} onUse={onUse} onOpenSite={onOpenSite} onRemove={() => remove(current)} onPost={() => setPostId(current.postId)} onView={() => view(current)} />
        ) : (
          <section className="card">
            <h2>作例</h2>
            <p className="muted" style={{ margin: 0 }}>
              画像を選ぶと、プロンプトと生成の設定がここに出ます。「焼成の画面に反映」で、同じ設定（手持ちのモデル・LoRA）で焼けます。右クリックでもいろいろな操作ができます。
            </p>
          </section>
        )}
      </aside>
    </div>
  );
}

function RefDetail({
  r,
  onUse,
  onOpenSite,
  onRemove,
  onPost,
  onView,
}: {
  r: RefView;
  onUse: (p: FirePreset) => void;
  onOpenSite: (url?: string, panel?: SitePanel) => void;
  onRemove: () => void;
  onPost: () => void;
  onView: () => void;
}) {
  const [resolved, setResolved] = useState<ImageImport | null>(null);
  const [resolving, setResolving] = useState(false);
  const [base, setBase] = useState<BaseModel>(guessBase(r.baseModel));
  const [keepSeed, setKeepSeed] = useState(true);
  const [useNegative, setUseNegative] = useState(true);
  const g = r.generation;

  async function resolve() {
    setResolving(true);
    try {
      const res = await api.refsResolve(r.id);
      if (res.kind !== "image") throw new Error("生成情報を読めませんでした");
      setResolved(res);
      if (res.baseModel) setBase(res.baseModel);
    } catch (e) {
      toast(String(e instanceof Error ? e.message : e), "bad");
    } finally {
      setResolving(false);
    }
  }

  async function apply() {
    // 使われたモデルをまだ調べていなければ、調べてから反映する（手持ちを当てはめ、LoRA をすべて入れる）。
    // 調べられなければ（つながらないなど）、プロンプトと設定だけ
    setResolving(!resolved && !!g);
    try {
      const out = await presetFromRef(r, { base, keepSeed, useNegative, resolved });
      if (out.resolved) setResolved(out.resolved);
      onUse(out.preset);
    } finally {
      setResolving(false);
    }
  }

  const missing = resolved ? missingOf(resolved) : null;

  return (
    <section className="card ref-detail" aria-label="作例の中身">
      <button type="button" className="ref-big-open" onClick={onView} title="ビュワーで大きく見る">
        <img className="ref-big" src={fileUrl(r.filePath)} alt="作例の画像（押すとビュワーで大きく見られます）" />
      </button>
      <div className="chips">
        {r.baseModel && <span className="chip">{r.baseModel}</span>}
        {r.author && <span className="chip">{r.author}</span>}
        <span className="chip">
          {r.width} × {r.height}
        </span>
      </div>
      <span className="muted">保存: {fmtDate(r.savedAt)}</span>
      {g && (
        <dl className="civ-settings">
          {settingRows(g).map(([k, v]) => (
            <div key={k}>
              <dt>{k}</dt>
              <dd>{v}</dd>
            </div>
          ))}
        </dl>
      )}
      <div className="field">
        <span className="label-text">プロンプト</span>
        <div className="civ-text">{r.prompt || "（なし）"}</div>
      </div>
      <div className="field">
        <span className="label-text">ネガティブ</span>
        <div className="civ-text">{r.negative || "（なし）"}</div>
      </div>

      <div className="field">
        <label htmlFor="ref-base">ベースモデル</label>
        <select id="ref-base" className="select" value={base} onChange={(e) => setBase(e.target.value as BaseModel)}>
          {BASE_MODELS.map((b) => (
            <option key={b.value} value={b.value}>
              {b.label}
            </option>
          ))}
        </select>
      </div>
      <label className="check-line">
        <input type="checkbox" checked={keepSeed} onChange={(e) => setKeepSeed(e.target.checked)} disabled={g?.seed == null} />
        同じシードで焼く（1 枚だけ）
      </label>
      <label className="check-line">
        <input type="checkbox" checked={useNegative} onChange={(e) => setUseNegative(e.target.checked)} disabled={!r.negative} />
        ネガティブも使う
      </label>

      {resolved ? (
        <div className="side-box">
          <h4>使われたモデル</h4>
          {resolved.resources.length === 0 ? (
            <span className="muted">使われたモデルの情報が書かれていません。</span>
          ) : (
            <ul className="res-mini">
              {resolved.resources.map((x, i) => (
                <li key={`${x.kind}-${x.name}-${i}`}>
                  <span className="chip">{x.kind === "LORA" ? "LoRA" : x.kind === "Checkpoint" ? "モデル" : x.kind}</span>
                  <span className="res-mini-name" title={x.model?.name ?? x.name}>
                    {x.model?.name ?? x.name}
                  </span>
                  {x.local ? <span className="good-text">手持ち</span> : x.archived ? <span className="off-text">OFF</span> : <span className="warn-text">なし</span>}
                </li>
              ))}
            </ul>
          )}
          {missing && missing.off.length + missing.absent.length > 0 && (
            <span className="muted">
              OFF の LoRA・手持ちにない LoRA も焼成の画面に入れます（ComfyUI にそろうまで焼けません）。元のページ（サイトの画面）で ON にする・ダウンロードすると、焼成の画面で自動で当てはまります。手持ちにないモデル（Checkpoint）は入れず、焼成の画面で選んでいるモデルのままです。
            </span>
          )}
        </div>
      ) : (
        <button type="button" className="btn" onClick={resolve} disabled={resolving}>
          {resolving ? "調べています…" : "使われたモデルを調べる（手持ちを当てはめる）"}
        </button>
      )}

      <div className="row-actions">
        <button type="button" className="btn primary" onClick={apply} disabled={!r.prompt || resolving}>
          {resolving ? "使われたモデルを調べています…" : "焼成の画面に反映"}
        </button>
        <button type="button" className="btn" onClick={() => copy(r.prompt, "プロンプト")} disabled={!r.prompt}>
          プロンプトをコピー
        </button>
      </div>
      <div className="row-actions">
        <button type="button" className="btn" onClick={() => onOpenSite(r.pageUrl)}>
          元のページを開く
        </button>
        {r.postId && (
          <button type="button" className="btn" onClick={onPost}>
            同じ投稿の作例
          </button>
        )}
        <button type="button" className="btn" onClick={onView}>
          ビュワーで見る
        </button>
        <button type="button" className="btn" onClick={() => revealItemInDir(r.filePath).catch((e) => toast(String(e), "bad"))}>
          エクスプローラーで表示
        </button>
        <button type="button" className="btn danger-ghost" onClick={onRemove}>
          削除
        </button>
      </div>
    </section>
  );
}
