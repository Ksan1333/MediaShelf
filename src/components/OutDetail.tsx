// 窯出しの右の欄（作例の右の欄と同じ形）: 選んだ焼いた画像の中身と操作、複数選んだときのまとめての操作
// （1 枚のときの操作をすべて、まとめてできる。焼き直しは焼成の予約に、アップスケールは順番待ちに入れる）。
// 焼いた画像のビュワー（OutViewer）とも、生成の設定・LLM のレビュー・★の出し方を合わせる。
// 「言葉で直して焼き直す」: どう直すかを日本語で書くと、LLM がプロンプトを直して焼成の予約に入れる（1 枚でも、まとめてでも）。
import { useCallback, useEffect, useLayoutEffect, useRef, useState, type CSSProperties, type KeyboardEvent as ReactKeyboardEvent } from "react";
import { createPortal } from "react-dom";
import { Icon } from "./icons";
import { RefThumb } from "./RefMedia";
import { SameRefs } from "./SameRefs";
import { copyText } from "./viewerKit";
import { WordsFix } from "./WordsFix";
import { api, fileUrl, shortModelName, VERDICT_LABEL, type ImageRecord, type OutItem, type RerunMode, type Review, type SameRef, type Verdict } from "../lib/api";

/** ★の理由の札（付けた文字のまま保存する） */
export const EXPLORE_MARKS = ["キャラが似ていない", "破綻（手・顔・体）", "絵柄が合わない", "構図・ポーズがいまいち", "画質が粗い"];

/** 焼いた画像への操作（窯出しの画面が持ち、右の欄とビュワーで同じものを使う） */
export interface ImageOps {
  /** ★の理由の印を付ける・外す */
  toggleMark: (img: ImageRecord, mark: string) => void;
  /** ★を付ける。toggle なら、同じ★をもう一度押すと外す（★のプルダウンとキーの 0〜6 はそのまま付け、0 で外す） */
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

/** ★の上の「神」（★6 として保存する。分析では★5 と同じく「気に入った」に、夜なべでは★5 の 2 倍「良い」に数える） */
export const GOD = 6;
/** ★の短い書き方（★3・神） */
export const starText = (r: number) => (r >= GOD ? "神" : `★${r}`);

/** ★の付け方（★のプルダウンに並べる）。
 * ★4 以上は「気に入った画像」として、傾向（分析）・焼成の「自動で設定」・夜なべの結果に使い、★1・2 は「よくない」と数える */
export const RATING_GUIDE: { n: number; name: string; rule: string }[] = [
  { n: GOD, name: "神", rule: "何度も見返したい、とっておきの 1 枚" },
  { n: 5, name: "最高", rule: "直さずにそのまま使える会心作" },
  { n: 4, name: "よい", rule: "小さな粗だけで、使える" },
  { n: 3, name: "ふつう", rule: "崩れはないが、残すほどでない" },
  { n: 2, name: "いまいち", rule: "顔・手・構図などに崩れがある" },
  { n: 1, name: "失敗", rule: "使えない。この設定は避けたい" },
];

const ratingName = (n: number) => RATING_GUIDE.find((g) => g.n === n)?.name ?? "";
const ratingRule = (n: number) => RATING_GUIDE.find((g) => g.n === n)?.rule ?? "";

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

/** ★の形（字の★はフォントで形と太さが変わるので、角を丸めた絵で描く） */
const STAR_PATH = "M12 3.4 14.51 9.44 21.04 9.96 16.07 14.22 17.58 20.59 12 17.18 6.42 20.59 7.93 14.22 2.97 9.96 9.49 9.44Z";

function StarGlyph() {
  return (
    <svg className="star-glyph" viewBox="0 0 24 24" aria-hidden="true">
      <path d={STAR_PATH} />
    </svg>
  );
}

/**
 * ★の札の並び（押すと付ける。同じ★をもう一度押すと外す）。いまはレシピの★だけ（窯出しと夜なべは、2026-11-20 から StarSelect のプルダウン）。
 * ★は 1 つずつ札（.star-box）に入れ、ポインター・フォーカスのある★までを光らせ、押すと外れる★は灰色に戻して、押すとどうなるかを先に見せる
 */
export function StarPicker({ value, onRate, disabled = false, small = false }: { value: number; onRate: (n: number) => void; disabled?: boolean; small?: boolean }) {
  // ポインター・フォーカスのある★（そこまでを光らせる）
  const [hov, setHov] = useState<number | null>(null);
  const previewing = hov != null && !disabled;
  const lit = (n: number) => previewing && n <= (hov ?? 0);
  return (
    <div className={`star-picker${small ? " small" : ""}${previewing ? " previewing" : ""}`} role="group" aria-label="評価" onMouseLeave={() => setHov(null)}>
      {[1, 2, 3, 4, 5].map((n) => (
        <span key={n} className={`star-box${n <= value ? " on" : ""}${lit(n) ? " pv" : ""}`}>
          <button
            type="button"
            className={`star${n <= value ? " on" : ""}${lit(n) ? " pv" : ""}`}
            aria-label={`星${n}`}
            aria-pressed={n === value}
            disabled={disabled}
            title={n === value ? `★${n}（もう一度押すと外す）` : `★${n}`}
            onClick={() => onRate(n)}
            onMouseEnter={() => setHov(n)}
            onFocus={() => setHov(n)}
            onBlur={() => setHov(null)}
          >
            <StarGlyph />
          </button>
        </span>
      ))}
    </div>
  );
}

/** ✓（プルダウンの選んでいる★・付けている理由） */
function Tick({ size = 12 }: { size?: number }) {
  return (
    <svg width={size} height={size} viewBox="0 0 12 12" aria-hidden="true">
      <path d="M2.5 6.2 5 8.6 9.6 3.6" fill="none" stroke="currentColor" strokeWidth="1.9" strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  );
}

/** ★を 5 つ並べ、n 個までを金色にする（プルダウンの欄と一覧の行） */
function Stars({ n }: { n: number }) {
  return (
    <span className="ss-stars" aria-hidden="true">
      {[1, 2, 3, 4, 5].map((k) => (
        <svg key={k} className={`ss-star${k <= n ? " on" : ""}`} viewBox="0 0 24 24">
          <path d={STAR_PATH} />
        </svg>
      ))}
    </span>
  );
}

/** 開くまでの一覧の置き場所（大きさを測ってから置く） */
const HIDDEN_SPOT: CSSProperties = { left: 0, top: 0, visibility: "hidden" };
/** 一覧の中で、↑↓ で移れる行 */
const SS_ITEMS = "[role^='menuitem']:not(:disabled)";

/**
 * ★のプルダウン（窯出しの右の欄・ビュワー・まとめて★・動画・夜なべのチェック。2026-11-20）。
 * 欄には今の★を出し、押すと「神・★5〜★1・★を外す」（★の付け方とキーを添える）と★の理由（チェックボックス）を並べた一覧を開く。
 * ★を選ぶと閉じる（今と同じ★でも onRate を呼ぶ。夜なべでは次へ進むため）。理由はいくつでも付け外しでき、閉じない。
 * 一覧の中では 0〜6 のキーでも★を選べ、↑↓ で移り、Esc・Tab で閉じる。一覧は body に出して（position: fixed）、切れる枠の外に出し、
 * 下に入りきらず上のほうが広ければ上に開く。ビュワーは data-own-keys の中のキーを一覧に任せる（viewerKit）
 */
export function StarSelect({
  value,
  onRate,
  disabled = false,
  small = false,
  god = true,
  mixed = false,
  marks,
  onMark,
}: {
  value: number;
  /** 選んだ★（0 は外す） */
  onRate: (n: number) => void;
  disabled?: boolean;
  /** ビュワーの操作の帯（少し低く） */
  small?: boolean;
  /** 神（★5 の上）を出すか。動画は★5 まで（分析・片付けの説明も出さない） */
  god?: boolean;
  /** まとめて★で、選んだ画像の★がそろっていない */
  mixed?: boolean;
  /** 付けている印。onMark があれば、一覧に★の理由も並べる */
  marks?: string[];
  onMark?: (mark: string) => void;
}) {
  const [open, setOpen] = useState(false);
  const [spot, setSpot] = useState<CSSProperties | null>(null);
  const btn = useRef<HTMLButtonElement>(null);
  const pop = useRef<HTMLDivElement>(null);
  const top = god ? GOD : 5;
  const shown = mixed ? 0 : Math.min(value, top);
  const levels = god ? [GOD, 5, 4, 3, 2, 1] : [5, 4, 3, 2, 1];
  const have = (marks ?? []).filter((m) => EXPLORE_MARKS.includes(m));

  const close = (refocus: boolean) => {
    setOpen(false);
    if (refocus) btn.current?.focus({ preventScroll: true });
  };
  const choose = (n: number) => {
    close(true);
    onRate(n);
  };
  // 欄の下（入りきらず上のほうが広ければ上）に、窓からはみ出さないように置く
  const place = useCallback(() => {
    const b = btn.current;
    const p = pop.current;
    if (!b || !p) return;
    const r = b.getBoundingClientRect();
    const vw = window.innerWidth;
    const vh = window.innerHeight;
    const m = 8;
    const below = vh - r.bottom - m - 4;
    const above = r.top - m - 4;
    const down = below >= p.scrollHeight || below >= above;
    const left = Math.max(m, Math.min(r.left, vw - p.offsetWidth - m));
    const maxHeight = Math.max(120, down ? below : above);
    setSpot(down ? { left, top: r.bottom + 4, maxHeight } : { left, bottom: vh - r.top + 4, maxHeight });
  }, []);
  useLayoutEffect(() => {
    if (open) place();
    else setSpot(null);
  }, [open, place, have.length]);
  // 置いたら、選んでいる★（なければ最初の行）にフォーカスを移す（キーで続けて選べるように。置くまでは隠していてフォーカスできない）
  const placed = spot != null;
  useEffect(() => {
    if (!open || !placed) return;
    const p = pop.current;
    (p?.querySelector<HTMLElement>("[role='menuitemradio'][aria-checked='true']") ?? p?.querySelector<HTMLElement>(SS_ITEMS))?.focus({ preventScroll: true });
  }, [open, placed]);
  // 外を押すと閉じる。窓の大きさが変わったり、まわりがスクロールしたりしたら置き直す
  useEffect(() => {
    if (!open) return;
    const away = (e: PointerEvent) => {
      const t = e.target as Node;
      if (!pop.current?.contains(t) && !btn.current?.contains(t)) setOpen(false);
    };
    const onScroll = (e: Event) => {
      if (!pop.current?.contains(e.target as Node)) place();
    };
    window.addEventListener("resize", place);
    window.addEventListener("scroll", onScroll, true);
    document.addEventListener("pointerdown", away, true);
    return () => {
      window.removeEventListener("resize", place);
      window.removeEventListener("scroll", onScroll, true);
      document.removeEventListener("pointerdown", away, true);
    };
  }, [open, place]);
  // ★がほか（キー・次の画像）で変わったか、押せなくなったら閉じる
  useEffect(() => setOpen(false), [value, disabled]);

  const onKey = (e: ReactKeyboardEvent) => {
    if (e.nativeEvent.isComposing) return;
    const items = [...(pop.current?.querySelectorAll<HTMLElement>(SS_ITEMS) ?? [])];
    const i = items.indexOf(document.activeElement as HTMLElement);
    const move = (k: number) => items[(k + items.length) % items.length]?.focus();
    if (e.key === "ArrowDown") move(i + 1);
    else if (e.key === "ArrowUp") move(i < 0 ? items.length - 1 : i - 1);
    else if (e.key === "Home") move(0);
    else if (e.key === "End") move(items.length - 1);
    else if (e.key === "Escape" || e.key === "Tab") close(true);
    else if (!e.ctrlKey && !e.altKey && !e.metaKey && /^[0-9]$/.test(e.key) && Number(e.key) <= top) choose(Number(e.key));
    else return;
    e.preventDefault();
    e.stopPropagation();
  };

  const text = mixed ? "まちまち" : shown >= GOD ? "" : shown > 0 ? ratingName(shown) : "★なし";
  const state = mixed ? "選んだ画像の★がそろっていません" : shown >= GOD ? "神" : shown > 0 ? `★${shown} ${ratingName(shown)}` : "★なし";
  return (
    <>
      <button
        ref={btn}
        type="button"
        className={`select star-select${small ? " small" : ""}${open ? " open" : ""}${shown >= GOD ? " god" : shown > 0 ? " rated" : ""}`}
        aria-haspopup="menu"
        aria-expanded={open}
        aria-label={`評価: ${state}${have.length > 0 ? `、★の理由 ${have.length} 個` : ""}（押すと選べます）`}
        disabled={disabled}
        title={`${state}${have.length > 0 ? `（理由: ${have.join("・")}）` : ""}。押すと★${onMark ? "と★の理由" : ""}を選べます${god ? "。★4 以上（神も）は「気に入った」画像として分析に使います。★を付けた棄却画像（ひび割れ・素焼き）は、片付けで消えません" : ""}`}
        onClick={() => (open ? close(false) : setOpen(true))}
        onKeyDown={(e) => {
          // 開いている間は、欄にフォーカスがあっても一覧と同じキー（↑↓・0〜6・Esc）にする
          if (open) onKey(e);
          else if (e.key === "ArrowDown" || e.key === "ArrowUp") {
            e.preventDefault();
            e.stopPropagation();
            setOpen(true);
          }
        }}
      >
        <Stars n={shown >= GOD ? 5 : shown} />
        {shown >= GOD && <span className="ss-god">神</span>}
        {text && <span className="star-select-text">{text}</span>}
        {have.length > 0 && <span className="star-select-reasons">理由 {have.length}</span>}
      </button>
      {open &&
        createPortal(
          <div ref={pop} className="ss-pop" role="menu" aria-label="★と★の理由" tabIndex={-1} data-own-keys="" style={spot ?? HIDDEN_SPOT} onKeyDown={onKey}>
            <div className="ss-head" role="presentation">
              <span>★を付ける</span>
              <span>キーの {top === GOD ? "1〜6" : "1〜5"}・0 でも</span>
            </div>
            {levels.map((n) => {
              const on = !mixed && shown === n;
              return (
                <button
                  key={n}
                  type="button"
                  role="menuitemradio"
                  aria-checked={on}
                  className={`ss-item ss-level${on ? " on" : ""}`}
                  title={`${starText(n)}${n === GOD ? "" : ` ${ratingName(n)}`}: ${ratingRule(n)}`}
                  onClick={() => choose(n)}
                >
                  <span className="ss-tick">{on && <Tick />}</span>
                  {n === GOD ? <span className="ss-god">神</span> : <Stars n={n} />}
                  <span className="ss-name">{n === GOD ? "" : ratingName(n)}</span>
                  <span className="ss-rule">{ratingRule(n)}</span>
                  <kbd className="ss-key">{n}</kbd>
                </button>
              );
            })}
            <button type="button" role="menuitem" className="ss-item ss-clear" disabled={shown === 0 && !mixed} onClick={() => choose(0)}>
              <span className="ss-tick" />
              <span>★を外す</span>
              <kbd className="ss-key">0</kbd>
            </button>
            {onMark && (
              <>
                <div className="ss-sep" role="separator" />
                <div className="ss-head" role="presentation">
                  <span>★の理由（いくつでも）</span>
                </div>
                {EXPLORE_MARKS.map((m) => (
                  <button key={m} type="button" role="menuitemcheckbox" aria-checked={have.includes(m)} className="ss-item ss-reason" onClick={() => onMark(m)}>
                    <span className="ss-box">{have.includes(m) && <Tick />}</span>
                    <span>{m}</span>
                  </button>
                ))}
              </>
            )}
          </div>,
          document.body,
        )}
    </>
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
            {/* ★はプルダウンで選ぶ（★の付け方と★の理由も一覧に並べる。2026-11-20） */}
            <StarSelect value={img.rating} onRate={(n) => ops.rate(img, n, false)} marks={img.marks} onMark={(m) => ops.toggleMark(img, m)} />
          </div>
          {img.marks.length > 0 && (
            <div className="detail-marks" aria-label="付けている印">
              {img.marks.map((m) => (
                <span key={m} className="chip out-mark-chip">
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
  /** ★を付ける（0 で外す） */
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
  // みんな同じ★なら、その★を出す（そろっていなければ「まちまち」）
  const same = images.length > 0 && images.every((i) => i.rating === images[0].rating);
  const common = same ? images[0].rating : 0;
  const mixed = images.length > 1 && !same;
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
              <StarSelect value={common} mixed={mixed} onRate={bulk.rate} />
              <span className="muted">選んだ画像にまとめて付けます（キーの 1〜6・0 でも）</span>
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
