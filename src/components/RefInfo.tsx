// 作例の「投稿者」「投稿」の欄と、「使われたモデル」（手持ちにないものはダウンロード、OFF のものは ON にできる）。
// レシピ帳の作例の右の欄と、作例のビュワーの情報の欄で使う。
import { useCallback, useEffect, useRef, useState } from "react";
import { ModelThumbs } from "./ModelThumbs";
import { toast } from "./Overlay";
import { api, fileUrl, formatBytes, mainFile, onEvent, previewsOf, type DownloadUpdate, type MoveUpdate, type RefDetails, type RefView, type ResolvedResource, type SaveUpdate } from "../lib/api";
import { missingOf, modelSearchUrl, type ImageImport } from "../lib/civitai";
import { cachedResolve, resolveRef } from "../lib/refs";

/** モデルのダウンロード・ON/OFF に要るもの（App から渡す） */
export interface ModelCtx {
  /** ComfyUI のインストール先が決まっているか（ダウンロードに要る） */
  hasComfyDir: boolean;
  downloads: DownloadUpdate[];
  moves: MoveUpdate[];
  /** モデルの ON（true）・OFF（false） */
  onToggle: (path: string, active: boolean) => void;
}

/** 作例の元のページのサイト（https://civitai.red など） */
const siteOf = (r: RefView) => {
  try {
    return new URL(r.pageUrl).origin;
  } catch {
    return "https://civitai.red";
  }
};

const KIND_LABEL: Record<string, string> = { Checkpoint: "モデル", LORA: "LoRA", TextualInversion: "Embedding", VAE: "VAE" };

const fmtDay = (iso: string) => {
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? "" : d.toLocaleDateString("ja-JP", { year: "numeric", month: "2-digit", day: "2-digit" });
};

/** 作例の投稿と投稿者（覚えているもの）。保存が終わったら読み直す */
export function useRefDetails(id: number | null): [RefDetails | null, (d: RefDetails) => void] {
  const [got, setGot] = useState<{ id: number; data: RefDetails } | null>(null);
  const [epoch, setEpoch] = useState(0);
  useEffect(() => onEvent<SaveUpdate>("refs-save", (u) => u.state !== "running" && setEpoch((n) => n + 1)), []);
  useEffect(() => {
    if (id == null) return;
    let alive = true;
    api
      .refsDetails(id)
      .then((data) => alive && setGot({ id, data }))
      .catch(() => alive && setGot({ id, data: { post: null, account: null, postCount: 0, authorCount: 0 } }));
    return () => {
      alive = false;
    };
  }, [id, epoch]);
  const set = useCallback((data: RefDetails) => id != null && setGot({ id, data }), [id]);
  return [got && got.id === id ? got.data : null, set];
}

/** 投稿者（アイコン・名前・Civitai のページ）と投稿（題名・説明・タグ・公開日・投稿先のモデル） */
export function RefSource({
  r,
  onOpenSite,
  onAuthor,
  onPost,
}: {
  r: RefView;
  onOpenSite: (url: string) => void;
  /** 「この投稿者の作例だけ」 */
  onAuthor?: (author: string) => void;
  /** 「この投稿の作例だけ」 */
  onPost?: (postId: string) => void;
}) {
  const [d, setD] = useRefDetails(r.id);
  const [fetching, setFetching] = useState(false);
  const [more, setMore] = useState(false);
  useEffect(() => setMore(false), [r.id]);
  const site = siteOf(r);
  const account = d?.account ?? null;
  const post = d?.post ?? null;
  const name = account?.username ?? post?.author ?? r.author;
  const longDetail = !!post && (post.detail.length > 160 || post.detail.split("\n").length > 4);

  async function fetchInfo() {
    setFetching(true);
    try {
      setD(await api.refsFetchInfo(r.id));
      toast("投稿と投稿者の情報を取りました", "good");
    } catch (e) {
      toast(String(e instanceof Error ? e.message : e), "bad");
    } finally {
      setFetching(false);
    }
  }

  return (
    <div className="ref-source">
      <div className="ref-author">
        {account?.avatarPath ? (
          <img className="ref-avatar" src={fileUrl(account.avatarPath)} alt="" />
        ) : (
          <span className="ref-avatar empty" aria-hidden="true">
            {(name ?? "?").slice(0, 1).toUpperCase()}
          </span>
        )}
        <div className="ref-author-text">
          <span className="ref-label">投稿者</span>
          <strong className="ref-author-name" title={name ?? undefined}>
            {name ?? "分かりません"}
          </strong>
          {d && (
            <span className="ref-sub">
              {account ? `Civitai のユーザー #${account.userId}` : "アカウントの情報はまだありません"}
              {d.authorCount > 0 ? `・作例 ${d.authorCount} 枚` : ""}
            </span>
          )}
        </div>
      </div>
      <div className="ref-source-actions">
        {(account || name) && (
          <button type="button" className="btn small" onClick={() => onOpenSite(account?.profileUrl ?? `${site}/user/${encodeURIComponent(name ?? "")}`)} title="Civitai の投稿者のページを、サイトの画面で開きます">
            投稿者のページ
          </button>
        )}
        {onAuthor && r.author && d && d.authorCount > 1 && (
          <button type="button" className="btn small" onClick={() => onAuthor(r.author as string)}>
            この投稿者の作例だけ（{d.authorCount}）
          </button>
        )}
      </div>

      <div className="ref-post">
        <span className="ref-label">投稿{r.postId ? ` #${r.postId}` : ""}</span>
        {post ? (
          <>
            {post.title && <strong className="ref-post-title">{post.title}</strong>}
            {post.detail && <p className={`ref-post-detail${longDetail && !more ? " clamp" : ""}`}>{post.detail}</p>}
            {longDetail && (
              <button type="button" className="link-btn" onClick={() => setMore(!more)} aria-expanded={more}>
                {more ? "説明をたたむ" : "説明を全部見る"}
              </button>
            )}
            {post.tags.length > 0 && (
              <div className="chips">
                {post.tags.map((t) => (
                  <span key={t} className="chip">
                    {t}
                  </span>
                ))}
              </div>
            )}
            <span className="ref-sub">
              {[post.publishedAt ? `公開 ${fmtDay(post.publishedAt)}` : "", d ? `作例に ${d.postCount} 枚` : "", !post.title && !post.detail ? "題名・説明なし" : ""].filter(Boolean).join("・")}
            </span>
          </>
        ) : (
          d && r.postId && <span className="ref-sub">投稿の題名・説明・タグはまだありません（前に保存した作例です）</span>
        )}
        <div className="ref-source-actions">
          {r.postId && (
            <button type="button" className="btn small" onClick={() => onOpenSite(`${site}/posts/${r.postId}`)} title="Civitai の投稿のページを、サイトの画面で開きます">
              投稿を開く
            </button>
          )}
          {post?.modelVersionId && (
            <button type="button" className="btn small" onClick={() => onOpenSite(`${site}/model-versions/${post.modelVersionId}`)} title="この投稿が作例として載っているモデルのページを開きます">
              投稿先のモデル
            </button>
          )}
          {onPost && r.postId && d && d.postCount > 1 && (
            <button type="button" className="btn small" onClick={() => onPost(r.postId as string)}>
              この投稿の作例だけ（{d.postCount}）
            </button>
          )}
          {d && r.postId && (!post || !account) && (
            <button type="button" className="btn small" onClick={() => void fetchInfo()} disabled={fetching} title="Civitai から、投稿の題名・説明・タグと、投稿者の名前・アイコンを取ります">
              {fetching ? "取っています…" : "投稿と投稿者の情報を取る"}
            </button>
          )}
        </div>
      </div>
    </div>
  );
}

/** ダウンロード中・順番待ちか（版の id で見る。前の形の知らせは名前で） */
function isDownloading(downloads: DownloadUpdate[], x: ResolvedResource): boolean {
  const v = x.model?.versions.find((y) => y.id === x.versionId);
  return downloads.some(
    (d) => (d.state === "waiting" || d.state === "downloading") && ((x.versionId != null && d.versionId === x.versionId) || (!!x.model && !!v && d.name === `${x.model.name}（${v.name}）`)),
  );
}

/** 使われたモデル: Civitai での情報と、手持ち（ON）・OFF・なし。なければダウンロード、OFF なら ON にできる */
export function RefModels({ r, ctx, onOpenSite, onResolved }: { r: RefView; ctx: ModelCtx; onOpenSite: (url: string) => void; onResolved?: (x: ImageImport) => void }) {
  const [res, setRes] = useState<ImageImport | null>(() => cachedResolve(r.id));
  const [checking, setChecking] = useState(false);
  const [error, setError] = useState<string | null>(null);
  // ON にするのを頼んだもの（移し終わって調べ直すまで、押せなくする）
  const [turningOn, setTurningOn] = useState<Set<string>>(new Set());
  const current = useRef(r.id);
  current.current = r.id;
  const site = siteOf(r);

  useEffect(() => {
    setRes(cachedResolve(r.id));
    setError(null);
    setTurningOn(new Set());
  }, [r.id]);

  const check = useCallback(async () => {
    const id = r.id;
    setChecking(true);
    setError(null);
    try {
      const got = await resolveRef(id);
      if (current.current !== id) return;
      setRes(got);
      setTurningOn(new Set());
      onResolved?.(got);
    } catch (e) {
      if (current.current === id) setError(String(e instanceof Error ? e.message : e));
    } finally {
      if (current.current === id) setChecking(false);
    }
  }, [r.id, onResolved]);

  // ダウンロード・ON/OFF が終わったら、手持ちかを調べ直す
  const finished = ctx.downloads.filter((d) => d.state === "done").length + ctx.moves.filter((m) => m.state === "done").length;
  const seen = useRef(finished);
  useEffect(() => {
    if (finished === seen.current) return;
    seen.current = finished;
    if (res) void check();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [finished]);

  if (!r.generation) return null;

  async function download(x: ResolvedResource) {
    if (!x.model || x.versionId == null) return;
    try {
      await api.civitaiDownload(x.model, x.versionId);
      toast(`「${x.model.name}」のダウンロードを始めました。進み具合はサイトの画面・素材の画面で見られます`, "good");
    } catch (e) {
      toast(String(e instanceof Error ? e.message : e), "bad");
    }
  }

  function turnOn(path: string) {
    setTurningOn((cur) => new Set(cur).add(path));
    ctx.onToggle(path, true);
  }

  const missing = (res?.resources ?? []).filter((x) => !x.local && !x.archived && x.model && x.versionId != null && !isDownloading(ctx.downloads, x));
  const gaps = res ? missingOf(res) : null;

  async function downloadAll() {
    for (const x of missing) await download(x);
  }

  return (
    <div className="ref-models">
      <div className="ref-models-head">
        <h4>使われたモデル</h4>
        {res && (
          <button type="button" className="btn small" onClick={() => void check()} disabled={checking}>
            {checking ? "調べています…" : "調べ直す"}
          </button>
        )}
      </div>
      {!res ? (
        <>
          <button type="button" className="btn" onClick={() => void check()} disabled={checking}>
            {checking ? "調べています…" : "使われたモデルを調べる"}
          </button>
          <span className="ref-sub">手持ちにあるかを調べます。ないものはここからダウンロードして配置でき、退避中（OFF）のものは ON にできます。</span>
        </>
      ) : res.resources.length === 0 ? (
        <span className="ref-sub">使われたモデルの情報が書かれていません。</span>
      ) : (
        <ul className="res-list">
          {res.resources.map((x, i) => {
            const v = x.model?.versions.find((y) => y.id === x.versionId);
            const f = v ? mainFile(v) : undefined;
            const name = x.model?.name ?? x.name;
            const busy = isDownloading(ctx.downloads, x);
            return (
              <li key={`${x.kind}-${x.versionId ?? x.name}-${i}`} className="res-row">
                <div className="res-name">
                  <span className="chip">{KIND_LABEL[x.kind] ?? x.kind}</span>
                  <strong title={name}>{name || "（名前なし）"}</strong>
                </div>
                <div className="model-meta">
                  {x.kind === "LORA" && <span>強さ {x.weight}</span>}
                  {v && <span>{v.baseModel}</span>}
                  {f && <span>{formatBytes(f.sizeKb * 1024)}</span>}
                  {x.local ? (
                    <span className="good-text">手持ち（ON）</span>
                  ) : x.archived ? (
                    <span className="off-text">退避中（OFF）</span>
                  ) : busy ? (
                    <span>ダウンロード中</span>
                  ) : x.model ? (
                    <span className="warn-text">手持ちにありません</span>
                  ) : (
                    <span className="bad-text">{x.note ?? "Civitai で見つかりませんでした"}</span>
                  )}
                </div>
                <ModelThumbs urls={previewsOf(v)} name={name} />
                {(x.model || (!x.local && x.archived) || (!x.local && name)) && (
                  <div className="side-actions">
                    {!x.local && x.archived && (
                      <button type="button" className="btn small" onClick={() => turnOn(x.archived as string)} disabled={turningOn.has(x.archived)}>
                        {turningOn.has(x.archived) ? "ON にしています…" : "ON にする"}
                      </button>
                    )}
                    {!x.local && !x.archived && x.model && (
                      <button type="button" className="btn small" onClick={() => void download(x)} disabled={!ctx.hasComfyDir || !f || busy}>
                        {busy ? "ダウンロード中" : "ダウンロードして配置"}
                      </button>
                    )}
                    {x.model && (
                      <button type="button" className="btn small" onClick={() => onOpenSite(`${site}/models/${x.model!.id}${x.versionId ? `?modelVersionId=${x.versionId}` : ""}`)}>
                        ページを開く
                      </button>
                    )}
                    {!x.model && !x.local && !x.archived && name && (
                      <button type="button" className="btn small" onClick={() => onOpenSite(modelSearchUrl(site, name))} title="名前しか書かれていないので、Civitai のモデルの検索で探します（同じ名前とは限りません）">
                        サイトで探す
                      </button>
                    )}
                  </div>
                )}
              </li>
            );
          })}
        </ul>
      )}
      {missing.length > 1 && (
        <button type="button" className="btn" onClick={() => void downloadAll()} disabled={!ctx.hasComfyDir}>
          足りないものをまとめてダウンロード（{missing.length} 件）
        </button>
      )}
      {res && missing.length > 0 && !ctx.hasComfyDir && <span className="ref-sub">ダウンロードには、設定で ComfyUI のインストール先を指定してください。</span>}
      {gaps && gaps.off.length + gaps.absent.length > 0 && (
        <span className="ref-sub">
          OFF の LoRA・手持ちにない LoRA も焼成の画面に入れます（ComfyUI にそろうまで焼けません）。ここで ON にする・ダウンロードすると、焼成の画面で自動で当てはまります。手持ちにないモデル（Checkpoint）は入れず、焼成の画面で選んでいるモデルのままです。
        </span>
      )}
      {error && <span className="bad-text">{error}</span>}
    </div>
  );
}
