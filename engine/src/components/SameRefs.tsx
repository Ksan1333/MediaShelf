// 窯出しの画像の詳細に出す「同じ設定の作例」: その画像のもとになった作例や、プロンプト・モデルなどが同じ作例。
// 近い順に 1 列の小さな縮小版で並べ（欄の幅に入るぶんだけ。重なりと同じ設定はポインターを当てると出る）、
// 押すと作例のビュワーで開く（閉じると、この画像の詳細に戻る）。
import { useEffect, useState } from "react";
import { api, type ImageRecord, type SameRef } from "../lib/api";
import { RefThumb } from "./RefMedia";

/** 一度に並べる数（入りきらないぶんと残りは、ビュワーで見る） */
const SHOWN = 12;

export function SameRefs({ img, onOpen }: { img: ImageRecord; onOpen: (list: SameRef[], index: number) => void }) {
  const [list, setList] = useState<SameRef[] | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let alive = true;
    setList(null);
    setError(null);
    api
      .refsLikeImage(img.id)
      .then((l) => alive && setList(l))
      .catch((e) => {
        if (!alive) return;
        setList([]);
        setError(String(e));
      });
    return () => {
      alive = false;
    };
  }, [img.id]);

  return (
    <div className="viewer-section same-refs-section">
      <div className="viewer-section-head">
        <h3>同じ設定の作例{list && list.length > 0 ? `（${list.length}）` : ""}</h3>
        {list && list.length > 0 && (
          <button type="button" className="btn small" onClick={() => onOpen(list, 0)} title="近い順に、作例のビュワーですべて見ます">
            ビュワーで見る
          </button>
        )}
      </div>
      {list === null ? (
        <p className="muted" style={{ margin: 0 }}>
          探しています…
        </p>
      ) : error ? (
        <p className="error" style={{ margin: 0 }}>
          {error}
        </p>
      ) : list.length === 0 ? (
        <p className="muted" style={{ margin: 0 }}>
          プロンプトやモデルが同じ作例はありません（サイトの画面で Civitai の画像を保存すると増えます）。
        </p>
      ) : (
        <ul className="same-refs">
          {list.slice(0, SHOWN).map((m, i) => {
            const pct = Math.round(m.promptMatch * 100);
            const same = m.same.length > 0 ? `同じ: ${m.same.join("・")}` : "ほかの設定は違います";
            return (
              <li key={m.id}>
                <button type="button" className="same-ref" onClick={() => onOpen(list, i)} title={`プロンプト ${pct}%・${same}\n${m.prompt || "プロンプトなし"}`} aria-label={`プロンプト ${pct}%・${same}`}>
                  <RefThumb r={m} compact />
                  <span className="same-ref-pct">{pct}%</span>
                </button>
              </li>
            );
          })}
        </ul>
      )}
    </div>
  );
}
