// 窯出しの右の欄（作例の右の欄と同じ形）: 選んだ焼いた画像の中身と操作、複数選んだときのまとめての操作
// （1 枚のときの操作をすべて、まとめてできる。焼き直しは焼成の予約に、アップスケールは順番待ちに入れる）。
// 焼いた画像のビュワー（OutViewer）とも、生成の設定・LLM のレビュー・★の出し方を合わせる。
// 「言葉で直して焼き直す」: どう直すかを日本語で書くと、LLM がプロンプトを直して焼成の予約に入れる（1 枚でも、まとめてでも）。
import { useEffect, useState } from "react";
import { Icon } from "./icons";
import { RefThumb } from "./RefMedia";
import { SameRefs } from "./SameRefs";
import { copyText } from "./viewerKit";
import { WordsFix } from "./WordsFix";
import { api, fileUrl, shortModelName, VERDICT_LABEL, type ImageRecord, type OutItem, type RerunMode, type Review, type SameRef, type Verdict } from "../lib/api";

/** 焼いた画像への操作（窯出しの画面が持ち、右の欄とビュワーで同じものを使う） */
export interface ImageOps {
  /** ★を付ける。toggle なら、同じ★をもう一度押すと外す（キーの 1〜5 はそのまま付け、0 で外す） */
  rate: (img: ImageRecord, rating: number, toggle?: boolean) => void;
  /** 焼成の画面へ。keepSeed が false ならシードは毎回新しく、img2img ならこの画像をもとの画像にする */
  /** img2imgPath があれば、その画像（元の画像かアップスケールした画像）で img2img */
  regenerate: (img: ImageRecord, keepSeed: boolean, img2imgPath?: string) => void;
  changeVerdict: (img: ImageRecord, verdict: Verdict) => void;
  upscale: (img: ImageRecord) => void;
  /** アップスケールの順番待ちでの位置（いましていれば "running"、待っていれば何番目か、入っていなければ null） */
  upscaleWait: (id: number) => "running" | number | null;
  /** ComfyUI につながっていて、アップスケールできる */
  canUpscale: boolean;
  upscaleFactor: number;
  exportIds: (ids: number[]) => void;
  exporting: boolean;
  /** LLM に見てもらう */
  review: (img: ImageRecord) => void;
  /** LLM に見てもらっている画像の id */
  reviewing: number | null;
  /** 画像を見る LLM を設定してある */
  canReview: boolean;
  reveal: (img: ImageRecord) => void;
  /** 同じ設定の作例を、作例のビュワーで開く */
  openSame: (img: ImageRecord, list: SameRef[], index: number) => void;
  /** 言葉で直して焼成の予約に入れる（LLM がプロンプトを直す。keepSeed なら同じシード）。入れられたら true */
  wordsFix: (imgs: ImageRecord[], instruction: string, keepSeed: boolean) => Promise<boolean>;
  /** 言葉で直している進み具合（していなければ null） */
  wordsFixing: { done: number; total: number } | null;
  /** 言葉で直せない理由（LLM がない・窯を使っている。直せるなら null） */
  wordsBlocked: string | null;
  /** ろくろに掛ける（動画にする） */
  rokuro?: (img: ImageRecord) => void;
  /** この画像の動画を、窯出しの「動画」で見る */
  showClips?: (img: ImageRecord) => void;
}

/** 焼いた日時（一覧・ビュワーの見出し。月日と時刻） */
export const fmtShot = (secs: number) => new Date(secs * 1000).toLocaleString("ja-JP", { month: "numeric", day: "numeric", hour: "2-digit", minute: "2-digit" });
/** 焼いた日時（年から秒まで） */
export const fmtFull = (secs: number) => new Date(secs * 1000).toLocaleString("ja-JP");

/** 生成の設定の行（右の欄・ビュワーの情報の欄） */
export function imageSettingRows(img: ImageRecord): [string, string][] {
  const rows: [string, string][] = [["モデル", img.checkpoint ?? "不明"]];
  if (img.loras.length > 0) rows.push(["LoRA", img.loras.join(", ")]);
  rows.push(["大きさ", `${img.width} × ${img.height}`]);
  rows.push(["シード", img.seed != null ? String(img.seed) : "不明"]);
  rows.push(["ステップ・CFG", `${img.steps ?? "—"}・${img.cfg ?? "—"}`]);
  rows.push(["サンプラー", [img.sampler, img.scheduler].filter(Boolean).join("・") || "不明"]);
  if (img.initImage) rows.push(["img2img", `強さ ${img.initDenoise?.toFixed(2) ?? "—"}・もとの画像 ${img.initImage.split(/[\\/]/).pop()}`]);
  return rows;
}

/** LLM のレビュー */
export function ImageReview({ review }: { review: Review }) {
  return (
    <div className="out-review">
      <strong>
        LLM のレビュー: {"★".repeat(review.score)}
        {"☆".repeat(5 - review.score)}・{review.follows ? "指示どおり" : "指示と違う"}
      </strong>
      {review.note && <span className="muted">{review.note}</span>}
      {review.issues.length > 0 && (
        <ul>
          {review.issues.map((i) => (
            <li key={i}>{i}</li>
          ))}
        </ul>
      )}
      <span className="muted">LLM の見立てです。見落としや思い込みがあるので、判定は画像を見てご自分で決めてください。</span>
    </div>
  );
}

/** 「ろくろに掛ける」と「この画像の動画（n 本）」 */
function RokuroRow({ img, ops }: { img: ImageRecord; ops: ImageOps }) {
  const [n, setN] = useState<number | null>(null);
  useEffect(() => {
    let alive = true;
    api
      .clipCountsByImage([img.id])
      .then((list) => alive && setN(list.find(([id]) => id === img.id)?.[1] ?? 0))
      .catch(() => alive && setN(null));
    return () => {
      alive = false;
    };
  }, [img.id]);
  return (
    <div className="row-actions">
      <button type="button" className="btn soft" onClick={() => ops.rokuro?.(img)} title="この画像を焼成の画面の img2vid のタブ（ろくろ）に渡して、短い動画にします">
        ろくろに掛ける
      </button>
      {n != null && n > 0 && ops.showClips && (
        <button type="button" className="btn" onClick={() => ops.showClips?.(img)}>
          この画像の動画（{n} 本）
        </button>
      )}
    </div>
  );
}

/** ★（押すと付ける。同じ★をもう一度押すと外す） */
export function StarPicker({ value, onRate, disabled = false, small = false }: { value: number; onRate: (n: number) => void; disabled?: boolean; small?: boolean }) {
  return (
    <div className={`stars${small ? " small" : ""}`} role="group" aria-label="評価（1〜5 のキーでも付けられます）">
      {[1, 2, 3, 4, 5].map((n) => (
        <button
          key={n}
          type="button"
          className={n <= value ? "on" : ""}
          aria-label={`星${n}`}
          aria-pressed={n === value}
          disabled={disabled}
          title={n === value ? `★${n}（もう一度押すと外す）` : `★${n} を付ける`}
          onClick={() => onRate(n)}
        >
          ★
        </button>
      ))}
    </div>
  );
}

/** アップスケールのボタンの文と説明 */
export function upscaleLabel(img: ImageRecord, ops: ImageOps): { text: string; title: string } {
  const wait = ops.upscaleWait(img.id);
  if (wait === "running") return { text: "アップスケール中…", title: "アップスケールしています（進み具合は焼成の画面にも出ます）" };
  if (wait != null) return { text: `アップスケールを待っています（${wait} 番目）`, title: "焼成の合間に、押した順にアップスケールします（進み具合は焼成の画面に出ます）" };
  const text = `アップスケール（×${ops.upscaleFactor}）${img.upscaled ? "をやり直す" : ""}`;
  return { text, title: ops.canUpscale ? "ComfyUI のアップスケールモデルで大きくします" : "ComfyUI につながると使えます" };
}

/** LLM に見てもらうボタンの文と説明 */
export function reviewLabel(img: ImageRecord, ops: ImageOps): { text: string; title: string } {
  if (ops.reviewing === img.id) return { text: "見てもらっています…", title: "LLM が画像を見ています" };
  const text = img.review ? "LLM にもう一度見てもらう" : "LLM に見てもらう";
  return { text, title: ops.canReview ? "画像を見る LLM に、指示どおりか・崩れがないかを見てもらいます" : "設定の「接続」の「ローカル LLM」で、画像を見るモデルを選ぶと使えます" };
}

/** 1 枚選んだとき: 画像（押すとビュワー）・★・判定・生成の設定・プロンプト・操作・同じ設定の作例 */
export function OutImageDetail({ img, ops, onView }: { img: ImageRecord; ops: ImageOps; onView: () => void }) {
  // アップスケールした画像があれば、そちらを出す（元の画像に切り替えられる）
  const [original, setOriginal] = useState(false);
  const shownUpscaled = !!img.upscaled && !original;
  const src = shownUpscaled ? img.upscaled! : img.path;
  // 出している画像の大きさ（アップスケールした画像は、読み込んでから分かる）
  const [natural, setNatural] = useState<{ src: string; w: number; h: number } | null>(null);
  const shownSize = !shownUpscaled ? `${img.width} × ${img.height}` : natural?.src === src ? `${natural.w} × ${natural.h}` : "アップスケール後";
  const up = upscaleLabel(img, ops);
  const rv = reviewLabel(img, ops);
  // 言葉で直すとき、構図を残す（同じシード）か
  const [keepSeed, setKeepSeed] = useState(true);
  return (
    <section className="card ref-detail out-detail" aria-label="選んだ画像の中身">
      <button type="button" className="ref-big-open" onClick={onView} title="ビュワーで大きく見る（一覧でダブルクリック・Enter でも）">
        <img
          className="ref-big"
          src={fileUrl(src)}
          alt="選んだ画像（押すとビュワーで大きく見られます）"
          onLoad={(e) => setNatural({ src, w: e.currentTarget.naturalWidth, h: e.currentTarget.naturalHeight })}
        />
      </button>
      <div className="ref-detail-head">
        <div className="chips">
          <span className={`chip verdict-chip ${img.verdict}`}>{VERDICT_LABEL[img.verdict]}</span>
          <span className="chip" title={shownUpscaled ? "アップスケールした画像の大きさ" : "焼いた大きさ"}>
            {shownSize}
          </span>
          {img.checkpoint && (
            <span className="chip" title={img.checkpoint}>
              {shortModelName(img.checkpoint)}
            </span>
          )}
        </div>
        <StarPicker value={img.rating} onRate={(n) => ops.rate(img, n)} />
      </div>
      {img.upscaled && (
        <div className="segmented" role="group" aria-label="表示する画像" style={{ gridTemplateColumns: "repeat(2, minmax(0, 1fr))" }}>
          <button type="button" aria-pressed={original} onClick={() => setOriginal(true)}>
            元の画像
          </button>
          <button type="button" aria-pressed={!original} onClick={() => setOriginal(false)}>
            アップスケール後
          </button>
        </div>
      )}
      <span className="muted">焼いた日時: {fmtFull(img.createdAt)}</span>
      {img.reasons.length > 0 && (
        <ul className="out-reasons">
          {img.reasons.map((r) => (
            <li key={r}>{r}</li>
          ))}
        </ul>
      )}
      {img.review && <ImageReview review={img.review} />}
      <dl className="civ-settings">
        {imageSettingRows(img).map(([k, v]) => (
          <div key={k}>
            <dt>{k}</dt>
            <dd>{v}</dd>
          </div>
        ))}
      </dl>
      <div className="field">
        <span className="label-text">プロンプト</span>
        <div className="civ-text">{img.positive || "（なし）"}</div>
      </div>
      <div className="field">
        <span className="label-text">ネガティブ</span>
        <div className="civ-text">{img.negative || "（なし）"}</div>
      </div>
      {img.tags.length > 0 && (
        <details>
          <summary className="muted" style={{ cursor: "pointer" }}>
            タガーが推定したタグ（{img.tags.length}）
          </summary>
          <p className="code" style={{ marginTop: 8 }}>
            {img.tags.join(", ")}
          </p>
        </details>
      )}

      <div className="row-actions">
        <button
          type="button"
          className="btn primary flame-btn"
          onClick={() => ops.regenerate(img, true)}
          title={img.upscaled ? "同じプロンプト・設定・シードで、焼成の画面に入れます（アップスケールした画像なので、焼き上がったら同じようにアップスケールします）" : "同じプロンプト・設定・シードで、焼成の画面に入れます"}
        >
          同じ設定で再生成
        </button>
        <button type="button" className="btn" onClick={() => ops.regenerate(img, false)}>
          シードだけ変える
        </button>
        <button
          type="button"
          className="btn"
          onClick={() => ops.regenerate(img, false, src)}
          title={
            shownUpscaled
              ? "アップスケールした画像をもとの画像にして、その大きさのまま弱めの強さで仕上げ直します（焼成の画面で強さを選べます）"
              : "この画像をもとの画像にして、同じプロンプト・設定で焼き直します（焼成の画面で強さを選べます）"
          }
        >
          {shownUpscaled ? "アップスケール後で img2img" : "この画像で img2img"}
        </button>
      </div>
      <WordsFix
        id={`words-${img.id}`}
        title="言葉で直して焼き直す（LLM がプロンプトを直して、焼成の予約に入れます）"
        action="直して焼き直す"
        busy={ops.wordsFixing ? "LLM が直しています…" : null}
        blocked={ops.wordsBlocked}
        keepSeed={{ value: keepSeed, onChange: setKeepSeed }}
        onSubmit={(t) => ops.wordsFix([img], t, keepSeed)}
      />
      {ops.rokuro && <RokuroRow img={img} ops={ops} />}
      <div className="row-actions">
        <button type="button" className="btn" onClick={() => copyText(img.positive, "プロンプト")} disabled={!img.positive}>
          プロンプトをコピー
        </button>
        <button type="button" className="btn" onClick={() => ops.upscale(img)} disabled={ops.upscaleWait(img.id) != null || !ops.canUpscale} title={up.title}>
          {up.text}
        </button>
        <button type="button" className="btn" onClick={() => ops.exportIds([img.id])} disabled={ops.exporting}>
          書き出す
        </button>
        <button type="button" className="btn" onClick={() => ops.review(img)} disabled={ops.reviewing != null || !ops.canReview} title={rv.title}>
          {rv.text}
        </button>
      </div>
      <div className="row-actions">
        <button type="button" className="btn" onClick={onView}>
          ビュワーで見る
        </button>
        <button type="button" className="btn" onClick={() => ops.reveal(img)}>
          エクスプローラーで表示
        </button>
        {img.verdict === "fired" ? (
          <button type="button" className="btn" onClick={() => ops.changeVerdict(img, "cracked")} title="破綻している画像として、ひび割れに移します（破綻判定の学習データになります）">
            ひび割れとして棄却する
          </button>
        ) : (
          <button type="button" className="btn primary" onClick={() => ops.changeVerdict(img, "fired")} title="誤判定として、焼き上がりに戻します（破綻判定の学習データになります）">
            焼き上がりに戻す（誤判定）
          </button>
        )}
      </div>
      <SameRefs img={img} onOpen={(list, i) => ops.openSame(img, list, i)} />
    </section>
  );
}

/** 複数選んだときのまとめての操作（窯出しの画面が持つ） */
export interface BulkOps {
  /** ★を付ける（全部がもうその★なら外す） */
  rate: (n: number) => void;
  /** 焼成の予約に入れる（1 枚ごとに 1 件） */
  rerun: (mode: RerunMode) => void;
  rerunning: boolean;
  /** まだの画像をアップスケールの順番待ちに入れる（全部済んでいれば、やり直す） */
  upscale: () => void;
  canUpscale: boolean;
  upscaleFactor: number;
  /** アップスケールの順番待ちでの位置（ImageOps と同じ） */
  upscaleWait: (id: number) => "running" | number | null;
  /** 順に LLM に見てもらう */
  review: () => void;
  canReview: boolean;
  reviewing: { done: number; total: number } | null;
  /** 言葉で直して焼成の予約に入れる（1 枚ずつ LLM がプロンプトを直す）。入れられたら true */
  wordsFix: (instruction: string, keepSeed: boolean) => Promise<boolean>;
  wordsFixing: { done: number; total: number } | null;
  wordsBlocked: string | null;
  /** 判定を直す（違うものだけ） */
  verdict: (v: Verdict) => void;
  copyPrompts: (kind: "image" | "ref") => void;
  reveal: () => void;
  exportImages: () => void;
  exporting: boolean;
  compare: () => void;
  viewImages: () => void;
  viewRefs: () => void;
  favorite: (on: boolean) => void;
  removeRefs: () => void;
  clear: () => void;
}

/** 複数選んでいるとき: 選んだものの数と、1 枚のときの操作をまとめてするボタン（焼いた画像 2 枚なら並べて比べる） */
export function OutPickedSummary({ list, bulk }: { list: OutItem[]; bulk: BulkOps }) {
  const images = list.flatMap((i) => (i.kind === "image" ? [i] : []));
  const refs = list.flatMap((i) => (i.kind === "ref" ? [i] : []));
  const rated = images.filter((i) => i.rating > 0).length;
  const favs = refs.filter((r) => r.favoriteAt != null).length;
  // もうアップスケールの順番待ちにある画像は、数えない
  const upFree = images.filter((i) => bulk.upscaleWait(i.id) == null);
  const notUpscaled = upFree.filter((i) => !i.upscaled).length;
  const fired = images.filter((i) => i.verdict === "fired").length;
  const anyUpscaled = images.some((i) => i.upscaled);
  // みんな同じ★なら、その★を光らせる
  const common = images.length > 0 && images.every((i) => i.rating === images[0].rating) ? images[0].rating : 0;
  // 言葉で直すとき、構図を残す（同じシード）か
  const [keepSeed, setKeepSeed] = useState(true);
  return (
    <section className="card picked-summary" aria-label="選んだもの">
      <h2>{list.length} 枚を選んでいます</h2>
      <span className="muted">
        {[images.length ? `焼いた画像 ${images.length} 枚` : "", refs.length ? `作例 ${refs.length} 枚` : "", rated ? `★ ${rated} 枚` : "", favs ? `お気に入り ${favs} 枚` : ""].filter(Boolean).join("・")}
      </span>
      <div className="picked-thumbs">
        {list.slice(0, 12).map((it) => (it.kind === "image" ? <img key={`i-${it.id}`} src={fileUrl(it.upscaled ?? it.path)} alt="" loading="lazy" /> : <RefThumb key={`r-${it.id}`} r={it} compact />))}
      </div>
      {list.length > 12 && <span className="muted">ほか {list.length - 12} 枚</span>}

      {images.length > 0 && (
        <>
          <div className="picked-group" role="group" aria-label={`焼いた画像 ${images.length} 枚`}>
            <h3>{refs.length > 0 ? `焼いた画像 ${images.length} 枚` : "見る・★"}</h3>
            <div className="picked-stars">
              <StarPicker value={common} onRate={bulk.rate} />
              <span className="muted">まとめて★（1〜5 のキー。0 で外す）</span>
            </div>
            <div className="row-actions">
              {images.length === 2 && (
                <button type="button" className="btn primary" onClick={bulk.compare}>
                  2 枚を並べて比べる
                </button>
              )}
              <button type="button" className="btn" onClick={bulk.viewImages}>
                ビュワーで見る
              </button>
            </div>
          </div>
          <div className="picked-group" role="group" aria-label="焼き直す">
            <h3>焼き直す（焼成の予約に入れる）</h3>
            <p className="muted">1 枚ごとに 1 件ずつ予約に入れ、窯が空きしだい順に焼きます（焼成の画面に出ます）。設定は、画像に入っている焼いたときのものを使います。</p>
            <div className="row-actions">
              <button
                type="button"
                className="btn primary flame-btn"
                onClick={() => bulk.rerun("same")}
                disabled={bulk.rerunning}
                title={anyUpscaled ? "同じプロンプト・設定・シードで 1 枚ずつ焼きます（アップスケールした画像は、焼き上がったら同じようにアップスケールします）" : "同じプロンプト・設定・シードで 1 枚ずつ焼きます"}
              >
                同じ設定で再生成（{images.length} 件）
              </button>
              <button type="button" className="btn" onClick={() => bulk.rerun("seed")} disabled={bulk.rerunning} title="シードだけを変えて 1 枚ずつ焼きます（品質ゲートで落ちたら焼き直します）">
                シードだけ変える（{images.length} 件）
              </button>
              <button
                type="button"
                className="btn"
                onClick={() => bulk.rerun("img2img")}
                disabled={bulk.rerunning}
                title={anyUpscaled ? "画像をもとの画像にして 1 枚ずつ焼きます（アップスケールした画像は、その大きさのまま強さ 0.35。ほかは焼いたときの大きさで強さ 0.6）" : "画像をもとの画像にして、焼いたときの大きさ・強さ 0.6 で 1 枚ずつ焼きます"}
              >
                img2img（{images.length} 件）
              </button>
            </div>
            <WordsFix
              id="words-picked"
              title={`言葉で直して焼き直す（${images.length} 枚とも、LLM がプロンプトを直して予約に入れます）`}
              action={`直して焼き直す（${images.length} 件）`}
              busy={bulk.wordsFixing ? `LLM が直しています（${bulk.wordsFixing.done} / ${bulk.wordsFixing.total}）…` : null}
              blocked={bulk.wordsBlocked}
              keepSeed={{ value: keepSeed, onChange: setKeepSeed }}
              onSubmit={(t) => bulk.wordsFix(t, keepSeed)}
            />
          </div>
          <div className="picked-group" role="group" aria-label="仕上げ・そのほか">
            <h3>仕上げ・そのほか</h3>
            <div className="row-actions">
              <button
                type="button"
                className="btn"
                onClick={bulk.upscale}
                disabled={!bulk.canUpscale || upFree.length === 0}
                title={
                  upFree.length === 0
                    ? "焼成の合間に、押した順にアップスケールします（進み具合は焼成の画面とサイドバーに出ます）"
                    : bulk.canUpscale
                      ? "1 枚ずつ、焼成の合間にアップスケールします（進み具合は焼成の画面とサイドバーに出ます）"
                      : "ComfyUI につながると使えます"
                }
              >
                {upFree.length === 0
                  ? `アップスケールを待っています（${images.length} 枚）`
                  : notUpscaled > 0
                    ? `アップスケール（まだの ${notUpscaled} 枚・×${bulk.upscaleFactor}）`
                    : `アップスケールをやり直す（${upFree.length} 枚）`}
              </button>
              <button
                type="button"
                className="btn"
                onClick={bulk.review}
                disabled={!bulk.canReview || bulk.reviewing != null}
                title={bulk.canReview ? "画像を見る LLM に、1 枚ずつ順に見てもらいます" : "設定の「接続」の「ローカル LLM」で、画像を見るモデルを選ぶと使えます"}
              >
                {bulk.reviewing ? `LLM が見ています（${bulk.reviewing.done} / ${bulk.reviewing.total}）…` : `LLM に見てもらう（${images.length} 枚）`}
              </button>
              <button type="button" className="btn" onClick={bulk.exportImages} disabled={bulk.exporting}>
                {bulk.exporting ? "書き出し中…" : `${images.length} 枚を書き出す`}
              </button>
              <button type="button" className="btn" onClick={() => bulk.copyPrompts("image")}>
                プロンプトをコピー
              </button>
              <button type="button" className="btn" onClick={bulk.reveal} title="最初に選んだ画像のあるフォルダを、エクスプローラーで開きます">
                場所を開く
              </button>
              {fired > 0 && (
                <button type="button" className="btn" onClick={() => bulk.verdict("cracked")} title="破綻している画像として、ひび割れに移します（破綻判定の学習データになります）">
                  ひび割れとして棄却する（{fired} 枚）
                </button>
              )}
              {fired < images.length && (
                <button type="button" className="btn" onClick={() => bulk.verdict("fired")} title="誤判定として、焼き上がりに戻します（破綻判定の学習データになります）">
                  焼き上がりに戻す（{images.length - fired} 枚）
                </button>
              )}
            </div>
          </div>
        </>
      )}

      {refs.length > 0 && (
        <div className="picked-group" role="group" aria-label={`作例 ${refs.length} 枚`}>
          <h3>作例 {refs.length} 枚</h3>
          <div className="row-actions">
            <button type="button" className="btn" onClick={bulk.viewRefs}>
              ビュワーで見る
            </button>
            {favs < refs.length && (
              <button type="button" className="btn fav-toggle" onClick={() => bulk.favorite(true)}>
                <Icon name="heart" size={16} />
                お気に入りにする
              </button>
            )}
            {favs > 0 && (
              <button type="button" className="btn" onClick={() => bulk.favorite(false)}>
                お気に入りから外す{favs < refs.length ? `（${favs} 枚）` : ""}
              </button>
            )}
            <button type="button" className="btn" onClick={() => bulk.copyPrompts("ref")}>
              プロンプトをコピー
            </button>
            <button type="button" className="btn danger-text" onClick={bulk.removeRefs}>
              作例を削除（{refs.length} 枚）
            </button>
          </div>
        </div>
      )}

      <div className="row-actions">
        <button type="button" className="btn" onClick={bulk.clear}>
          選ぶのをやめる
        </button>
      </div>
      <p className="muted" style={{ margin: 0 }}>
        Ctrl＋クリックで足す・外す、Shift＋クリックで範囲、Ctrl+A ですべて、Esc で選ぶのをやめます。選んだものの上の右クリックでも、同じ操作ができます。
      </p>
    </section>
  );
}
