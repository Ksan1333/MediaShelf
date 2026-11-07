// 窯出し画面: 焼いた画像を「焼き上がり」と「ひび割れ・素焼き」に分けて一覧する。
// 誤判定は手で直せる（直した結果は将来、破綻判定の学習データに使う）。
import { useCallback, useEffect, useState } from "react";
import { api, fileUrl, onEvent, VERDICT_LABEL, type Counts, type FirePreset, type ImageFilter, type ImageRecord, type Verdict } from "../lib/api";

interface Props {
  /** 「同じ設定で再生成」「シードだけ変える」が押されたとき */
  onRegenerate: (preset: FirePreset) => void;
}

const TABS: { value: ImageFilter; label: (c: Counts) => string }[] = [
  { value: "fired", label: (c) => `焼き上がり ${c.fired}` },
  { value: "rejected", label: (c) => `ひび割れ・素焼き ${c.cracked + c.bisque}` },
  { value: "all", label: (c) => `すべて ${c.fired + c.cracked + c.bisque}` },
];

export function KilnOutScreen({ onRegenerate }: Props) {
  const [filter, setFilter] = useState<ImageFilter>("fired");
  const [images, setImages] = useState<ImageRecord[]>([]);
  const [counts, setCounts] = useState<Counts>({ fired: 0, cracked: 0, bisque: 0 });
  const [selected, setSelected] = useState<ImageRecord | null>(null);
  const [error, setError] = useState<string | null>(null);

  const reload = useCallback(() => {
    api.listImages(filter).then(setImages).catch((e) => setError(String(e)));
    api.imageCounts().then(setCounts).catch(() => {});
  }, [filter]);

  useEffect(reload, [reload]);
  // 焼成中に新しい画像が出たら一覧を更新する
  useEffect(() => onEvent<{ last: unknown }>("run-update", (u) => u.last && reload()), [reload]);

  async function changeVerdict(img: ImageRecord, verdict: Verdict) {
    await api.setImageVerdict(img.id, verdict);
    setSelected({ ...img, verdict });
    reload();
  }

  /** 画像に埋め込まれた設定を読み、焼成画面へ渡す。keepSeed が false ならシードは毎回新しくする。 */
  async function regenerate(img: ImageRecord, keepSeed: boolean) {
    try {
      const s = await api.imageSummary(img.id);
      onRegenerate({
        body: s.positive ?? img.positive,
        checkpoint: s.checkpoint,
        seed: keepSeed ? (s.seed ?? img.seed) : null,
        size: s.width && s.height ? [s.width, s.height] : [img.width, img.height],
        steps: s.steps,
        cfg: s.cfg,
        loras: s.loras ?? [],
      });
    } catch (e) {
      setError(String(e));
    }
  }

  async function rate(img: ImageRecord, rating: number) {
    const next = img.rating === rating ? 0 : rating;
    await api.setImageRating(img.id, next);
    setSelected({ ...img, rating: next });
    reload();
  }

  return (
    <>
      <h1 className="page-title">
        窯出し<small>焼き上がった画像</small>
      </h1>
      <div className="tabs" role="tablist" aria-label="表示する画像">
        {TABS.map((t) => (
          <button
            key={t.value}
            type="button"
            role="tab"
            aria-selected={filter === t.value}
            onClick={() => {
              setFilter(t.value);
              setSelected(null);
            }}
          >
            {t.label(counts)}
          </button>
        ))}
      </div>
      {error && <p className="error">{error}</p>}

      <div className="columns">
        <div className="col-main">
          {images.length === 0 ? (
            <section className="card">
              <h2>窯は空です</h2>
              <p className="muted" style={{ margin: 0 }}>
                焼成画面で火を入れると、焼いた画像がここに並びます。
              </p>
            </section>
          ) : (
            <div className="tile-grid">
              {images.map((img) => (
                <button
                  key={img.id}
                  type="button"
                  className="tile"
                  aria-pressed={selected?.id === img.id}
                  aria-label={`${VERDICT_LABEL[img.verdict]}の画像を開く`}
                  onClick={() => setSelected(img)}
                >
                  <img src={fileUrl(img.path)} alt="" loading="lazy" />
                  <span className={`badge ${img.verdict}`}>{VERDICT_LABEL[img.verdict]}</span>
                </button>
              ))}
            </div>
          )}
        </div>

        {selected && (
          <aside className="col-side">
            <section className="card">
              <img className="detail-img" src={fileUrl(selected.path)} alt="選んだ画像" />
              <div style={{ display: "flex", alignItems: "center", gap: 12, flexWrap: "wrap" }}>
                <span className={`badge ${selected.verdict}`} style={{ position: "static" }}>
                  {VERDICT_LABEL[selected.verdict]}
                </span>
                <div className="stars" role="group" aria-label="評価">
                  {[1, 2, 3, 4, 5].map((n) => (
                    <button key={n} type="button" className={n <= selected.rating ? "on" : ""} aria-label={`星${n}`} onClick={() => rate(selected, n)}>
                      ★
                    </button>
                  ))}
                </div>
              </div>
              {selected.reasons.length > 0 && (
                <ul style={{ margin: 0, paddingLeft: 20 }} className="muted">
                  {selected.reasons.map((r) => (
                    <li key={r}>{r}</li>
                  ))}
                </ul>
              )}
              <p className="code">{selected.positive}</p>
              {selected.tags.length > 0 && (
                <details>
                  <summary className="muted" style={{ cursor: "pointer" }}>
                    タガーが推定したタグ（{selected.tags.length}）
                  </summary>
                  <p className="code" style={{ marginTop: 8 }}>
                    {selected.tags.join(", ")}
                  </p>
                </details>
              )}
              <p className="muted" style={{ margin: 0 }}>
                シード {selected.seed ?? "不明"}・{selected.width}×{selected.height}・{selected.checkpoint ?? "モデル不明"}
              </p>
              <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
                <button type="button" className="btn primary flame-btn" onClick={() => regenerate(selected, true)}>
                  同じ設定で再生成
                </button>
                <button type="button" className="btn" onClick={() => regenerate(selected, false)}>
                  シードだけ変える
                </button>
              </div>
              {selected.verdict === "fired" ? (
                <button type="button" className="btn" onClick={() => changeVerdict(selected, "cracked")}>
                  ひび割れとして棄却する
                </button>
              ) : (
                <button type="button" className="btn primary" onClick={() => changeVerdict(selected, "fired")}>
                  焼き上がりに戻す（誤判定）
                </button>
              )}
            </section>
          </aside>
        )}
      </div>
    </>
  );
}
