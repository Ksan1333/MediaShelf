// 窯が使われているか（本番の焼成か試し焼きか、どこまで進んだか）。サイドバーと焼成画面で使う。
// 本番と試し焼きは同じ窯（ComfyUI）を使うので、どちらかが動いている間はもう一方を始められない。
import { useEffect, useState } from "react";
import { api, onEvent, type RunUpdate, type UpscaleStatus, type XyUpdate } from "./api";

export interface KilnActivity {
  /** unknown: 画面を開く前から動いていて、どちらか分からない */
  kind: "fire" | "xy" | "unknown";
  /** もとの画像から焼いている（img2img）。unknown のときは分からないので null */
  img2img: boolean | null;
  /** 冷めるのを待っている */
  paused: boolean;
  done: number;
  total: number;
}

export function useKilnActivity(): KilnActivity | null {
  const [activity, setActivity] = useState<KilnActivity | null>(null);
  useEffect(() => {
    let heard = false;
    api
      .isRunning()
      .then((running) => {
        if (running && !heard) setActivity({ kind: "unknown", img2img: null, paused: false, done: 0, total: 0 });
      })
      .catch(() => {});
    const offRun = onEvent<RunUpdate>("run-update", (u) => {
      heard = true;
      if (u.phase === "notice") return;
      setActivity(u.phase === "firing" || u.phase === "paused" ? { kind: "fire", img2img: u.img2img, paused: u.phase === "paused", done: u.fired, total: u.target } : null);
    });
    const offXy = onEvent<XyUpdate>("xy-update", (u) => {
      heard = true;
      setActivity(u.phase === "firing" || u.phase === "paused" ? { kind: "xy", img2img: u.img2img, paused: u.phase === "paused", done: u.done, total: u.total } : null);
    });
    return () => {
      offRun();
      offXy();
    };
  }, []);
  return activity;
}

/** 窯出しのアップスケールの順番待ち（焼成の画面・サイドバー・窯出しで使う）。読めるまでは null */
export function useUpscaleQueue(): UpscaleStatus | null {
  const [status, setStatus] = useState<UpscaleStatus | null>(null);
  useEffect(() => {
    let heard = false;
    api
      .upscaleStatus()
      .then((s) => {
        if (!heard) setStatus(s);
      })
      .catch(() => {});
    return onEvent<UpscaleStatus>("upscale-queue", (s) => {
      heard = true;
      setStatus(s);
    });
  }, []);
  return status;
}

/** 順番待ちが動いているか（いまの 1 枚か、待っているものがある） */
export const upscaleActive = (s: UpscaleStatus | null): s is UpscaleStatus => !!s && (s.current != null || s.pending.length > 0);

/** いま何枚目か（いまの 1 枚も数える） */
export const upscaleOrdinal = (s: UpscaleStatus) => Math.min(s.total, s.done + s.failed + (s.current != null ? 1 : 0));

/** 順番待ちのようすを一言で（焼成の画面・サイドバーの印の説明） */
export function upscaleText(s: UpscaleStatus): string {
  const left = s.pending.length;
  if (s.current != null) return `窯出しの画像をアップスケールしています（${upscaleOrdinal(s)} / ${s.total} 枚目）`;
  if (s.waiting === "run") return `焼成が終わったら、窯出しの画像をアップスケールします（あと ${left} 枚）`;
  if (s.waiting === "heat") return `窯が熱いので、冷めてからアップスケールします（あと ${left} 枚）`;
  if (s.waiting === "comfy") return `ComfyUI に接続できたら、アップスケールします（あと ${left} 枚）`;
  return `アップスケールを始めます（${left} 枚）`;
}

/** 順番待ちが空になったときの知らせ（済んだ・できなかった・やめた枚数） */
export function upscaleSummary(s: UpscaleStatus): { message: string; kind: "good" | "warn" | "bad" | "info" } | null {
  const parts: string[] = [];
  if (s.done > 0) parts.push(s.done === 1 && s.total === 1 ? "アップスケールしました" : `${s.done} 枚をアップスケールしました`);
  if (s.failed > 0) parts.push(`${s.done > 0 || s.failed > 1 ? `${s.failed} 枚は` : ""}アップスケールできませんでした: ${s.error ?? "理由が分かりません"}`);
  if (s.dropped > 0) parts.push(`残りの ${s.dropped} 枚はやめました`);
  if (parts.length === 0) return null;
  return { message: parts.join("。"), kind: s.failed > 0 ? "bad" : s.dropped > 0 ? "info" : "good" };
}
