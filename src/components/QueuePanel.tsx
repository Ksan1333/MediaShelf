// 焼成キュー: 予約した焼成を順番に（時刻指定があればその時刻から）焼く。
import { useCallback, useEffect, useState } from "react";
import { api, onEvent, type QueueItem } from "../lib/api";
import { openMenu, toast } from "./Overlay";

const STATUS: Record<string, string> = {
  pending: "待ち",
  running: "焼成中",
  done: "焼き終わり",
  gave_up: "上限で終了",
  cancelled: "中止",
  error: "止まりました",
};

const timeText = (secs: number) =>
  new Date(secs * 1000).toLocaleString("ja-JP", { month: "numeric", day: "numeric", hour: "2-digit", minute: "2-digit" });

/**
 * 窯のカードに出す、待っている予約の数（窯出しでまとめて焼き直したものも入る）。
 * 予約の一覧は「そのほかの設定」の中にあるので、「予約を見る」でそこを開いて送る
 */
export function QueueNote({ refreshKey }: { refreshKey: number }) {
  const [note, setNote] = useState<{ paused: boolean; pending: number } | null>(null);
  const reload = useCallback(() => {
    api
      .listQueue()
      .then((v) => setNote({ paused: v.paused, pending: v.items.filter((i) => i.status === "pending").length }))
      .catch(() => {});
  }, []);
  useEffect(reload, [reload, refreshKey]);
  useEffect(() => onEvent("queue-update", reload), [reload]);
  if (!note || note.pending === 0) return null;
  return (
    <p className="kiln-queue" role="status">
      <span>
        焼成の予約が {note.pending} 件あります{note.paused ? "（一時停止中。再開するまで焼きません）" : "（窯が空きしだい、1 件ずつ焼きます）"}
      </span>
      <button type="button" className="btn small" onClick={openQueue}>
        予約を見る
      </button>
    </p>
  );
}

/** 「そのほかの設定」を開いて、予約の一覧へ送る */
function openQueue() {
  const head = document.getElementById("more-queue");
  const fold = head?.closest("details");
  if (fold && !fold.open) fold.open = true;
  requestAnimationFrame(() => head?.scrollIntoView({ behavior: "smooth", block: "start" }));
}

export function QueuePanel({ refreshKey }: { refreshKey: number }) {
  const [items, setItems] = useState<QueueItem[]>([]);
  const [paused, setPaused] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const reload = useCallback(() => {
    api
      .listQueue()
      .then((v) => {
        setItems(v.items);
        setPaused(v.paused);
      })
      .catch(() => {});
  }, []);

  useEffect(reload, [reload, refreshKey]);
  useEffect(() => onEvent("queue-update", reload), [reload]);

  async function act(fn: () => Promise<unknown>) {
    setError(null);
    try {
      await fn();
    } catch (e) {
      setError(String(e));
    }
    reload();
  }

  const pending = items.filter((i) => i.status === "pending");
  if (items.length === 0) return null;
  return (
    <section className="card">
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", gap: 8, flexWrap: "wrap" }}>
        <h2>焼成の予約（{pending.length} 件待ち）</h2>
        <div style={{ display: "flex", gap: 8 }}>
          <button type="button" className={paused ? "btn primary" : "btn"} onClick={() => act(() => api.setQueuePaused(!paused))}>
            {paused ? "予約を再開する" : "予約を一時停止"}
          </button>
          {items.some((i) => !["pending", "running"].includes(i.status)) && (
            <button type="button" className="btn" onClick={() => act(api.clearFinishedQueue)}>
              終わったものを消す
            </button>
          )}
        </div>
      </div>
      {paused && (
        <span className="muted">
          一時停止中です。焼成を中止したとき・エラーで止まったときも、続けて次を始めないよう一時停止します。
        </span>
      )}
      {error && <span className="error" style={{ margin: 0 }}>{error}</span>}
      <ol style={{ margin: 0, padding: 0, listStyle: "none", display: "grid", gap: 8 }}>
        {items.map((q) => {
          const idx = pending.findIndex((p) => p.id === q.id);
          return (
            <li
              key={q.id}
              style={{ display: "flex", justifyContent: "space-between", gap: 8, alignItems: "center", flexWrap: "wrap" }}
              onContextMenu={(e) =>
                openMenu(e, [
                  { label: "前へ", onSelect: () => void act(() => api.moveQueued(q.id, true)), disabled: q.status !== "pending" || idx <= 0 },
                  { label: "後ろへ", onSelect: () => void act(() => api.moveQueued(q.id, false)), disabled: q.status !== "pending" || idx === pending.length - 1 },
                  "separator",
                  { label: paused ? "予約を再開する" : "予約を一時停止", onSelect: () => void act(() => api.setQueuePaused(!paused)) },
                  { label: "名前をコピー", onSelect: () => void navigator.clipboard.writeText(q.label).then(() => toast("名前をコピーしました", "good")), disabled: !q.label },
                  { label: "終わったものを消す", onSelect: () => void act(api.clearFinishedQueue), disabled: !items.some((i) => !["pending", "running"].includes(i.status)) },
                  "separator",
                  { label: "この予約を取り消す", onSelect: () => void act(() => api.cancelQueued(q.id)), disabled: q.status !== "pending", danger: true },
                ])
              }
            >
              <div style={{ display: "grid", gap: 2, minWidth: 0, flex: 1 }}>
                <span style={{ fontSize: 14, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }} title={q.label}>
                  {q.label || "（本文なし）"}
                </span>
                <span className="muted" style={{ fontSize: 13 }}>
                  {STATUS[q.status] ?? q.status}・{q.kind === "rokuro" ? "ろくろ" : `${q.target} 枚`}
                  {q.scheduledAt && q.status === "pending" && `・${timeText(q.scheduledAt)} から`}
                  {q.message && `・${q.message}`}
                </span>
              </div>
              {q.status === "pending" && (
                <div style={{ display: "flex", gap: 4 }}>
                  <button type="button" className="btn" aria-label="前へ" disabled={idx <= 0} onClick={() => act(() => api.moveQueued(q.id, true))}>
                    ↑
                  </button>
                  <button
                    type="button"
                    className="btn"
                    aria-label="後ろへ"
                    disabled={idx === pending.length - 1}
                    onClick={() => act(() => api.moveQueued(q.id, false))}
                  >
                    ↓
                  </button>
                  <button type="button" className="btn" onClick={() => act(() => api.cancelQueued(q.id))}>
                    取り消す
                  </button>
                </div>
              )}
            </li>
          );
        })}
      </ol>
    </section>
  );
}
