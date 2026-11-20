// 窯出しの右の欄（作例の右の欄と同じ形）: 選んだ焼いた画像の中身と操作、複数選んだときのまとめての操作
// （1 枚のときの操作をすべて、まとめてできる。焼き直しは焼成の予約に、アップスケールは順番待ちに入れる）。
// 焼いた画像のビュワー（OutViewer）とも、生成の設定・LLM のレビュー・★の出し方を合わせる。
// 「言葉で直して焼き直す」: どう直すかを日本語で書くと、LLM がプロンプトを直して焼成の予約に入れる（1 枚でも、まとめてでも）。
import { useEffect, useLayoutEffect, useRef, useState, type CSSProperties } from "react";
import { Icon } from "./icons";
import { RefThumb } from "./RefMedia";
import { SameRefs } from "./SameRefs";
import { copyText } from "./viewerKit";
import { WordsFix } from "./WordsFix";
import { api, fileUrl, shortModelName, VERDICT_LABEL, type ImageRecord, type OutItem, type RerunMode, type Review, type SameRef, type Verdict } from "../lib/api";

/**
 * 評価の理由（付けた文字のまま images.marks に保存する。★の枠の右の ▾ で選ぶ）。2026-11-20 に良い評価の理由を足した。
 * 悪いものと良いものは同じ順に並べ、行ごとに対にする（似ていない ↔ 似ている など）
 */
export const BAD_MARKS = ["キャラが似ていない", "破綻（手・顔・体）", "絵柄が合わない", "構図・ポーズがいまいち", "画質が粗い"];
export const GOOD_MARKS = ["キャラが似ている", "手・顔・体がきれい", "絵柄が好み", "構図・ポーズが良い", "画質がきれい"];
/** 評価の理由のすべて（悪い評価の理由・良い評価の理由の順） */
export const EXPLORE_MARKS = [...BAD_MARKS, ...GOOD_MARKS];
/** 理由の種類（悪い・良い。どちらでもない文字は null） */
export const markKind = (m: string): "bad" | "good" | null => (BAD_MARKS.includes(m) ? "bad" : GOOD_MARKS.includes(m) ? "good" : null);
/**
 * 悪い評価の理由を付けたとき、★1 にするか（★がない・★3 以上・神なら★1 に。★1・★2 はもう悪い評価なのでそのまま）。
 * 良い評価の理由を付けたときと、理由を外したときは★を変えない（2026-11-20）
 */
export const badMarkMakesStar1 = (rating: number) => rating === 0 || rating >= 3;

/** 焼いた画像への操作（窯出しの画面が持ち、右の欄とビュワーで同じものを使う） */
export interface ImageOps {
  /** ★の理由の印を付ける・外す */
  toggleMark: (img: ImageRecord, mark: string) => void;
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

/** LLM のレビュー（見立てにすぎないことは、見出しの「見立て」と、ポインターを当てたときの説明で伝える） */
export function ImageReview({ review }: { review: Review }) {
  return (
    <div className="out-review" title="LLM の見立てです。見落としや思い込みがあるので、判定は画像を見てご自分で決めてください。">
      <strong>
        LLM の見立て: {"★".repeat(review.score)}
        {"☆".repeat(5 - review.score)}・{review.follows ? "指示どおり" : "指示と違う"}
        <span className="out-review-hint">（判定はご自分で）</span>
      </strong>
      {review.note && <span className="muted">{review.note}</span>}
      {review.issues.length > 0 && (
        <ul>
          {review.issues.map((i) => (
            <li key={i}>{i}</li>
          ))}
        </ul>
      )}
    </div>
  );
}

/** ★の付け方（右の欄に出し、★のボタンの説明にも使う）。
 * ★4 以上は「気に入った画像」として、傾向（分析）・焼成の「自動で設定」・夜なべの結果に使い、★1・2 は「よくない」と数える */
/** ★の上の「神」（★6 として保存する。分析では★5 と同じく「気に入った」に、夜なべでは★5 の 2 倍「良い」に数える） */
export const GOD = 6;
/** ★の短い書き方（★3・神） */
export const starText = (r: number) => (r >= GOD ? "神" : `★${r}`);

export const RATING_GUIDE: { n: number; name: string; rule: string }[] = [
  { n: GOD, name: "神", rule: "何度も見返したい、とっておきの 1 枚（キーの 6）" },
  { n: 5, name: "最高", rule: "直さずにそのまま使える会心作" },
  { n: 4, name: "よい", rule: "小さな粗だけで、使える" },
  { n: 3, name: "ふつう", rule: "崩れはないが、残すほどでない" },
  { n: 2, name: "いまいち", rule: "顔・手・構図などに崩れがある" },
  { n: 1, name: "失敗", rule: "使えない。この設定は避けたい" },
];

const ratingName = (n: number) => RATING_GUIDE.find((g) => g.n === n)?.name ?? "";

/** ★の付け方の表。付けた★（★の上にポインターがあればその★）の行を目立たせる */
export function RatingGuide({ value, hover, float = false }: { value: number; hover: number | null; float?: boolean }) {
  const at = hover ?? value;
  return (
    <div className={`rate-guide${float ? " float" : ""}`} role="note" aria-label="★の付け方">
      <ol>
        {RATING_GUIDE.map((g) => (
          <li key={g.n} className={g.n === at ? "on" : undefined}>
            <span className="rate-guide-n">{starText(g.n)}</span>
            <strong>{g.name}</strong>
            <span>{g.rule}</span>
          </li>
        ))}
      </ol>
      <p title="★4 以上は傾向（分析）・焼成の「自動で設定」・夜なべの結果で「気に入った」、★1・2 は「よくない」として数えます。★を付けた棄却画像（ひび割れ・素焼き）は、片付けで消えません">★4 以上（神も）を「気に入った」画像として分析に使います</p>
    </div>
  );
}

/** 「ろくろに掛ける」と「この画像の動画（n 本）」（操作の行の中に並べる） */
function RokuroButtons({ img, ops }: { img: ImageRecord; ops: ImageOps }) {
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
    <>
      <button type="button" className="btn small soft" onClick={() => ops.rokuro?.(img)} title="この画像を焼成の画面の img2vid のタブ（ろくろ）に渡して、短い動画にします">
        ろくろに掛ける
      </button>
      {n != null && n > 0 && ops.showClips && (
        <button type="button" className="btn small" onClick={() => ops.showClips?.(img)}>
          この画像の動画（{n} 本）
        </button>
      )}
    </>
  );
}

/** el のまわりで、はみ出すと切れる（またはスクロールになる）枠と窓の重なり。プルダウンを上下どちらに開くか決めるのに使う */
function visibleArea(el: HTMLElement): { top: number; bottom: number } {
  let top = 0;
  let bottom = window.innerHeight;
  for (let p = el.parentElement; p && p !== document.body; p = p.parentElement) {
    const st = getComputedStyle(p);
    if (st.overflowY === "visible" && st.overflowX === "visible") continue;
    const r = p.getBoundingClientRect();
    top = Math.max(top, r.top);
    bottom = Math.min(bottom, r.bottom);
  }
  return { top, bottom };
}

/** ★の形（字の★はフォントで形と太さが変わるので、角を丸めた絵で描く） */
function StarGlyph() {
  return (
    <svg className="star-glyph" viewBox="0 0 24 24" aria-hidden="true">
      <path d="M12 3.4 14.51 9.44 21.04 9.96 16.07 14.22 17.58 20.59 12 17.18 6.42 20.59 7.93 14.22 2.97 9.96 9.49 9.44Z" />
    </svg>
  );
}

/**
 * ★（押すと付ける。同じ★をもう一度押すと外す）。onHover で、ポインター・フォーカスのある★を知らせる。
 * ★1〜神を 1 つの枠（.star-frame）にまとめ、中を★ごとの札（.star-box）に細い線で区切る。▾（評価の理由のプルダウン）は枠の右に置く（2026-11-20）。
 * ポインター・フォーカスのある★までを光らせ、押すと外れる★は灰色に戻して、押すとどうなるかを先に見せる（2026-11-20）
 */
export function StarPicker({
  value,
  onRate,
  onHover,
  disabled = false,
  small = false,
  god = true,
  guide = true,
  marks,
  onMark,
}: {
  value: number;
  onRate: (n: number) => void;
  onHover?: (n: number | null) => void;
  disabled?: boolean;
  small?: boolean;
  /** 神（★5 の上）を出すか。レシピと動画は★5 まで */
  god?: boolean;
  /** ★の説明（ポインターを乗せたときの★の付け方の目安）を出すか。画像・動画の★だけ */
  guide?: boolean;
  /** 付けている評価の理由。onMark があれば、★の枠の右に ▾ を出して理由を選べる */
  marks?: string[];
  onMark?: (mark: string) => void;
}) {
  const [open, setOpen] = useState(false);
  // ポインター・フォーカスのある★（そこまでを光らせる。神なら★5 まで光らせて神も光らせる）
  const [hov, setHov] = useState<number | null>(null);
  const hover = (n: number | null) => {
    setHov(n);
    onHover?.(n);
  };
  const box = useRef<HTMLDivElement>(null);
  const pop = useRef<HTMLDivElement>(null);
  // 下に入りきらず、上のほうが広ければ上に開く（ビュワーの下の帯・夜なべのチェックなど、下が切れる所で）
  const [up, setUp] = useState(false);
  // 上にも下にも入りきらなければ、広いほうに収まる高さにして中をスクロールする（理由が 10 個あって背が高いので）
  const [maxH, setMaxH] = useState<number | null>(null);
  useLayoutEffect(() => {
    if (!open || !box.current || !pop.current) return;
    const r = box.current.getBoundingClientRect();
    const area = visibleArea(box.current);
    const need = pop.current.scrollHeight + 8;
    const below = area.bottom - r.bottom;
    const above = r.top - area.top;
    const goUp = below < need && above > below;
    setUp(goUp);
    const room = (goUp ? above : below) - 8;
    setMaxH(room < need ? Math.max(160, room) : null);
  }, [open]);
  // 外を押すか Esc で閉じる
  useEffect(() => {
    if (!open) return;
    const down = (e: MouseEvent) => {
      if (box.current && !box.current.contains(e.target as Node)) setOpen(false);
    };
    const key = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        e.stopPropagation();
        setOpen(false);
      }
    };
    document.addEventListener("mousedown", down);
    document.addEventListener("keydown", key, true);
    return () => {
      document.removeEventListener("mousedown", down);
      document.removeEventListener("keydown", key, true);
    };
  }, [open]);
  useEffect(() => {
    if (disabled) setOpen(false);
  }, [disabled]);
  // ▾ で選ぶのは評価の理由（前の版の「飽きた」は 2026-11-20 になくした。DB に残っていても読まない）
  const have = (marks ?? []).filter((m) => EXPLORE_MARKS.includes(m));
  const badHave = have.filter((m) => markKind(m) === "bad");
  const goodHave = have.filter((m) => markKind(m) === "good");
  // ▾ の上の数の色: 悪い評価の理由だけなら赤、良い評価の理由だけなら緑、両方なら橙
  const countKind = badHave.length > 0 && goodHave.length > 0 ? "" : badHave.length > 0 ? " bad" : " good";
  const markTitle =
    have.length === 0
      ? "評価の理由を選ぶ（悪い評価の理由は、付けると★1 にします）"
      : [badHave.length > 0 ? `悪い評価の理由: ${badHave.join("・")}` : "", goodHave.length > 0 ? `良い評価の理由: ${goodHave.join("・")}` : ""].filter(Boolean).join("\n");
  const markButton = onMark && (
    <button
      type="button"
      className={`stars-more${have.length > 0 ? " on" : ""}`}
      aria-label="評価の理由を選ぶ（悪い評価の理由は、付けると★1 にします）"
      aria-haspopup="listbox"
      aria-expanded={open}
      disabled={disabled}
      title={markTitle}
      onClick={() => setOpen((v) => !v)}
      onMouseEnter={() => hover(null)}
    >
      {have.length > 0 && <span className={`stars-more-count${countKind}`}>{have.length}</span>}
      <svg className="stars-more-chevron" width="10" height="10" viewBox="0 0 10 10" aria-hidden="true">
        <path d="M2 3.5 5 6.5 8 3.5" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round" />
      </svg>
    </button>
  );
  // ★の札の見た目: on は付いている★、pv はポインターのある★まで（付く★）
  const previewing = hov != null && !disabled;
  const lit = (n: number) => previewing && n <= Math.min(hov ?? 0, 5);
  // ★か神を押したら、開いている★の理由のプルダウンは閉じる（理由を選んでから★を付ける流れ）
  const rate = (n: number) => {
    setOpen(false);
    onRate(n);
  };
  const boxClass = (n: number) => `star-box${n <= value ? " on" : ""}${lit(n) ? " pv" : ""}`;
  const starTitle = (n: number) =>
    !guide
      ? n === value
        ? `★${n}（もう一度押すと外す）`
        : `★${n}`
      : n === value
        ? `★${n} ${ratingName(n)}（もう一度押すと外す）`
        : `★${n} ${ratingName(n)}: ${RATING_GUIDE.find((g) => g.n === n)?.rule ?? ""}`;
  return (
    <div
      ref={box}
      className={`star-picker${small ? " small" : ""}${previewing ? " previewing" : ""}`}
      role="group"
      aria-label={god ? "評価（1〜5 のキーと、神は 6 のキーでも付けられます）" : "評価"}
      onMouseLeave={() => hover(null)}
    >
      {/* ★1〜神を 1 つの枠にまとめる（中は★ごとの札に細い線で区切る） */}
      <span className="star-frame">
        {[1, 2, 3, 4, 5].map((n) => (
          <span key={n} className={boxClass(n)}>
            <button
              type="button"
              className={`star${n <= value ? " on" : ""}${lit(n) ? " pv" : ""}`}
              aria-label={guide ? `星${n}（${ratingName(n)}）` : `星${n}`}
              aria-pressed={n === value}
              disabled={disabled}
              title={starTitle(n)}
              onClick={() => rate(n)}
              onMouseEnter={() => hover(n)}
              onFocus={() => hover(n)}
              onBlur={() => hover(null)}
            >
              <StarGlyph />
            </button>
          </span>
        ))}
        {god && (
          <span className={`star-box god-box${value >= GOD ? " on" : ""}${previewing && hov === GOD ? " pv" : ""}`}>
            <button
              type="button"
              className={`god${value >= GOD ? " on" : ""}${previewing && hov === GOD ? " pv" : ""}`}
              aria-label="神（★5 を超えるとっておき）"
              aria-pressed={value >= GOD}
              disabled={disabled}
              title={value >= GOD ? "神（もう一度押すと外す）" : `神: ${RATING_GUIDE[0].rule}`}
              onClick={() => rate(GOD)}
              onMouseEnter={() => hover(GOD)}
              onFocus={() => hover(GOD)}
              onBlur={() => hover(null)}
            >
              神
            </button>
          </span>
        )}
      </span>
      {/* 枠の右に ▾（評価の理由） */}
      {markButton}
      {open && onMark && (
        <div
          ref={pop}
          className={`stars-pop${up ? " up" : ""}`}
          style={maxH != null ? { maxHeight: maxH, overflowY: "auto" } : undefined}
          role="listbox"
          aria-multiselectable="true"
          aria-label="評価の理由"
        >
          {(
            [
              ["bad", "悪い評価の理由", "付けると★1 に", "付けると、★がないか★3 以上・神なら★1 にします（★1・★2 はもう悪い評価なので、そのまま）", BAD_MARKS],
              ["good", "良い評価の理由", "★はそのまま", "付けても★は変えません", GOOD_MARKS],
            ] as const
          ).map(([kind, label, note, tip, list]) => (
            <div key={kind} className={`stars-pop-group ${kind}`} role="group" aria-label={`${label}（${note}）`}>
              {/* 見出しと、付けると★がどうなるかの短い注記（くわしくはポインターを乗せたときの説明に） */}
              <div className={`stars-pop-label ${kind}`} title={tip}>
                {label}
                <span className="stars-pop-note">{note}</span>
              </div>
              {list.map((m) => (
                <button key={m} type="button" role="option" className={`stars-pop-item ${kind}`} aria-selected={have.includes(m)} onClick={() => onMark(m)}>
                  <span className="stars-pop-check" aria-hidden="true">
                    {have.includes(m) && (
                      <svg width="12" height="12" viewBox="0 0 12 12">
                        <path d="M2.5 6.2 5 8.6 9.6 3.6" fill="none" stroke="currentColor" strokeWidth="1.9" strokeLinecap="round" strokeLinejoin="round" />
                      </svg>
                    )}
                  </span>
                  {m}
                </button>
              ))}
            </div>
          ))}
        </div>
      )}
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

/** 1 枚選んだとき: 画像（押すとビュワー）・★と★の付け方・判定・生成の設定・プロンプト・操作・同じ設定の作例。
 * 窓の高さに収まるよう、画像は残りの高さに合わせて縮み（欄が広ければ、画像の横に情報を並べる）、操作は小さなボタンにする */
export function OutImageDetail({ img, ops, onView }: { img: ImageRecord; ops: ImageOps; onView: () => void }) {
  // アップスケールした画像があれば、そちらを出す（元の画像に切り替えられる）
  const [original, setOriginal] = useState(false);
  const shownUpscaled = !!img.upscaled && !original;
  const src = shownUpscaled ? img.upscaled! : img.path;
  // 出している画像の大きさ（アップスケールした画像は、読み込んでから分かる）
  const [natural, setNatural] = useState<{ src: string; w: number; h: number } | null>(null);
  const shownSize = !shownUpscaled ? `${img.width} × ${img.height}` : natural?.src === src ? `${natural.w} × ${natural.h}` : "アップスケール後";
  // 画像の縦横比（画像の枠を、画像より縦長にしない）
  const ratio = natural?.src === src ? natural.h / natural.w : img.height / Math.max(1, img.width);
  const up = upscaleLabel(img, ops);
  const rv = reviewLabel(img, ops);
  // 言葉で直すとき、構図を残す（同じシード）か
  const [keepSeed, setKeepSeed] = useState(true);
  // ★の上にポインターがあれば、その★（★の付け方の行を目立たせる）
  const [hoverStar, setHoverStar] = useState<number | null>(null);
  return (
    <section className="card ref-detail out-detail" aria-label="選んだ画像の中身" style={{ "--ar": ratio } as CSSProperties}>
      <div className="out-detail-top">
        <button type="button" className="ref-big-open out-detail-figure" onClick={onView} title="ビュワーで大きく見る（一覧でダブルクリック・Enter でも）">
          <img
            className="ref-big"
            src={fileUrl(src)}
            alt="選んだ画像（押すとビュワーで大きく見られます）"
            onLoad={(e) => setNatural({ src, w: e.currentTarget.naturalWidth, h: e.currentTarget.naturalHeight })}
          />
        </button>
        <div className="out-detail-info">
          <div className="ref-detail-head">
            <div className="chips">
              <span className={`chip verdict-chip ${img.verdict}`}>{VERDICT_LABEL[img.verdict]}</span>
              <span className="chip" title={shownUpscaled ? "アップスケールした画像の大きさ" : "焼いた大きさ"}>
                {shownSize}
              </span>
            </div>
            <StarPicker value={img.rating} onRate={(n) => ops.rate(img, n)} onHover={setHoverStar} marks={img.marks} onMark={(m) => ops.toggleMark(img, m)} />
            {/* ★の付け方は、★にポインターを乗せている間だけ浮かせて出す（画像とプロンプトの間を空けない） */}
            {hoverStar != null && <RatingGuide value={img.rating} hover={hoverStar} float />}
          </div>
          {img.marks.length > 0 && (
            <div className="detail-marks" aria-label="付けている評価の理由">
              {/* 悪い評価の理由は赤、良い評価の理由は緑（2026-11-20） */}
              {img.marks.map((m) => (
                <span key={m} className={`chip out-mark-chip${markKind(m) ? ` ${markKind(m)}` : ""}`} title={markKind(m) === "bad" ? "悪い評価の理由" : markKind(m) === "good" ? "良い評価の理由" : undefined}>
                  {m}
                </span>
              ))}
            </div>
          )}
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
          {img.reasons.length > 0 && (
            <ul className="out-reasons">
              {img.reasons.map((r) => (
                <li key={r}>{r}</li>
              ))}
            </ul>
          )}
          <dl className="out-settings">
            {[...imageSettingRows(img), ["焼いた日時", fmtFull(img.createdAt)] as [string, string]].map(([k, v]) => {
              // モデルは短い名前にし、フォルダー・拡張子つきの名前はポインターを当てると出す
              const model = k === "モデル" ? img.checkpoint : null;
              return (
                // 長い値（モデル・LoRA・img2img）は 1 行を使い、短い値は幅があれば 2 つずつ並べる
                <div key={k} className={k === "モデル" || k === "LoRA" || k === "img2img" ? "wide" : undefined}>
                  <dt>{k}</dt>
                  <dd title={model ?? undefined}>{model ? shortModelName(model) : v}</dd>
                </div>
              );
            })}
          </dl>
          {/* プロンプトも画像の右の欄に続けて出す（右の欄が画像より背高でも、画像とプロンプトの間を空けない。2026-11-20） */}
          <div className="out-text">
            <div className="out-text-head">
              <span className="label-text">プロンプト</span>
              <button type="button" className="btn small" onClick={() => copyText(img.positive, "プロンプト")} disabled={!img.positive}>
                コピー
              </button>
            </div>
            <div className="civ-text">{img.positive || "（なし）"}</div>
          </div>
          <div className="out-text">
            <span className="label-text">ネガティブ</span>
            <div className="civ-text neg">{img.negative || "（なし）"}</div>
          </div>
          {img.tags.length > 0 && (
            <details className="out-tags">
              <summary className="muted">タガーが推定したタグ（{img.tags.length}）</summary>
              <p className="code">{img.tags.join(", ")}</p>
            </details>
          )}
        </div>
      </div>
      {img.review && <ImageReview review={img.review} />}

      <div className="row-actions out-actions" role="group" aria-label="焼き直す・仕上げ・そのほか">
        <button
          type="button"
          className="btn small primary flame-btn"
          onClick={() => ops.regenerate(img, true)}
          title={img.upscaled ? "同じプロンプト・設定・シードで、焼成の画面に入れます（アップスケールした画像なので、焼き上がったら同じようにアップスケールします）" : "同じプロンプト・設定・シードで、焼成の画面に入れます"}
        >
          同じ設定で再生成
        </button>
        <button type="button" className="btn small" onClick={() => ops.regenerate(img, false)}>
          シードだけ変える
        </button>
        <button
          type="button"
          className="btn small"
          onClick={() => ops.regenerate(img, false, src)}
          title={
            shownUpscaled
              ? "アップスケールした画像をもとの画像にして、その大きさのまま弱めの強さで仕上げ直します（焼成の画面で強さを選べます）"
              : "この画像をもとの画像にして、同じプロンプト・設定で焼き直します（焼成の画面で強さを選べます）"
          }
        >
          {shownUpscaled ? "アップスケール後で img2img" : "この画像で img2img"}
        </button>
        {ops.rokuro && <RokuroButtons img={img} ops={ops} />}
        <button type="button" className="btn small" onClick={() => ops.upscale(img)} disabled={ops.upscaleWait(img.id) != null || !ops.canUpscale} title={up.title}>
          {up.text}
        </button>
        <button type="button" className="btn small" onClick={() => ops.review(img)} disabled={ops.reviewing != null || !ops.canReview} title={rv.title}>
          {rv.text}
        </button>
        <button type="button" className="btn small" onClick={() => ops.exportIds([img.id])} disabled={ops.exporting}>
          書き出す
        </button>
        <button type="button" className="btn small" onClick={() => ops.reveal(img)} title="画像のあるフォルダを、エクスプローラーで開きます">
          場所を開く
        </button>
        {img.verdict === "fired" ? (
          <button type="button" className="btn small" onClick={() => ops.changeVerdict(img, "cracked")} title="破綻している画像として、ひび割れに移します（破綻判定の学習データになります）">
            棄却する
          </button>
        ) : (
          <button type="button" className="btn small primary" onClick={() => ops.changeVerdict(img, "fired")} title="誤判定として、焼き上がりに戻します（破綻判定の学習データになります）">
            焼き上がりに戻す
          </button>
        )}
      </div>
      <WordsFix
        id={`words-${img.id}`}
        title="言葉で直して焼き直す"
        action="直して焼き直す"
        busy={ops.wordsFixing ? "LLM が直しています…" : null}
        blocked={ops.wordsBlocked}
        keepSeed={{ value: keepSeed, onChange: setKeepSeed }}
        onSubmit={(t) => ops.wordsFix([img], t, keepSeed)}
        compact
      />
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
