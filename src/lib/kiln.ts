// 窯が使われているか（本番の焼成か試し焼きか、どこまで進んだか）。サイドバーと焼成画面で使う。
// 本番と試し焼きは同じ窯（ComfyUI）を使うので、どちらかが動いている間はもう一方を始められない。
import { useEffect, useState } from "react";
import { api, onEvent, type RunUpdate, type XyUpdate } from "./api";

export interface KilnActivity {
  /** unknown: 画面を開く前から動いていて、どちらか分からない */
  kind: "fire" | "xy" | "unknown";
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
        if (running && !heard) setActivity({ kind: "unknown", paused: false, done: 0, total: 0 });
      })
      .catch(() => {});
    const offRun = onEvent<RunUpdate>("run-update", (u) => {
      heard = true;
      if (u.phase === "notice") return;
      setActivity(u.phase === "firing" || u.phase === "paused" ? { kind: "fire", paused: u.phase === "paused", done: u.fired, total: u.target } : null);
    });
    const offXy = onEvent<XyUpdate>("xy-update", (u) => {
      heard = true;
      setActivity(u.phase === "firing" || u.phase === "paused" ? { kind: "xy", paused: u.phase === "paused", done: u.done, total: u.total } : null);
    });
    return () => {
      offRun();
      offXy();
    };
  }, []);
  return activity;
}
