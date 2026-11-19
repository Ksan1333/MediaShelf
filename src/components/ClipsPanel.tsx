// ろくろの動画（窯出しの「動画」のタブ・ろくろの画面の結果）。カーソルを乗せると音なしで再生し、開くと詳しく見られる。
import { useCallback, useEffect, useRef, useState } from "react";
import { revealItemInDir } from "@tauri-apps/plugin-opener";
import { api, fileUrl, onEvent, TIERS, type Clip, type ClipCounts, type ClipFilter, type RokuroUpdate } from "../lib/api";
import { Icon } from "./icons";
import { ask, openMenu, toast } from "./Overlay";
import { fmtShot, StarSelect } from "./OutDetail";

/** 動画の判定の名前（画面に出す） */
export const CLIP_VERDICT: Record<Clip["verdict"], string> = {
  shaped: "挽き上がり",
  slumped: "へたり",
  failed: "失敗",
};

export const tierLabel = (t: string) => TIERS.find((x) => x.value === t)?.label ?? t;

/** 長さ（秒） */
export const clipSeconds = (c: Clip) => (c.fps > 0 ? c.frames / c.fps : 0);

/** 動画の操作（続き・挽き直しは、窯が空いていればすぐ、使っていれば予約に入れる） */
export function useClipOps(onChanged: () => void) {
  const rate = async (c: Clip, n: number) => {
    const rating = c.rating === n ? 0 : n;
    await api.setClipRating(c.id, rating).catch((e) => toast(String(e), "bad"));
    onChanged();
  };
  const adopt = async (c: Clip) => {
    await api.setClipAdopted(c.id, !c.adopted).catch((e) => toast(String(e), "bad"));
    onChanged();
  };
  const verdict = async (c: Clip, v: "shaped" | "slumped") => {
    await api.setClipVerdict(c.id, v).catch((e) => toast(String(e), "bad"));
    onChanged();
  };
  const cont = async (c: Clip, motion: string | null = null) => {
    try {
      const [started] = await api.rokuroContinue(c.id, motion, true);
      toast(started ? "続きを挽き始めました（焼成の画面の img2vid のタブで進み具合を見られます）" : "窯を使っているので、続きを予約に入れました", "good");
    } catch (e) {
      toast(String(e), "bad");
    }
  };
  const rethrow = async (c: Clip) => {
    try {
      const [started] = await api.rokuroRethrow(c.id, true);
      toast(started ? "同じ設定（シードは新しく）で挽き始めました" : "窯を使っているので、挽き直しを予約に入れました", "good");
    } catch (e) {
      toast(String(e), "bad");
    }
  };
  const reveal = (c: Clip) => revealItemInDir(c.path).catch((e) => toast(String(e), "bad"));
  const remove = async (cs: Clip[]) => {
    if (cs.length === 0) return;
    const ok = await ask({
      title: cs.length === 1 ? "この動画をごみ箱へ移しますか？" : `${cs.length} 本の動画をごみ箱へ移しますか？`,
      message: "動画と、そのコマの画像をごみ箱へ移し、記録から外します。",
      ok: "ごみ箱へ移す",
      danger: true,
    });
    if (!ok) return;
    try {
      const n = await api.deleteClips(cs.map((c) => c.id));
      toast(`${n} 本をごみ箱へ移しました`, "good");
    } catch (e) {
      toast(String(e), "bad");
    }
    onChanged();
  };
  return { rate, adopt, verdict, cont, rethrow, reveal, remove };
}

type Ops = ReturnType<typeof useClipOps>;

/** 右クリックのメニュー */
function clipMenu(e: React.MouseEvent, c: Clip, ops: Ops, open: () => void) {
  openMenu(e, [
    { label: "開く", onSelect: open },
    { label: c.adopted ? "採用を外す" : "採用する", onSelect: () => void ops.adopt(c) },
    c.verdict === "slumped"
      ? { label: "挽き上がりに戻す", onSelect: () => void ops.verdict(c, "shaped") }
      : { label: "へたりにする", onSelect: () => void ops.verdict(c, "slumped"), disabled: c.verdict === "failed" },
    "separator",
    { label: "続きを挽く", onSelect: () => void ops.cont(c), disabled: c.verdict === "failed" || c.segments > 4 },
    { label: "挽き直す（シードを変える）", onSelect: () => void ops.rethrow(c) },
    "separator",
    { label: "エクスプローラーで表示", onSelect: () => void ops.reveal(c), disabled: c.verdict === "failed" },
    { label: "ごみ箱へ移す", onSelect: () => void ops.remove([c]), danger: true },
  ]);
}

/** 一覧の 1 本。カーソルを乗せると音なしで再生する */
export function ClipCard({ clip, ops, onOpen, picked, onPick }: { clip: Clip; ops: Ops; onOpen: () => void; picked?: boolean; onPick?: (e: React.MouseEvent) => void }) {
  const video = useRef<HTMLVideoElement>(null);
  const failed = clip.verdict === "failed";
  const poster = clip.thumbPath ? fileUrl(clip.thumbPath) : undefined;
  return (
    <div
      className={`clip-card${picked ? " picked" : ""}${clip.verdict !== "shaped" ? ` is-${clip.verdict}` : ""}`}
      role="button"
      tabIndex={0}
      aria-label={`動画 ${fmtShot(clip.createdAt)}（${CLIP_VERDICT[clip.verdict]}）`}
      onClick={(e) => (onPick && (e.ctrlKey || e.shiftKey) ? onPick(e) : onOpen())}
      onKeyDown={(e) => {
        if (e.key === "Enter") onOpen();
      }}
      onContextMenu={(e) => clipMenu(e, clip, ops, onOpen)}
      onMouseEnter={() => video.current?.play().catch(() => {})}
      onMouseLeave={() => {
        const v = video.current;
        if (v) {
          v.pause();
          v.currentTime = 0;
        }
      }}
    >
      <div className="clip-media" style={{ aspectRatio: `${clip.width || 16} / ${clip.height || 9}` }}>
        {failed ? (
          <div className="clip-failed">{clip.reasons[0] ?? "挽けませんでした"}</div>
        ) : (
          <video ref={video} src={fileUrl(clip.path)} poster={poster} muted loop playsInline preload="none" />
        )}
        {clip.adopted && <span className="clip-badge adopted">採用</span>}
        {clip.verdict === "slumped" && <span className="clip-badge slumped">へたり</span>}
        {clip.segments > 1 && <span className="clip-badge joined">つなぎ {clip.segments}</span>}
      </div>
      <div className="clip-meta">
        <span>{fmtShot(clip.createdAt)}</span>
        <span>
          {tierLabel(clip.tier)}・{clipSeconds(clip).toFixed(1)} 秒
        </span>
        {clip.rating > 0 && <span className="clip-stars" aria-label={`★${clip.rating}`}>{"★".repeat(clip.rating)}</span>}
      </div>
    </div>
  );
}

/** 詳しく見る（繰り返し再生。Space・, .・← →・1〜5・Esc） */
export function ClipDetail({ clips, index, ops, onIndex, onClose }: { clips: Clip[]; index: number; ops: Ops; onIndex: (i: number) => void; onClose: () => void }) {
  const clip = clips[index];
  const video = useRef<HTMLVideoElement>(null);
  const [motion, setMotion] = useState("");
  useEffect(() => setMotion(""), [clip?.id]);

  const step = useCallback(
    (dir: number) => {
      const v = video.current;
      if (!v || !clip) return;
      v.pause();
      v.currentTime = Math.max(0, Math.min(v.duration || 0, v.currentTime + dir / Math.max(1, clip.fps)));
    },
    [clip],
  );

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (!clip) return;
      const t = e.target as HTMLElement | null;
      if (t && (t.tagName === "INPUT" || t.tagName === "TEXTAREA")) {
        if (e.key === "Escape") t.blur();
        return;
      }
      const v = video.current;
      if (e.key === "Escape") onClose();
      else if (e.key === " ") {
        e.preventDefault();
        if (v) (v.paused ? v.play().catch(() => {}) : v.pause());
      } else if (e.key === ",") step(-1);
      else if (e.key === ".") step(1);
      else if (e.key === "ArrowLeft" && index > 0) onIndex(index - 1);
      else if (e.key === "ArrowRight" && index < clips.length - 1) onIndex(index + 1);
      else if (/^[0-5]$/.test(e.key)) void ops.rate({ ...clip, rating: -1 }, Number(e.key));
      else return;
      e.preventDefault();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [clip, index, clips.length, onIndex, onClose, ops, step]);

  if (!clip) return null;
  const failed = clip.verdict === "failed";
  let metrics: Record<string, unknown> | null = null;
  try {
    metrics = clip.metrics ? JSON.parse(clip.metrics) : null;
  } catch {
    metrics = null;
  }
  return (
    <div className="clip-viewer" role="dialog" aria-modal="true" aria-label="動画を詳しく見る">
      <div className="clip-viewer-stage" onClick={(e) => e.target === e.currentTarget && onClose()}>
        {failed ? (
          <div className="clip-failed big">{clip.reasons.join("・") || "挽けませんでした"}</div>
        ) : (
          <video key={clip.id} ref={video} src={fileUrl(clip.path)} autoPlay loop controls muted playsInline />
        )}
        <button type="button" className="icon-btn clip-viewer-close" onClick={onClose} title="閉じる（Esc）" aria-label="閉じる">
          <Icon name="close" size={18} />
        </button>
        {index > 0 && (
          <button type="button" className="icon-btn clip-viewer-prev" onClick={() => onIndex(index - 1)} title="前の動画（←）" aria-label="前の動画">
            <Icon name="back" size={20} />
          </button>
        )}
        {index < clips.length - 1 && (
          <button type="button" className="icon-btn clip-viewer-next" onClick={() => onIndex(index + 1)} title="次の動画（→）" aria-label="次の動画">
            <Icon name="forward" size={20} />
          </button>
        )}
      </div>
      <aside className="clip-viewer-side">
        <h2 className="clip-viewer-title">
          {fmtShot(clip.createdAt)}
          <small>
            {index + 1} / {clips.length}
          </small>
        </h2>
        <div className="clip-tags">
          <span className={`chip${clip.verdict === "shaped" ? " accent" : ""}`}>{CLIP_VERDICT[clip.verdict]}</span>
          {clip.adopted && <span className="chip accent">採用</span>}
          <span className="chip">{tierLabel(clip.tier)}</span>
          <span className="chip">
            {clip.width}×{clip.height}・{clip.frames} コマ・{clip.fps}fps
          </span>
          {clip.segments > 1 && <span className="chip">{clip.segments} 本つなぎ</span>}
          {clip.fast && <span className="chip">速く挽く</span>}
        </div>
        {/* 動画の★は★5 まで（神はない）。プルダウンで選んだ★をそのまま付ける */}
        <StarSelect value={clip.rating} god={false} onRate={(n) => void ops.rate({ ...clip, rating: -1 }, n)} />
        <dl className="clip-facts">
          <dt>動き</dt>
          <dd className="clip-motion">{clip.motion || "（なし）"}</dd>
          {clip.reasons.length > 0 && (
            <>
              <dt>へたりの理由</dt>
              <dd>{clip.reasons.join("・")}</dd>
            </>
          )}
          <dt>シード</dt>
          <dd>{clip.seed ?? "—"}</dd>
          <dt>ステップ・CFG</dt>
          <dd>
            {clip.steps ?? "—"}・{clip.cfg ?? "—"}
          </dd>
          {clip.elapsedMs != null && (
            <>
              <dt>かかった時間</dt>
              <dd>{Math.round(clip.elapsedMs / 1000)} 秒</dd>
            </>
          )}
          {metrics && typeof metrics.drift === "number" && (
            <>
              <dt>元の絵からの離れ</dt>
              <dd>{(metrics.drift as number).toFixed(3)}</dd>
            </>
          )}
        </dl>
        <div className="row-actions">
          <button type="button" className={`btn${clip.adopted ? " soft" : ""}`} onClick={() => void ops.adopt(clip)} disabled={failed}>
            {clip.adopted ? "採用を外す" : "採用する"}
          </button>
          {clip.verdict === "slumped" ? (
            <button type="button" className="btn" onClick={() => void ops.verdict(clip, "shaped")}>
              挽き上がりに戻す
            </button>
          ) : (
            <button type="button" className="btn" onClick={() => void ops.verdict(clip, "slumped")} disabled={failed}>
              へたりにする
            </button>
          )}
        </div>
        <div className="field">
          <label htmlFor="clip-next-motion">続きの動き（空なら同じ動き）</label>
          <textarea id="clip-next-motion" className="textarea" rows={2} value={motion} onChange={(e) => setMotion(e.target.value)} placeholder="英語で書きます。例: She turns around and walks away." />
        </div>
        <div className="row-actions">
          <button type="button" className="btn soft" onClick={() => void ops.cont(clip, motion.trim() || null)} disabled={failed || clip.segments > 4} title="最後のコマから続きを挽いて、つないだ動画を作ります（4 回まで）">
            続きを挽く
          </button>
          <button type="button" className="btn" onClick={() => void ops.rethrow(clip)} title="同じ設定で、シードを変えて挽き直します">
            挽き直す
          </button>
        </div>
        <div className="row-actions">
          <button type="button" className="btn" onClick={() => void ops.reveal(clip)} disabled={failed}>
            エクスプローラーで表示
          </button>
          <button
            type="button"
            className="btn danger"
            onClick={async () => {
              await ops.remove([clip]);
              if (clips.length <= 1) onClose();
              else if (index >= clips.length - 1) onIndex(index - 1);
            }}
          >
            ごみ箱へ
          </button>
        </div>
        <p className="muted">Space で再生・停止、「,」「.」で 1 コマ戻る・進む、← → で前後の動画、1〜5 で★、Esc で閉じる</p>
      </aside>
    </div>
  );
}

const TABS: { value: NonNullable<ClipFilter["verdict"]> | "all"; label: string; count: (c: ClipCounts) => number }[] = [
  { value: "all", label: "挽き上がり", count: (c) => c.shaped },
  { value: "adopted", label: "採用", count: (c) => c.adopted },
  { value: "slumped", label: "へたり", count: (c) => c.slumped },
  { value: "failed", label: "失敗", count: (c) => c.failed },
];

/** 窯出しの「動画」のタブ */
export function ClipsPanel({ imageId, onClearImage, onOpenRokuro }: { imageId?: number | null; onClearImage?: () => void; onOpenRokuro?: () => void }) {
  const [tab, setTab] = useState<(typeof TABS)[number]["value"]>("all");
  const [clips, setClips] = useState<Clip[]>([]);
  const [counts, setCounts] = useState<ClipCounts>({ shaped: 0, slumped: 0, adopted: 0, failed: 0 });
  const [loaded, setLoaded] = useState(false);
  const [open, setOpen] = useState<number | null>(null);
  const [picked, setPicked] = useState<Set<number>>(new Set());

  const reload = useCallback(() => {
    api
      .listClips({ verdict: tab === "all" ? null : tab, imageId: imageId ?? null, limit: 600 })
      .then((list) => {
        setClips(list);
        setLoaded(true);
      })
      .catch(() => setLoaded(true));
    api.clipCounts().then(setCounts).catch(() => {});
  }, [tab, imageId]);
  useEffect(reload, [reload]);
  // 1 本できるたびに読み直す
  useEffect(
    () =>
      onEvent<RokuroUpdate>("rokuro-update", (u) => {
        if (u.phase === "clip" || u.phase === "done") reload();
      }),
    [reload],
  );
  const ops = useClipOps(reload);
  const pickedClips = clips.filter((c) => picked.has(c.id));

  return (
    <div className="stack wide">
      <div className="out-toolbar">
        <div className="pill-tabs" role="tablist" aria-label="表示する動画">
          {TABS.map((t) => (
            <button
              key={t.value}
              type="button"
              role="tab"
              aria-selected={tab === t.value}
              onClick={() => {
                setTab(t.value);
                setPicked(new Set());
              }}
            >
              {t.label}
              <span className="pill-count">{t.count(counts).toLocaleString()}</span>
            </button>
          ))}
        </div>
        {imageId != null && (
          <span className="chip accent">
            この画像の動画だけ
            <button type="button" className="chip-x" onClick={onClearImage} aria-label="絞り込みを外す" title="絞り込みを外す">
              ×
            </button>
          </span>
        )}
        {pickedClips.length > 0 && (
          <div className="out-tools">
            <span className="muted">{pickedClips.length} 本を選んでいます</span>
            <button type="button" className="btn" onClick={() => void Promise.all(pickedClips.map((c) => api.setClipAdopted(c.id, true))).then(reload)}>
              まとめて採用
            </button>
            <button type="button" className="btn danger" onClick={() => void ops.remove(pickedClips).then(() => setPicked(new Set()))}>
              ごみ箱へ
            </button>
            <button type="button" className="btn" onClick={() => setPicked(new Set())}>
              選ぶのをやめる
            </button>
          </div>
        )}
      </div>
      {clips.length === 0 ? (
        loaded && (
          <section className="card empty-card">
            <p style={{ margin: 0 }}>
              {tab === "all" ? "まだ動画がありません。画像をろくろに掛けると、ここに並びます。" : `${TABS.find((t) => t.value === tab)?.label}の動画はありません。`}
            </p>
            {tab === "all" && onOpenRokuro && (
              <div className="row-actions">
                <button type="button" className="btn soft" onClick={onOpenRokuro}>
                  ろくろを開く
                </button>
              </div>
            )}
          </section>
        )
      ) : (
        <div className="clip-grid">
          {clips.map((c, i) => (
            <ClipCard
              key={c.id}
              clip={c}
              ops={ops}
              onOpen={() => setOpen(i)}
              picked={picked.has(c.id)}
              onPick={() =>
                setPicked((cur) => {
                  const next = new Set(cur);
                  if (next.has(c.id)) next.delete(c.id);
                  else next.add(c.id);
                  return next;
                })
              }
            />
          ))}
        </div>
      )}
      {clips.length > 0 && <p className="muted">Ctrl を押しながらクリックすると、まとめて選べます。右クリックで操作のメニュー。</p>}
      {open != null && clips[open] && <ClipDetail clips={clips} index={open} ops={ops} onIndex={setOpen} onClose={() => setOpen(null)} />}
    </div>
  );
}
