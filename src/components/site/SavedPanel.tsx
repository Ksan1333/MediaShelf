// サイトの画面の右の欄「保存したもの」: Civitai のアカウントで保存したもの（コレクション）を読み、
// 画像・投稿は作例にまとめて保存し、モデルは大きさと手持ちかを確かめてからまとめてダウンロードする。
import { useEffect, useMemo, useState } from "react";
import { toast } from "../Overlay";
import { api, civitaiThumb, formatBytes, onEvent, type RefSaveRequest, type SavedModel, type SavedOverview } from "../../lib/api";

interface Props {
  hasComfyDir: boolean;
  hasArchive: boolean;
  /** 作例に保存済みの画像 */
  saved: Set<number>;
  onSaveRefs: (req: RefSaveRequest) => void;
  onOpenSettings: () => void;
  onOpenUrl: (url: string) => void;
  base: string;
}

const KIND_LABEL: Record<string, string> = { Model: "モデル", Image: "画像", Post: "投稿", Article: "記事" };

/** 保存したもの（読み込んだ結果）は、画面を移っても残す */
let cache: { overview: SavedOverview; picked: number[] } | null = null;

const uniq = (xs: number[]) => [...new Set(xs)];

export function SavedPanel({ hasComfyDir, hasArchive, saved, onSaveRefs, onOpenSettings, onOpenUrl, base }: Props) {
  const [overview, setOverview] = useState<SavedOverview | null>(cache?.overview ?? null);
  const [picked, setPicked] = useState<Set<number>>(new Set(cache?.picked ?? []));
  const [loading, setLoading] = useState(false);
  const [scan, setScan] = useState<{ done: number; total: number; name: string } | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [label, setLabel] = useState("Civitai の保存したもの");
  const [models, setModels] = useState<SavedModel[] | null>(null);
  const [checking, setChecking] = useState(false);
  const [chosen, setChosen] = useState<Set<number>>(new Set());
  const [toArchive, setToArchive] = useState(false);
  // 画像の投稿もまるごと保存するか（数百枚が数千枚になることがあるので、既定は切）
  const [wholePost, setWholePost] = useState(false);
  const [sending, setSending] = useState(false);

  useEffect(() => {
    cache = overview ? { overview, picked: [...picked] } : null;
  }, [overview, picked]);

  useEffect(() => onEvent<{ done: number; total: number; name: string }>("civitai-saved-scan", setScan), []);

  async function load() {
    setLoading(true);
    setError(null);
    setScan(null);
    setModels(null);
    try {
      const o = await api.civitaiSavedOverview();
      setOverview(o);
      // はじめは、自分のコレクションで中身のあるものを選んでおく
      setPicked(new Set(o.collections.filter((c) => c.own && c.models.length + c.posts.length + c.images.length > 0).map((c) => c.id)));
    } catch (e) {
      setError(String(e));
    } finally {
      setLoading(false);
      setScan(null);
    }
  }

  const sel = useMemo(() => (overview ? overview.collections.filter((c) => picked.has(c.id)) : []), [overview, picked]);
  const images = useMemo(() => uniq(sel.flatMap((c) => c.images)), [sel]);
  const posts = useMemo(() => uniq(sel.flatMap((c) => c.posts)), [sel]);
  const modelIds = useMemo(() => uniq(sel.flatMap((c) => c.models)), [sel]);
  const newImages = images.filter((id) => !saved.has(id)).length;

  // 選び直したら、モデルの確かめはやり直す
  useEffect(() => {
    setModels(null);
    setChosen(new Set());
  }, [picked]);

  function toggle(id: number) {
    setPicked((cur) => {
      const next = new Set(cur);
      if (next.has(id)) next.delete(id);
      else next.add(id);
      return next;
    });
  }

  function saveRefs() {
    if (images.length + posts.length === 0) return;
    // もう Civitai に保存してあるものなので、Civitai のコレクション・👍 には反映しない
    onSaveRefs({ imageIds: images, postIds: posts, wholePost, label: label.trim() || "Civitai の保存したもの", skipCivitaiSync: true });
  }

  async function checkModels() {
    setChecking(true);
    try {
      const list = await api.civitaiSavedModels(modelIds);
      setModels(list);
      setChosen(new Set(list.filter((m) => !m.local && m.placeable && !m.unsafeFormat).map((m) => m.versionId)));
    } catch (e) {
      toast(String(e), "bad");
    } finally {
      setChecking(false);
    }
  }

  const chosenModels = (models ?? []).filter((m) => chosen.has(m.versionId));
  const chosenBytes = chosenModels.reduce((n, m) => n + m.sizeKb * 1024, 0);

  async function downloadModels() {
    setSending(true);
    let ok = 0;
    for (const m of chosenModels) {
      try {
        await api.civitaiDownload(m.model, m.versionId, toArchive, true);
        ok += 1;
      } catch (e) {
        toast(`${m.model.name}: ${String(e)}`, "bad");
      }
    }
    setSending(false);
    if (ok > 0) {
      toast(`${ok} 件のダウンロードを始めました（${toArchive ? "退避先（OFF）" : "ComfyUI（ON）"}に置きます）。進み具合は「進み具合」で見られます`, "good");
      setChosen(new Set());
    }
  }

  const needToken = error && /トークン|token/i.test(error);

  return (
    <section className="side-sec" aria-label="保存したもの">
      <p className="muted" style={{ margin: 0 }}>
        Civitai のアカウントで「保存」したもの（コレクション）を読み込み、画像と投稿はプロンプトごと作例に、モデルはまとめてダウンロードします。
      </p>
      <div className="side-actions">
        <button type="button" className="btn primary" onClick={load} disabled={loading}>
          {loading ? "読み込み中…" : overview ? "読み込み直す" : "保存したものを読み込む"}
        </button>
        <button type="button" className="btn" onClick={() => onOpenUrl(`${base}/collections`)}>
          サイトのコレクションを開く
        </button>
      </div>
      {loading && scan && (
        <span className="muted">
          {scan.done + 1}/{scan.total}「{scan.name}」を読んでいます…
        </span>
      )}
      {error && (
        <div className="notice bad">
          <span>{error}</span>
          {needToken && (
            <button type="button" className="btn small" onClick={onOpenSettings}>
              設定の「接続」を開く
            </button>
          )}
        </div>
      )}

      {overview && (
        <>
          <span className="muted">
            アカウント: <strong className="text">{overview.account.username}</strong>・コレクション {overview.collections.length} 個
          </span>
          {overview.collections.length === 0 ? (
            <p className="muted" style={{ margin: 0 }}>
              コレクションがありません。サイトでモデルや画像の「保存」を押すと、ここに出ます。
            </p>
          ) : (
            <ul className="coll-list">
              {overview.collections.map((c) => {
                const n = c.models.length + c.posts.length + c.images.length;
                return (
                  <li key={c.id}>
                    <label className="coll-row">
                      <input type="checkbox" checked={picked.has(c.id)} onChange={() => toggle(c.id)} disabled={n === 0} />
                      <span className="coll-name">
                        <strong>{c.name || "（名前なし）"}</strong>
                        <span className="muted">
                          {[
                            c.kind ? KIND_LABEL[c.kind] ?? c.kind : null,
                            c.own ? null : "フォロー中",
                            c.read === "Private" ? "非公開" : null,
                            c.models.length ? `モデル ${c.models.length}` : null,
                            c.posts.length ? `投稿 ${c.posts.length}` : null,
                            c.images.length ? `画像 ${c.images.length}` : null,
                            c.articles ? `記事 ${c.articles}（扱いません）` : null,
                            n === 0 && !c.articles ? "空" : null,
                          ]
                            .filter(Boolean)
                            .join("・")}
                        </span>
                        {c.error && <span className="bad-text">読めませんでした: {c.error}</span>}
                      </span>
                    </label>
                  </li>
                );
              })}
            </ul>
          )}

          <div className="side-box">
            <h4>画像・投稿 → 作例</h4>
            <span className="muted">
              画像 {images.length} 枚（まだ保存していないもの {newImages} 枚）・投稿 {posts.length} 件（中の画像をすべて）
            </span>
            <div className="field">
              <label htmlFor="saved-label">進み具合での呼び名</label>
              <input id="saved-label" className="input" value={label} onChange={(e) => setLabel(e.target.value)} />
            </div>
            <label className="check-line">
              <input type="checkbox" checked={wholePost} onChange={(e) => setWholePost(e.target.checked)} />
              画像は、その画像の投稿もまるごと保存する（枚数がかなり増えることがあります）
            </label>
            <div className="side-actions">
              <button type="button" className="btn primary" onClick={saveRefs} disabled={images.length + posts.length === 0}>
                作例にまとめて保存
              </button>
            </div>
            <span className="muted">保存済みの画像は飛ばします。動画も保存します。保存したものは、レシピ帳の「作例」と窯出しの「作例」で見られます。</span>
          </div>

          <div className="side-box">
            <h4>モデル → ダウンロード</h4>
            <span className="muted">モデル {modelIds.length} 件</span>
            {models === null ? (
              <div className="side-actions">
                <button type="button" className="btn" onClick={checkModels} disabled={modelIds.length === 0 || checking}>
                  {checking ? "確かめています…" : "大きさと手持ちかを確かめる"}
                </button>
              </div>
            ) : (
              <>
                <ul className="saved-models">
                  {models.map((m) => {
                    const v = m.model.versions.find((x) => x.id === m.versionId);
                    const blocked = !!m.local || !m.placeable || m.unsafeFormat;
                    return (
                      <li key={m.versionId}>
                        <label className="coll-row">
                          <input
                            type="checkbox"
                            checked={chosen.has(m.versionId)}
                            disabled={blocked}
                            onChange={() =>
                              setChosen((cur) => {
                                const next = new Set(cur);
                                if (next.has(m.versionId)) next.delete(m.versionId);
                                else next.add(m.versionId);
                                return next;
                              })
                            }
                          />
                          {v?.previewUrl ? <img src={civitaiThumb(v.previewUrl, 120)} alt="" className="saved-thumb" loading="lazy" /> : <span className="saved-thumb" aria-hidden="true" />}
                          <span className="coll-name">
                            <strong>{m.model.name}</strong>
                            <span className="muted">
                              {[m.model.kind, v?.baseModel, v?.name, m.sizeKb ? formatBytes(m.sizeKb * 1024) : null].filter(Boolean).join("・")}
                            </span>
                            {m.local === "on" && <span className="good-text">手持ち（ON）</span>}
                            {m.local === "off" && <span className="off-text">退避中（OFF）・素材の画面で ON にできます</span>}
                            {!m.local && m.otherVersionLocal && <span className="muted">別の版を持っています</span>}
                            {!m.placeable && <span className="bad-text">この種類は配置先がありません</span>}
                            {m.unsafeFormat && <span className="bad-text">safetensors 以外（設定で許可すると入れられます）</span>}
                          </span>
                        </label>
                        <button type="button" className="btn small" onClick={() => onOpenUrl(`${base}/models/${m.model.id}?modelVersionId=${m.versionId}`)}>
                          ページ
                        </button>
                      </li>
                    );
                  })}
                </ul>
                <fieldset className="place-choice">
                  <legend>置き場所</legend>
                  <label className="check-line">
                    <input type="radio" name="saved-place" checked={!toArchive} onChange={() => setToArchive(false)} />
                    ON（ComfyUI の models・すぐ使える）
                  </label>
                  <label className="check-line">
                    <input type="radio" name="saved-place" checked={toArchive} onChange={() => setToArchive(true)} disabled={!hasArchive} />
                    OFF（退避先・あとで ON にして使う）
                  </label>
                  {!hasArchive && <span className="muted">OFF に置くには、素材の画面か設定で退避先（HDD など）を決めてください。</span>}
                </fieldset>
                <div className="side-actions">
                  <button type="button" className="btn primary" onClick={downloadModels} disabled={!hasComfyDir || chosenModels.length === 0 || sending}>
                    {sending ? "受け付けています…" : `選んだモデルをダウンロード（${chosenModels.length} 件・${formatBytes(chosenBytes)}）`}
                  </button>
                </div>
                <span className="muted">同時に 2 件ずつダウンロードします。中止は「進み具合」から。</span>
              </>
            )}
          </div>
        </>
      )}
      {!overview && !loading && !error && (
        <p className="muted" style={{ margin: 0 }}>
          読み込みには、設定の「接続」で Civitai の API キーの登録が要ります（キーの権限は「Collections 読み取り」か Full）。
        </p>
      )}
    </section>
  );
}
