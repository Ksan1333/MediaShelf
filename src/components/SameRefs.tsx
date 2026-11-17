// 窯出しの画像の詳細に出す「同じ設定の作例」: その画像のもとになった作例や、プロンプト・モデルなどが同じ作例。
// 近い順に並べ、押すと作例のビュワーで開く（閉じると、この画像の詳細に戻る）。
import { useEffect, useState } from "react";
import { api, type ImageRecord, type SameRef } from "../lib/api";
import { RefThumb } from "./RefMedia";

/** 一度に並べる数（残りはビュワーで見る） */
const SHOWN = 8;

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
    <div className="viewer-section">
      <div className="viewer-section-head">
        <h3>同じ設定の作例{list && list.length > 0 ? `（${list.length}）` : ""}</h3>
        {list && list.length > 0 && (
          <button type="button" className="btn small" onClick={() => onOpen(list, 0)} title="近い順に、作例のビュワーで見ます">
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
          プロンプトやモデルが同じ作例は見つかりませんでした。作例は、サイトの画面で Civitai の画像を保存すると増えます。
        </p>
      ) : (
        <ul className="same-refs">
          {list.slice(0, SHOWN).map((m, i) => (
            <li key={m.id}>
              <button type="button" className="same-ref" onClick={() => onOpen(list, i)} title={m.prompt || "プロンプトなし"}>
                <RefThumb r={m} compact />
                <span className="same-ref-text">
                  <strong>プロンプト {Math.round(m.promptMatch * 100)}%</strong>
                  <span>{m.same.length > 0 ? `同じ: ${m.same.join("・")}` : "ほかの設定は違います"}</span>
                </span>
              </button>
            </li>
          ))}
        </ul>
      )}
      {list && list.length > SHOWN && <span className="muted">ほかの {list.length - SHOWN} 件は「ビュワーで見る」で見られます</span>}
    </div>
  );
}
