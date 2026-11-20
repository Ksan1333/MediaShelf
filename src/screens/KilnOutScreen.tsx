// 窯出し画面: 焼いた画像を「焼き上がり」と「ひび割れ・素焼き」に分けて一覧する。保存した作例（Civitai の画像）は「作例」、
// 保存したプロンプトは「レシピ」（ワイルドカードは右の欄）、キャラクターシートは「キャラクター」のタブ（2026-11-18 に、
// レシピ帳をここにまとめた）。「すべて」は焼き上がりと作例をいっしょに並べる。タグの絞り込みは焼いた画像と作例で同じもの。
// 表示は作例のタブ（RefsPanel）と同じ: 日ごとに区切ったカード（画像と、モデル・プロンプトの見出し）を並べ、
// クリックで選ぶと右の欄に中身と操作が出る（一覧をスクロールしても見えたまま）。Windows のエクスプローラーと同じく、
// Ctrl＋クリックで足す・外す、Shift＋クリックで範囲、Ctrl+A ですべて。複数選ぶと、1 枚のときの操作をまとめてできる
// （★・焼き直しは焼成の予約へ・アップスケールは順番待ちへ・LLM・書き出し・判定・コピー。2 枚なら並べて比べる）。
// ダブルクリック（Enter）で大きく見るビュワー（焼いた画像は OutViewer、作例は作例のビュワー）。1〜5 のキーで★。
// 誤判定は手で直せる（直した結果は破綻判定の学習データになる）。
// 後処理（アップスケール・書き出し）と、★の高い画像の傾向、焼いた画像と同じ設定の作例もここから。
// 2026-11-19 に、タブをサイドバーの「窯出し」「見本」「分析」の項目に移した（何を開くかは App が持つ。OUT_SECTIONS）。
import { PageHeader } from "../components/PageHeader";
import { LoadMore } from "../components/LoadMore";
import { useCallback, useEffect, useMemo, useRef, useState, type ButtonHTMLAttributes, type KeyboardEvent as ReactKeyboardEvent, type MouseEvent as ReactMouseEvent } from "react";
import { useFitHeight } from "../lib/useFitHeight";
import { revealItemInDir } from "@tauri-apps/plugin-opener";
import { CharactersPanel } from "../components/CharactersPanel";
import { ComparePanel } from "../components/ComparePanel";
import { ImageFilterBar } from "../components/ImageFilterBar";
import { Icon } from "../components/icons";
import { badMarkMakesStar1, fmtShot, GOD, markKind, starText, OutImageDetail, OutPickedSummary, type BulkOps, type ImageOps } from "../components/OutDetail";
import { OutViewer } from "../components/OutViewer";
import { ask, openMenu, toast, type MenuItem } from "../components/Overlay";
import { type ModelCtx } from "../components/RefInfo";
import { RefThumb } from "../components/RefMedia";
import { RecipesPanel } from "../components/RecipesPanel";
import { GroupsPanel } from "../components/GroupsPanel";
import { RefDetail, RefsPanel } from "../components/RefsPanel";
import { tagDiff } from "../components/RevisePanel";
import { openRefViewer } from "../components/RefViewer";
import { TrendsPanel } from "../components/TrendsPanel";
import { ExploreReview } from "../components/ExploreReview";
import { copyText } from "../components/viewerKit";
import { useKilnActivity, useUpscaleQueue } from "../lib/kiln";
import { isVideoRef, presetFromRef } from "../lib/refs";
import {
  api,
  dayLabel,
  fileUrl,
  thumbUrl,
  localDay,
  onEvent,
  shortModelName,
  VERDICT_LABEL,
  type Character,
  type Counts,
  type ExportFormat,
  type ExportOptions,
  type ExportResult,
  type FirePreset,
  type ImageFacets,
  type ImageRecord,
  type OutFilter,
  type OutItem,
  type OutQuery,
  type Recipe,
  type RefView,
  type RerunMode,
  type SaveUpdate,
  type SameRef,
  type Settings,
  type UpscaleDone,
  type Verdict,
  type WordsProgress,
} from "../lib/api";
import type { SitePanel } from "./SiteScreen";
import type { RokuroSource } from "./RokuroScreen";
import { ClipsPanel } from "../components/ClipsPanel";

interface Props {
  connected: boolean;
  settings: Settings;
  onSettingsSaved: (s: Settings) => void;
  /** 「同じ設定で再生成」「シードだけ変える」「傾向の設定を使う」「この設定で焼く」が押されたとき */
  onRegenerate: (preset: FirePreset) => void;
  /** サイトの画面を開く（作例の元のページ・使われたモデル） */
  onOpenSite: (url?: string, panel?: SitePanel) => void;
  /** 作例に使われたモデルの手持ち・ダウンロード */
  models: ModelCtx;
  /** レシピの「このレシピで焼く」 */
  onUseRecipe: (recipe: Recipe) => void;
  /** キャラクターの「焼成で使う」 */
  onUseCharacter: (c: Character) => void;
  /** 「ろくろに掛ける」（ろくろの画面へ画像を渡す） */
  onRokuro?: (items: RokuroSource[]) => void;
  /** ろくろの画面を開く */
  onOpenRokuro?: () => void;
  /** 開くもの（サイドバーで選ぶ） */
  tab: OutTab;
  onTab: (t: OutTab) => void;
}

type Tab = OutFilter | "clips" | "trends" | "recipes" | "groups" | "characters" | "explore";
/** この画面で開くもの（サイドバーの「窯出し」「見本」「分析」の項目） */
export type OutTab = Tab;

/**
 * サイドバーの見出しと、その下に並べる項目（2026-11-19 に、画面の上のタブからサイドバーに移した）。
 * 画面の上のタブには、開いている見出しの項目だけを並べる（項目が 1 つなら出さない）
 */
export const OUT_SECTIONS: { id: "kilnout" | "samples" | "analysis"; label: string; tabs: Tab[] }[] = [
  { id: "kilnout", label: "窯出し", tabs: ["all", "fired", "refs", "explore", "clips", "rejected"] },
  { id: "samples", label: "見本", tabs: ["recipes", "groups", "characters"] },
  { id: "analysis", label: "分析", tabs: ["trends"] },
];
export const outSectionOf = (t: Tab) => OUT_SECTIONS.find((s) => s.tabs.includes(t)) ?? OUT_SECTIONS[0];
export const isOutTab = (v: unknown): v is Tab => OUT_SECTIONS.some((s) => s.tabs.includes(v as Tab));

/** 焼いた画像（と作例）をこの画面で並べるタブ。作例・レシピ・キャラクター・傾向は、それぞれの部品が描く */
const isListTab = (t: Tab): t is "fired" | "rejected" | "all" => t === "fired" || t === "rejected" || t === "all";

/** 一度に読み込む枚数 */
const PAGE = 120;
/** アップスケールした画像を img2img で仕上げ直すときの強さ（大きい画像を強く焼き直すと、人や物が増えやすい） */
const UPSCALED_DENOISE = 0.35;

/** タブ（「すべて」は焼き上がりと作例。ひび割れ・素焼きは入れない）。並びはサイドバーと同じ */
const TABS: { value: Tab; label: string; count?: (c: Counts, refs: number) => number }[] = [
  { value: "all", label: "すべて", count: (c, refs) => c.fired + refs },
  { value: "fired", label: "焼き上がり", count: (c) => c.fired },
  { value: "refs", label: "作例", count: (_c, refs) => refs },
  { value: "explore", label: "夜なべ" },
  { value: "clips", label: "動画" },
  { value: "rejected", label: "ひび割れ・素焼き", count: (c) => c.cracked + c.bisque },
  { value: "recipes", label: "レシピ" },
  { value: "groups", label: "組" },
  { value: "characters", label: "キャラクター" },
  { value: "trends", label: "傾向" },
];
/** 見出しの下の一言 */
const TAB_NOTE: Record<Tab, string> = {
  fired: "焼き上がった画像",
  rejected: "ひび割れ・素焼きにした画像",
  refs: "作例（サイトで保存した画像とプロンプト）",
  all: "焼き上がった画像と作例",
  clips: "ろくろで挽いた動画",
  recipes: "保存したプロンプト（本文とベースモデル）",
  groups: "LoRA の組と言葉の組（ワイルドカード）を作る。夜なべで読み込み、言葉の組は本文に __名前__ と書いても使える",
  characters: "キャラクターシート（見た目のタグと LoRA）",
  trends: "残りやすさと★に効いているもの・LoRA のジャンルごとの成績と相性・設定と日ごとの移り変わり",
  explore: "寝ている間に焼いた組み合わせに★を付け、良かったものを見つける",
};
/** まとめて焼成の予約に入れるときの、予約の名前（焼成の画面の予約の一覧に出る） */
function rerunLabel(img: ImageRecord, mode: RerunMode): string {
  const t = fmtShot(img.createdAt);
  if (mode === "same") return `${t} の画像を同じ設定で再生成`;
  if (mode === "seed") return `${t} の画像のシードを変えて焼く`;
  return img.upscaled ? `${t} の画像（アップスケール後）で img2img` : `${t} の画像で img2img`;
}

/** 並べる日時（焼いた画像は焼いた日時、作例は保存した日時） */
const atOf = (i: OutItem) => (i.kind === "image" ? i.createdAt : i.savedAt);
/** 選ぶときの名前（焼いた画像と作例の id は別々に振られている） */
const keyOf = (i: OutItem) => (i.kind === "image" ? `i:${i.id}` : `r:${i.id}`);

/** 一覧の画像の大きさ（覚えておく） */
type Density = "s" | "m" | "l";
const DENSITIES: { value: Density; label: string }[] = [
  { value: "s", label: "小" },
  { value: "m", label: "中" },
  { value: "l", label: "大" },
];
const DENSITY_KEY = "kiln.out.density";
function loadDensity(): Density {
  try {
    const v = localStorage.getItem(DENSITY_KEY);
    return v === "s" || v === "l" ? v : "m";
  } catch {
    return "m";
  }
}

const FORMATS: { value: ExportFormat; label: string }[] = [
  { value: "png", label: "PNG" },
  { value: "jpeg", label: "JPEG" },
  { value: "webp", label: "WebP（可逆）" },
];

function ExportPanel({
  options,
  onChange,
  count,
  minRating,
  onMinRating,
  busy,
  onExport,
  onClose,
}: {
  options: ExportOptions;
  onChange: (o: ExportOptions) => void;
  count: number;
  minRating: number;
  onMinRating: (n: number) => void;
  busy: boolean;
  onExport: () => void;
  onClose: () => void;
}) {
  return (
    <section className="card" aria-label="書き出しの設定">
      <h2>書き出し</h2>
      <div className="grid-2">
        <div className="field">
          <label htmlFor="ex-format">形式</label>
          <select id="ex-format" className="select" value={options.format} onChange={(e) => onChange({ ...options, format: e.target.value as ExportFormat })}>
            {FORMATS.map((f) => (
              <option key={f.value} value={f.value}>
                {f.label}
              </option>
            ))}
          </select>
        </div>
        {options.format === "jpeg" && (
          <div className="field">
            <label htmlFor="ex-quality">JPEG の品質（1〜100）</label>
            <input
              id="ex-quality"
              className="input"
              type="number"
              min={1}
              max={100}
              value={options.jpeg_quality}
              onChange={(e) => onChange({ ...options, jpeg_quality: Math.min(100, Math.max(1, Number(e.target.value) || 92)) })}
            />
          </div>
        )}
        <div className="field">
          <label htmlFor="ex-edge">長辺（画素。0 ならそのまま）</label>
          <input
            id="ex-edge"
            className="input"
            type="number"
            min={0}
            max={16384}
            step={64}
            value={options.long_edge}
            onChange={(e) => onChange({ ...options, long_edge: Math.min(16384, Math.max(0, Math.floor(Number(e.target.value) || 0))) })}
          />
        </div>
        <div className="field">
          <label htmlFor="ex-min">対象</label>
          <select id="ex-min" className="select" value={minRating} onChange={(e) => onMinRating(Number(e.target.value))}>
            <option value={0}>表示中のすべて</option>
            {[3, 4, 5].map((n) => (
              <option key={n} value={n}>
                ★{n}以上
              </option>
            ))}
            <option value={GOD}>神だけ</option>
          </select>
        </div>
      </div>
      <label style={{ display: "flex", gap: 8, alignItems: "center" }}>
        <input
          type="checkbox"
          checked={options.keep_metadata && options.format === "png"}
          disabled={options.format !== "png"}
          onChange={(e) => onChange({ ...options, keep_metadata: e.target.checked })}
        />
        生成情報（プロンプト・シードなど）を残す
      </label>
      <span className="muted" style={{ marginTop: -8 }}>
        {options.format === "png" ? "外すと、画像だけを書き出します。人に渡すときは外すのがおすすめです。" : "JPEG と WebP では生成情報は残りません。"}
      </span>
      <label style={{ display: "flex", gap: 8, alignItems: "center" }}>
        <input type="checkbox" checked={options.prefer_upscaled} onChange={(e) => onChange({ ...options, prefer_upscaled: e.target.checked })} />
        アップスケール済みの画像があればそちらを使う
      </label>
      <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
        <button type="button" className="btn primary flame-btn" disabled={busy || count === 0} onClick={onExport}>
          {busy ? "書き出し中…" : `${count} 枚を書き出す`}
        </button>
        <button type="button" className="btn" onClick={onClose}>
          閉じる
        </button>
      </div>
    </section>
  );
}

export function KilnOutScreen({ connected, settings, onSettingsSaved, onRegenerate, onOpenSite, models, onUseRecipe, onUseCharacter, onRokuro, onOpenRokuro, tab, onTab }: Props) {
  // 右の欄の高さを、窓の中で見えている分にそろえる（下まで見えるように）
  const fitSide = useFitHeight();
  const setTab = onTab;
  const section = outSectionOf(tab);
  const sectionTabs = TABS.filter((t) => section.tabs.includes(t.value));
  // 「この画像の動画」で絞り込むときの画像
  const [clipImage, setClipImage] = useState<number | null>(null);
  const imgSource = (img: ImageRecord): RokuroSource => ({ kind: "image", id: img.id, path: img.path, prompt: img.positive || null });
  const refSource = (r: RefView): RokuroSource => ({ kind: "ref", id: r.id, path: r.filePath, prompt: r.prompt || null });
  const showClips = (img: ImageRecord) => {
    setClipImage(img.id);
    setTab("clips");
  };
  const [items, setItems] = useState<OutItem[]>([]);
  // 焼いた画像（書き出し・比べる・ビュワーで前後に移るのは、焼いた画像だけ）と作例
  const images: ImageRecord[] = useMemo(() => items.flatMap((i) => (i.kind === "image" ? [i] : [])), [items]);
  const refItems: RefView[] = useMemo(() => items.flatMap((i) => (i.kind === "ref" ? [i] : [])), [items]);
  const [loaded, setLoaded] = useState(false);
  const [counts, setCounts] = useState<Counts>({ fired: 0, cracked: 0, bisque: 0 });
  const [refCount, setRefCount] = useState(0);
  const [error, setError] = useState<string | null>(null);
  const [exportOpen, setExportOpen] = useState(false);
  const [exportOptions, setExportOptions] = useState<ExportOptions>(settings.export);
  const [minRating, setMinRating] = useState(0);
  const [exporting, setExporting] = useState(false);
  const [exported, setExported] = useState<ExportResult | null>(null);
  const [reviewing, setReviewing] = useState<number | null>(null);
  // まとめて LLM に見てもらっている（何枚目か）・まとめて焼成の予約に入れている
  const [bulkReviewing, setBulkReviewing] = useState<{ done: number; total: number } | null>(null);
  const [rerunning, setRerunning] = useState(false);
  // 言葉で直して焼き直す: LLM が直している進み具合。焼成・試し焼きの間は LLM を使えない（VRAM を取り合うため）
  const [wordsFixing, setWordsFixing] = useState<WordsProgress | null>(null);
  const activity = useKilnActivity();
  const wordsBlocked = !settings.llm.model.trim()
    ? "設定の「接続」の「ローカル LLM」でモデルを選ぶと使えます。"
    : activity
      ? "窯が空くと使えます（焼いている間は、LLM と画像の生成が VRAM を取り合うため）。"
      : null;
  useEffect(() => onEvent<WordsProgress>("words-progress", (p) => setWordsFixing((cur) => (cur ? p : cur))), []);
  // アップスケールの順番待ち（焼成の合間に 1 枚ずつ。焼成の画面・サイドバーにも出る）
  const upq = useUpscaleQueue();
  const upscaleWait = (id: number): "running" | number | null => {
    if (!upq) return null;
    if (upq.current === id) return "running";
    const i = upq.pending.indexOf(id);
    return i >= 0 ? i + 1 : null;
  };
  // 見出しの「レシピを作る」「キャラクターを作る」
  const [newRecipe, setNewRecipe] = useState(0);
  const [newCharacter, setNewCharacter] = useState(0);
  const [density, setDensityState] = useState<Density>(loadDensity);
  /** 閉じている日（"YYYY-MM-DD"。見出しを押して開閉する） */
  const [closedDays, setClosedDays] = useState<Set<string>>(() => new Set());
  const toggleDay = (d: string) =>
    setClosedDays((prev) => {
      const next = new Set(prev);
      if (next.has(d)) next.delete(d);
      else next.add(d);
      return next;
    });
  function setDensity(d: Density) {
    setDensityState(d);
    try {
      localStorage.setItem(DENSITY_KEY, d);
    } catch {
      // 覚えられなくても表示は変わる
    }
  }
  // 選んでいるもの（1 つなら右の欄に中身を出す）。Shift＋クリックの範囲の起点
  const [picked, setPicked] = useState<Set<string>>(new Set());
  const anchor = useRef<string | null>(null);
  // 選んだ焼いた画像 2 枚を並べて比べているか
  const [comparing, setComparing] = useState(false);
  // 焼いた画像のビュワーで見ている（ids があれば、選んだ画像だけを並べる）
  // own: 一覧にない画像（分析の LoRA の画像など）を、渡された並びのまま見ている（2026-11-20）
  const [viewing, setViewing] = useState<{ startId: number; ids: number[] | null; own?: boolean } | null>(null);
  const [ownImages, setOwnImages] = useState<ImageRecord[]>([]);
  const ownClosed = useRef<(() => void) | null>(null);

  useEffect(() => setExportOptions(settings.export), [settings.export]);

  const [hasMore, setHasMore] = useState(false);
  const [shown, setShown] = useState(PAGE);

  // 絞り込み（タグはすべて含むもの、日はこの PC の時刻で）
  const [tagFilter, setTagFilter] = useState<string[]>([]);
  const [day, setDay] = useState<string | null>(null);
  /** ★で絞る（チェックボックスでいくつでも。0: ★なし、1〜5: ★n のみ、6: 神のみ。空ならすべて。2026-11-20 から複数） */
  const [starFilter, setStarFilter] = useState<number[]>([]);
  const [facets, setFacets] = useState<ImageFacets | null>(null);
  const tagKey = tagFilter.join("\n");
  const starKey = starFilter.join(",");

  // タブや絞り込みを変えたら最初のページから
  useEffect(() => setShown(PAGE), [tab, tagKey, day, starKey]);

  const reload = useCallback(() => {
    if (isListTab(tab)) {
      const query: OutQuery = { filter: tab, tags: tagKey ? tagKey.split("\n") : [], day, stars: starKey ? starKey.split(",").map(Number) : [] };
      api
        .outItems(query, shown + 1)
        .then((list) => {
          setHasMore(list.length > shown);
          setItems(list.slice(0, shown));
          setLoaded(true);
        })
        .catch((e) => setError(String(e)));
      api.outFacets(query).then(setFacets).catch(() => setFacets(null));
    }
    api.imageCounts().then(setCounts).catch(() => {});
    api.refsCount().then(setRefCount).catch(() => {});
  }, [tab, shown, tagKey, day, starKey]);

  useEffect(reload, [reload]);
  // 焼成中に新しい画像が出たら一覧を更新する
  useEffect(() => onEvent<{ last: unknown }>("run-update", (u) => u.last && reload()), [reload]);
  // 作例を保存し終えたら一覧を更新する
  useEffect(() => onEvent<SaveUpdate>("refs-save", (u) => u.state === "done" && reload()), [reload]);
  // アップスケールが 1 枚済んだら、一覧の画像を大きいほうに替える（済んだ知らせは App がまとめて出す）
  useEffect(() => onEvent<UpscaleDone>("upscale-done", (u) => patchImage(u.id, u.image)), []);

  // 一覧を日ごとに区切る（新しい順のまま）
  const groups: { day: string; items: OutItem[] }[] = [];
  for (const it of items) {
    const d = localDay(atOf(it));
    const last = groups[groups.length - 1];
    if (last && last.day === d) last.items.push(it);
    else groups.push({ day: d, items: [it] });
  }
  // 「日をすべて閉じる」のあとに読み込んだ日も、閉じたまま足す（2026-11-20）
  const closeNewDays = useRef(false);
  const seenDays = useRef(new Set<string>());
  const dayKey = groups.map((g) => g.day).join(",");
  useEffect(() => {
    const fresh = dayKey ? dayKey.split(",").filter((d) => !seenDays.current.has(d)) : [];
    for (const d of fresh) seenDays.current.add(d);
    if (closeNewDays.current && fresh.length > 0) setClosedDays((prev) => new Set([...prev, ...fresh]));
  }, [dayKey]);

  // ---- 選ぶ（エクスプローラーと同じ） ----

  // 一覧から消えたもの（絞り込み・判定の変更・削除）は、選んだものからも外す
  useEffect(() => {
    setPicked((cur) => {
      const keys = new Set(items.map(keyOf));
      const next = new Set([...cur].filter((k) => keys.has(k)));
      return next.size === cur.size ? cur : next;
    });
  }, [items]);

  const pickedList = useMemo(() => items.filter((it) => picked.has(keyOf(it))), [items, picked]);
  const pickedImages = pickedList.flatMap((i) => (i.kind === "image" ? [i] : []));
  const pickedRefs = pickedList.flatMap((i) => (i.kind === "ref" ? [i] : []));
  const current = pickedList.length === 1 ? pickedList[0] : null;
  const many = pickedList.length > 1;

  function pickOnly(it: OutItem) {
    const k = keyOf(it);
    setPicked(new Set([k]));
    anchor.current = k;
  }
  const pickAll = () => setPicked(new Set(items.map(keyOf)));
  const clearPicks = () => setPicked(new Set());

  /** クリック: 1 つを選ぶ。Ctrl で足す・外す、Shift で起点からの範囲（Ctrl も押していれば足す） */
  function clickCard(e: ReactMouseEvent | ReactKeyboardEvent, it: OutItem) {
    const k = keyOf(it);
    const ctrl = e.ctrlKey || e.metaKey;
    if (e.shiftKey && anchor.current != null) {
      const index = items.findIndex((x) => keyOf(x) === k);
      const a = items.findIndex((x) => keyOf(x) === anchor.current);
      const [lo, hi] = a < 0 ? [index, index] : [Math.min(a, index), Math.max(a, index)];
      const range = items.slice(lo, hi + 1).map(keyOf);
      setPicked((cur) => new Set(ctrl ? [...cur, ...range] : range));
    } else if (ctrl) {
      setPicked((cur) => {
        const next = new Set(cur);
        if (next.has(k)) next.delete(k);
        else next.add(k);
        return next;
      });
      anchor.current = k;
    } else pickOnly(it);
  }

  function selectTab(t: Tab) {
    setTab(t);
  }
  // 開くものが変わったら（サイドバーから選んだときも）、選んでいたもの・比べる表示をやめる
  useEffect(() => {
    clearPicks();
    setComparing(false);
  }, [tab]);

  // ---- 大きく見る ----

  /** 作例をビュワーで開く（今の一覧の作例を、同じ順に並べる） */
  function openRef(r: RefView) {
    openRefViewer({ items: refItems, startId: r.id, onChanged: reload, onClosed: reload });
  }

  /** ビュワーで見る（焼いた画像は焼いた画像のビュワー、作例は作例のビュワー）。なければ、選んでいるもの・最初のもの */
  function view(it?: OutItem | null) {
    const t = it ?? current;
    if (t?.kind === "ref") return openRef(t);
    const start = t?.kind === "image" ? t : images[0];
    if (start) setViewing({ startId: start.id, ids: null });
    else if (refItems[0]) openRef(refItems[0]);
  }
  const viewPickedImages = () => pickedImages[0] && setViewing({ startId: pickedImages[0].id, ids: pickedImages.map((i) => i.id) });
  const viewPickedRefs = () => openRefViewer({ items: pickedRefs, startId: pickedRefs[0]?.id ?? null, onChanged: reload, onClosed: reload });
  const viewerImages = useMemo(() => {
    if (viewing?.own) return ownImages;
    if (!viewing?.ids) return images;
    const ids = new Set(viewing.ids);
    return images.filter((i) => ids.has(i.id));
  }, [images, viewing, ownImages]);
  /** 一覧にない画像（分析の LoRA の画像など）を、そのままの並びでビュワーで開く。閉じたら onClosed を呼ぶ */
  function viewOwn(list: ImageRecord[], startId: number, onClosed?: () => void) {
    if (list.length === 0) return;
    setOwnImages(list);
    ownClosed.current = onClosed ?? null;
    setViewing({ startId, ids: null, own: true });
  }

  /** ビュワーを閉じた: 一覧で、最後に見ていた画像を選ぶ（選んだ画像だけを見ていたときは、選んだものをそのまま） */
  function closeViewer(lastId: number | null) {
    if (viewing?.own) {
      // 一覧にない画像を見ていた: 一覧の選択は変えず、開いた側に知らせる（★を付け直したものを並べ直す）
      setViewing(null);
      const done = ownClosed.current;
      ownClosed.current = null;
      done?.();
      return;
    }
    const all = viewing?.ids == null;
    setViewing(null);
    if (!all || lastId == null) return;
    const k = `i:${lastId}`;
    setPicked(new Set([k]));
    anchor.current = k;
    requestAnimationFrame(() => document.querySelector<HTMLElement>(`[data-key="${k}"] .ref-card`)?.focus());
  }

  /** 焼いた画像と同じ設定の作例をビュワーで開く。閉じたら、見ていた画像のビュワーに戻る */
  function openSame(img: ImageRecord, list: SameRef[], index: number) {
    const back = viewing;
    setViewing(null);
    openRefViewer({
      items: list,
      startId: list[index]?.id ?? null,
      onChanged: reload,
      onClosed: () => back && setViewing({ ...back, startId: img.id }),
    });
  }

  // ---- 焼いた画像の操作（右の欄・ビュワーで同じもの） ----

  /** 一覧の画像の中身を書き換える（★・判定・アップスケール・レビュー） */
  function patchImage(id: number, fields: Partial<ImageRecord>) {
    setItems((cur) => cur.map((it) => (it.kind === "image" && it.id === id ? { ...it, ...fields } : it)));
    // 一覧にない画像をビュワーで見ているときも、同じように変える
    setOwnImages((cur) => (cur.some((i) => i.id === id) ? cur.map((i) => (i.id === id ? { ...i, ...fields } : i)) : cur));
  }

  async function changeVerdict(img: ImageRecord, verdict: Verdict) {
    // ひび割れとして棄却したら、選んでいたのがその 1 枚なら次の画像（最後なら前）を選ぶ
    const at = items.findIndex((it) => it.kind === "image" && it.id === img.id);
    const next = verdict === "cracked" && at >= 0 && picked.size === 1 && picked.has(keyOf(items[at])) ? (items[at + 1] ?? items[at - 1] ?? null) : null;
    try {
      await api.setImageVerdict(img.id, verdict);
      if (next) {
        const k = keyOf(next);
        setPicked(new Set([k]));
        anchor.current = k;
        requestAnimationFrame(() => document.querySelector<HTMLElement>(`[data-key="${k}"] .ref-card`)?.scrollIntoView({ block: "nearest" }));
      }
      patchImage(img.id, { verdict });
      reload();
      toast(verdict === "fired" ? "焼き上がりに戻しました" : "ひび割れとして棄却しました", "good");
    } catch (e) {
      toast(String(e), "bad");
    }
  }

  /**
   * 画像に埋め込まれた設定を読み、焼成画面へ渡す。keepSeed が false ならシードは毎回新しくする。
   * img2imgPath があれば、その画像（元の画像か、アップスケールした画像）をもとの画像にする。アップスケールした画像なら、
   * その大きさのまま弱めの強さで仕上げ直す。なければ、焼いたときと同じ（img2img で焼いた画像なら同じもとの画像、txt2img なら外す）。
   * アップスケールした画像の設定で焼くときは、焼き上がったら同じようにアップスケールする。
   */
  async function regenerate(img: ImageRecord, keepSeed: boolean, img2imgPath?: string) {
    try {
      const s = await api.imageSummary(img.id);
      setViewing(null);
      const fromUpscaled = !!img2imgPath && img2imgPath === img.upscaled;
      onRegenerate({
        label: img2imgPath ? (fromUpscaled ? "窯出しのアップスケールした画像（img2img）" : "窯出しの画像（img2img）") : "窯出しの画像の設定",
        initImage: img2imgPath
          ? { path: img2imgPath, denoise: fromUpscaled ? UPSCALED_DENOISE : undefined, fullSize: fromUpscaled }
          : img.initImage
            ? { path: img.initImage, denoise: img.initDenoise }
            : null,
        body: s.positive ?? img.positive,
        checkpoint: s.checkpoint,
        seed: keepSeed ? (s.seed ?? img.seed) : null,
        // アップスケールした画像の仕上げ直しは、焼成の画面がその画像の大きさにする
        size: fromUpscaled ? undefined : s.width && s.height ? [s.width, s.height] : [img.width, img.height],
        steps: s.steps,
        cfg: s.cfg,
        sampler: s.sampler,
        loras: s.loras ?? [],
        // もうアップスケールした画像を仕上げ直すときは、もう一度はしない
        upscale: fromUpscaled ? false : !!img.upscaled,
      });
    } catch (e) {
      toast(String(e), "bad");
    }
  }

  /** ★を付ける。toggle なら、同じ★をもう一度押すと外す（キーの 1〜5 はそのまま付け、0 で外す） */
  async function rate(img: ImageRecord, rating: number, toggle = true) {
    const next = toggle && img.rating === rating ? 0 : rating;
    patchImage(img.id, { rating: next });
    try {
      await api.setImageRating(img.id, next);
    } catch (e) {
      toast(`★を付けられませんでした: ${String(e)}`, "bad");
      reload();
    }
  }

  /**
   * 評価の理由を付ける・外す。悪い評価の理由を付けたら★1 にする（★がない・★3 以上・神のとき。★1・★2 はそのまま。badMarkMakesStar1）。
   * 良い評価の理由を付けたときと、外したときは★を変えない（2026-11-20）
   */
  async function toggleMark(img: ImageRecord, mark: string) {
    const have = img.marks ?? [];
    const adding = !have.includes(mark);
    const next = adding ? [...have, mark] : have.filter((m) => m !== mark);
    patchImage(img.id, { marks: next });
    if (adding && markKind(mark) === "bad" && badMarkMakesStar1(img.rating)) void rate(img, 1, false);
    try {
      await api.setImageMarks(img.id, next);
    } catch (e) {
      toast(`印を付けられませんでした: ${String(e)}`, "bad");
      reload();
    }
  }

  function reveal(img: ImageRecord) {
    revealItemInDir(img.upscaled ?? img.path).catch((e) => toast(`エクスプローラーで開けませんでした: ${String(e)}`, "bad"));
  }

  /** アップスケールの順番待ちに入れる（焼成の合間に 1 枚ずつ。済むと一覧の画像が替わる） */
  async function enqueueUpscale(list: ImageRecord[]) {
    if (list.length === 0) return;
    try {
      const s = await api.enqueueUpscale(list.map((i) => i.id));
      const n = list.length;
      // 焼成中なら焼成のあと。ほかに何もしていなければすぐ始まる。していれば、そのあとに続く
      const alone = s.current == null && s.pending.length === n;
      const head =
        s.waiting === "run"
          ? `焼成が終わったら、${n === 1 ? "" : `${n} 枚を`}アップスケールします`
          : alone
            ? n === 1
              ? "アップスケールを始めます"
              : `${n} 枚のアップスケールを、1 枚ずつ始めます`
            : `${n === 1 ? "" : `${n} 枚を`}アップスケールの順番待ちに入れました`;
      toast(`${head}。進み具合は焼成の画面とサイドバーの「焼成」にも出ます`, "good");
    } catch (e) {
      toast(String(e), "bad");
    }
  }

  async function review(img: ImageRecord) {
    setReviewing(img.id);
    try {
      patchImage(img.id, await api.visionReview(img.id));
    } catch (e) {
      toast(String(e), "bad");
    } finally {
      setReviewing(null);
    }
  }

  async function exportIds(ids: number[]) {
    setExporting(true);
    setExported(null);
    try {
      // 選んだ書き出し設定は次回のために残す
      if (JSON.stringify(exportOptions) !== JSON.stringify(settings.export)) {
        const next = { ...settings, export: exportOptions };
        await api.saveSettings(next);
        onSettingsSaved(next);
      }
      const res = await api.exportImages(ids, exportOptions);
      setExported(res);
      toast(res.failed.length > 0 ? `${res.written.length} 枚を書き出しました（${res.failed.length} 枚は書き出せませんでした）` : `${res.written.length} 枚を書き出しました`, res.failed.length > 0 ? "bad" : "good");
    } catch (e) {
      toast(String(e), "bad");
    } finally {
      setExporting(false);
    }
  }

  const ops: ImageOps = {
    toggleMark: (img, m) => void toggleMark(img, m),
    rate: (img, n, toggle = true) => void rate(img, n, toggle),
    regenerate: (img, keepSeed, img2imgPath) => void regenerate(img, keepSeed, img2imgPath),
    changeVerdict: (img, v) => void changeVerdict(img, v),
    upscale: (img) => void enqueueUpscale([img]),
    upscaleWait,
    canUpscale: connected,
    upscaleFactor: settings.upscale_factor,
    exportIds: (ids) => void exportIds(ids),
    exporting,
    review: (img) => void review(img),
    reviewing,
    canReview: !!settings.vision_model,
    reveal,
    openSame,
    wordsFix: (imgs, instruction, keepSeed) => wordsFixMany(imgs, instruction, keepSeed),
    wordsFixing,
    wordsBlocked,
    rokuro: onRokuro ? (img) => onRokuro([imgSource(img)]) : undefined,
    showClips,
  };

  const bulk: BulkOps = {
    rate: (n) => void rateMany(pickedImages, n),
    rerun: (mode) => void rerunMany(pickedImages, mode),
    rerunning,
    upscale: () => upscaleMany(pickedImages),
    canUpscale: connected,
    upscaleFactor: settings.upscale_factor,
    upscaleWait,
    review: () => void reviewMany(pickedImages),
    canReview: !!settings.vision_model,
    reviewing: bulkReviewing,
    wordsFix: (instruction, keepSeed) => wordsFixMany(pickedImages, instruction, keepSeed),
    wordsFixing,
    wordsBlocked,
    verdict: (v) => void verdictMany(pickedImages, v),
    copyPrompts: (kind) => copyPrompts(kind === "image" ? pickedImages.map((i) => i.positive) : pickedRefs.map((r) => r.prompt)),
    reveal: () => pickedImages[0] && reveal(pickedImages[0]),
    exportImages: () => void exportIds(pickedImages.map((i) => i.id)),
    exporting,
    compare: () => setComparing(true),
    viewImages: viewPickedImages,
    viewRefs: viewPickedRefs,
    favorite: (on) => void setFavorite(pickedRefs, on),
    removeRefs: () => void removeRefs(pickedRefs),
    clear: clearPicks,
  };

  // ---- 選んだ焼いた画像をまとめて（右の欄の「N 枚を選んでいます」・右クリック・キー） ----

  /** ★をまとめて付ける（toggle なら、全部がもうその★のとき外す。キーの 1〜5 はそのまま付け、0 で外す） */
  async function rateMany(list: ImageRecord[], n: number, toggle = true) {
    if (list.length === 0) return;
    const next = toggle && list.every((i) => i.rating === n) ? 0 : n;
    for (const i of list) patchImage(i.id, { rating: next });
    try {
      await Promise.all(list.map((i) => api.setImageRating(i.id, next)));
      toast(next === 0 ? `${list.length} 枚の★を外しました` : `${list.length} 枚に★${next} を付けました`, "good");
    } catch (e) {
      toast(`★を付けられませんでした: ${String(e)}`, "bad");
      reload();
    }
  }

  /** 焼成の予約に入れる（1 枚ごとに 1 件。設定は画像に入っている、焼いたときのもの） */
  async function rerunMany(list: ImageRecord[], mode: RerunMode) {
    if (list.length === 0 || rerunning) return;
    setRerunning(true);
    try {
      const res = await api.enqueueFromImages(
        list.map((i) => ({ id: i.id, label: rerunLabel(i, mode) })),
        mode,
      );
      const msgs = [
        res.queued === 0
          ? "焼成の予約に入れられませんでした"
          : res.paused
            ? `焼成の予約に ${res.queued} 件入れました。予約は一時停止中なので、焼成の画面の「予約を見る」から再開すると焼きます`
            : `焼成の予約に ${res.queued} 件入れました。窯が空きしだい 1 件ずつ焼きます（焼成の画面に出ます）`,
      ];
      if (res.failed.length > 0) msgs.push(`入れられなかったもの: ${res.failed.join("、")}`);
      toast(msgs.join("。"), res.failed.length > 0 || res.queued === 0 ? "bad" : res.paused ? "warn" : "good");
    } catch (e) {
      toast(String(e), "bad");
    } finally {
      setRerunning(false);
    }
  }

  /**
   * 言葉で直して焼き直す: どう直すかの注文に合わせて、LLM が 1 枚ずつプロンプトを直し、全部直してから焼成の予約に入れる。
   * keepSeed なら同じシード（構図が残る）、そうでなければシードを変える。入れられたら true（欄を空にする）
   */
  async function wordsFixMany(list: ImageRecord[], instruction: string, keepSeed: boolean): Promise<boolean> {
    if (list.length === 0 || wordsFixing) return false;
    const short = instruction.length > 24 ? `${instruction.slice(0, 24)}…` : instruction;
    setWordsFixing({ done: 0, total: list.length });
    try {
      const res = await api.rerunWithWords(
        list.map((i) => ({ id: i.id, label: `${fmtShot(i.createdAt)} の画像を「${short}」で${keepSeed ? "焼き直し" : "シードを変えて焼き直し"}` })),
        instruction,
        keepSeed,
      );
      const msgs: string[] = [];
      if (res.queued > 0) {
        // 1 枚なら、足した語・消した語も出す
        const one = res.changes.length === 1 ? tagDiff(res.changes[0].before, res.changes[0].after) : null;
        const what = one ? [one.added.length ? `足した語: ${one.added.join(", ")}` : "", one.removed.length ? `消した語: ${one.removed.join(", ")}` : ""].filter(Boolean).join("・") : "";
        msgs.push(
          `${list.length === 1 ? "「" + short + "」に合わせてプロンプトを直し" : `${res.queued} 枚のプロンプトを「${short}」に合わせて直し`}、焼成の予約に入れました${what ? `（${what}）` : ""}`,
          res.paused ? "予約は一時停止中なので、焼成の画面の「予約を見る」から再開すると焼きます" : "窯が空きしだい焼きます（焼成の画面に出ます）",
        );
      }
      if (res.failed.length > 0) msgs.push(`直せなかったもの: ${res.failed.join("、")}`);
      toast(msgs.join("。") || "直せませんでした", res.queued === 0 ? "bad" : res.failed.length > 0 || res.paused ? "warn" : "good");
      return res.queued > 0;
    } catch (e) {
      toast(`直せませんでした: ${String(e)}`, "bad");
      return false;
    } finally {
      setWordsFixing(null);
    }
  }

  /** 右の欄の「言葉で直して焼き直す」の欄へ（右クリックのメニューから） */
  function focusWords(id: string) {
    window.setTimeout(() => document.getElementById(id)?.focus(), 60);
  }

  /** まだの画像をアップスケールの順番待ちに入れる（全部済んでいれば、やり直す。もう順番待ちにあるものは入れない） */
  function upscaleMany(list: ImageRecord[]) {
    const free = list.filter((i) => upscaleWait(i.id) == null);
    const todo = free.filter((i) => !i.upscaled);
    void enqueueUpscale(todo.length > 0 ? todo : free);
  }

  /** 順に LLM に見てもらう（失敗したら、そこでやめる） */
  async function reviewMany(list: ImageRecord[]) {
    if (list.length === 0 || bulkReviewing) return;
    let done = 0;
    setBulkReviewing({ done, total: list.length });
    try {
      for (const img of list) {
        setReviewing(img.id);
        patchImage(img.id, await api.visionReview(img.id));
        done++;
        setBulkReviewing({ done, total: list.length });
      }
      toast(`${done} 枚を LLM に見てもらいました（1 枚ずつ選ぶと、右の欄にレビューが出ます）`, "good");
    } catch (e) {
      toast(`${done} 枚まで見てもらって止まりました: ${String(e)}`, "bad");
    } finally {
      setReviewing(null);
      setBulkReviewing(null);
    }
  }

  /** 判定をまとめて直す（違うものだけ） */
  async function verdictMany(list: ImageRecord[], verdict: Verdict) {
    const todo = list.filter((i) => i.verdict !== verdict);
    if (todo.length === 0) return;
    try {
      for (const i of todo) await api.setImageVerdict(i.id, verdict);
      toast(verdict === "fired" ? `${todo.length} 枚を焼き上がりに戻しました` : `${todo.length} 枚をひび割れとして棄却しました`, "good");
    } catch (e) {
      toast(String(e), "bad");
    }
    reload();
  }

  /** プロンプトをまとめてコピー（同じものは 1 つにし、空行で区切る） */
  function copyPrompts(texts: (string | null | undefined)[]) {
    const uniq = [...new Set(texts.map((t) => (t ?? "").trim()).filter(Boolean))];
    if (uniq.length === 0) return toast("プロンプトがありません", "warn");
    copyText(uniq.join("\n\n"), uniq.length > 1 ? `プロンプト ${uniq.length} 件` : "プロンプト");
  }

  // ---- 作例の操作（作例のタブと同じ） ----

  /** 作例の設定を焼成の画面に入れる。img2img なら、作例の画像をもとの画像にする */
  async function fireFromRef(r: RefView, img2img = false) {
    try {
      const out = await presetFromRef(r, { img2img });
      onRegenerate(out.preset);
    } catch (e) {
      toast(String(e), "bad");
    }
  }

  /** お気に入りにする（`on`）・外す。すでにそうなっているものは飛ばす */
  async function setFavorite(list: RefView[], on: boolean) {
    const ids = new Set(list.filter((r) => (r.favoriteAt != null) !== on).map((r) => r.id));
    if (ids.size === 0) return;
    try {
      await api.refsSetFavorite([...ids], on);
      const now = Math.floor(Date.now() / 1000);
      setItems((cur) => cur.map((it) => (it.kind === "ref" && ids.has(it.id) ? { ...it, favoriteAt: on ? now : null } : it)));
      if (ids.size > 1) toast(on ? `${ids.size} 枚をお気に入りにしました` : `${ids.size} 枚をお気に入りから外しました`, on ? "good" : undefined);
    } catch (e) {
      toast(String(e), "bad");
    }
  }
  /** 全部お気に入りなら外し、そうでなければ全部お気に入りにする */
  const toggleFavorite = (list: RefView[]) => void setFavorite(list, !list.every((r) => r.favoriteAt != null));

  async function removeRefs(list: RefView[]) {
    if (list.length === 0) return;
    const one = list.length === 1;
    const ok = await ask({
      title: one ? "この作例を削除しますか？" : `選んだ ${list.length} 枚の作例を削除しますか？`,
      message: "保存した画像のファイルも消します（Civitai の元のページには残っています）。",
      ok: one ? "削除する" : `${list.length} 枚を削除する`,
      danger: true,
    });
    if (!ok) return;
    try {
      if (one) await api.refsDelete(list[0].id);
      else await api.refsDeleteMany(list.map((r) => r.id));
      toast(one ? "作例を削除しました" : `作例を ${list.length} 枚削除しました`);
    } catch (e) {
      toast(String(e), "bad");
    }
    clearPicks();
    reload();
  }

  // ---- 右クリックのメニュー ----

  function imageMenu(img: ImageRecord): MenuItem[] {
    return [
      { label: "ビュワーで見る", onSelect: () => setViewing({ startId: img.id, ids: null }) },
      { label: "同じ設定で再生成", onSelect: () => void regenerate(img, true) },
      { label: "シードだけ変える", onSelect: () => void regenerate(img, false) },
      { label: img.upscaled ? "アップスケールした画像で img2img" : "この画像で img2img", onSelect: () => void regenerate(img, false, img.upscaled ?? img.path) },
      { label: "言葉で直して焼き直す…（右の欄に書く）", onSelect: () => focusWords(`words-${img.id}`) },
      { label: "ろくろに掛ける（動画にする）", onSelect: () => onRokuro?.([imgSource(img)]), disabled: !onRokuro },
      { label: "この画像の動画を見る", onSelect: () => showClips(img) },
      "separator",
      { label: "書き出す", onSelect: () => void exportIds([img.id]), disabled: exporting },
      { label: "プロンプトをコピー", onSelect: () => copyText(img.positive, "プロンプト"), disabled: !img.positive },
      { label: "エクスプローラーで表示", onSelect: () => reveal(img) },
      "separator",
      { label: "すべて選ぶ（Ctrl+A）", onSelect: pickAll },
      "separator",
      img.verdict === "fired"
        ? { label: "ひび割れとして棄却する", onSelect: () => void changeVerdict(img, "cracked"), danger: true }
        : { label: "焼き上がりに戻す（誤判定）", onSelect: () => void changeVerdict(img, "fired") },
    ];
  }

  function refMenu(r: RefView): MenuItem[] {
    return [
      { label: "ビュワーで見る", onSelect: () => openRef(r) },
      { label: "この設定で焼く", onSelect: () => void fireFromRef(r) },
      { label: "この画像で img2img", onSelect: () => void fireFromRef(r, true), disabled: isVideoRef(r) },
      { label: "ろくろに掛ける（動画にする）", onSelect: () => onRokuro?.([refSource(r)]), disabled: !onRokuro || isVideoRef(r) },
      "separator",
      { label: r.favoriteAt != null ? "お気に入りから外す（F）" : "お気に入りにする（F）", onSelect: () => toggleFavorite([r]) },
      { label: "プロンプトをコピー", onSelect: () => copyText(r.prompt, "プロンプト"), disabled: !r.prompt },
      { label: "元のページを開く（サイトの画面）", onSelect: () => onOpenSite(r.pageUrl) },
      { label: "エクスプローラーで表示", onSelect: () => revealItemInDir(r.filePath).catch((err) => toast(`エクスプローラーで開けませんでした: ${String(err)}`, "bad")) },
      "separator",
      { label: "すべて選ぶ（Ctrl+A）", onSelect: pickAll },
      "separator",
      { label: "削除（Delete）", onSelect: () => void removeRefs([r]), danger: true },
    ];
  }

  function cardMenu(e: ReactMouseEvent, it: OutItem) {
    // 選んだものの上なら、選んだものすべてへの操作
    if (many && picked.has(keyOf(it))) {
      const ni = pickedImages.length;
      const nr = pickedRefs.length;
      const allFav = nr > 0 && pickedRefs.every((r) => r.favoriteAt != null);
      const fired = pickedImages.filter((i) => i.verdict === "fired").length;
      const upFree = pickedImages.filter((i) => upscaleWait(i.id) == null);
      const notUpscaled = upFree.filter((i) => !i.upscaled).length;
      const menu: MenuItem[] = [];
      if (ni === 2) menu.push({ label: "2 枚を並べて比べる", onSelect: () => setComparing(true) });
      if (ni > 0) menu.push({ label: nr > 0 ? `選んだ焼いた画像 ${ni} 枚をビュワーで見る` : `選んだ ${ni} 枚をビュワーで見る`, onSelect: viewPickedImages });
      if (nr > 0) menu.push({ label: ni > 0 ? `選んだ作例 ${nr} 枚をビュワーで見る` : `選んだ ${nr} 枚をビュワーで見る`, onSelect: viewPickedRefs });
      if (ni > 0) {
        menu.push(
          "separator",
          { label: `同じ設定で再生成（${ni} 件を焼成の予約に）`, onSelect: () => void rerunMany(pickedImages, "same"), disabled: rerunning },
          { label: `シードだけ変える（${ni} 件を焼成の予約に）`, onSelect: () => void rerunMany(pickedImages, "seed"), disabled: rerunning },
          { label: `img2img（${ni} 件を焼成の予約に）`, onSelect: () => void rerunMany(pickedImages, "img2img"), disabled: rerunning },
          { label: `言葉で直して焼き直す…（${ni} 件。右の欄に書く）`, onSelect: () => focusWords("words-picked") },
          { label: `ろくろに掛ける（${ni} 枚）`, onSelect: () => onRokuro?.(pickedImages.map(imgSource)), disabled: !onRokuro },
          {
            label:
              upFree.length === 0
                ? `アップスケールを待っています（${ni} 枚）`
                : notUpscaled > 0
                  ? `アップスケール（まだの ${notUpscaled} 枚・×${settings.upscale_factor}）`
                  : `アップスケールをやり直す（${upFree.length} 枚）`,
            onSelect: () => upscaleMany(pickedImages),
            disabled: !connected || upFree.length === 0,
          },
          { label: `LLM に見てもらう（${ni} 枚）`, onSelect: () => void reviewMany(pickedImages), disabled: !settings.vision_model || bulkReviewing != null },
          "separator",
          { label: `選んだ焼いた画像 ${ni} 枚を書き出す`, onSelect: () => void exportIds(pickedImages.map((i) => i.id)), disabled: exporting },
          { label: "プロンプトをまとめてコピー", onSelect: () => copyPrompts(pickedImages.map((i) => i.positive)) },
          { label: "エクスプローラーで表示（最初の 1 枚）", onSelect: () => reveal(pickedImages[0]) },
          "separator",
        );
        if (fired > 0) menu.push({ label: `ひび割れとして棄却する（${fired} 枚）`, onSelect: () => void verdictMany(pickedImages, "cracked"), danger: true });
        if (fired < ni) menu.push({ label: `焼き上がりに戻す（${ni - fired} 枚・誤判定）`, onSelect: () => void verdictMany(pickedImages, "fired") });
      }
      if (nr > 0) {
        menu.push(
          "separator",
          { label: allFav ? `選んだ作例 ${nr} 枚をお気に入りから外す（F）` : `選んだ作例 ${nr} 枚をお気に入りにする（F）`, onSelect: () => void setFavorite(pickedRefs, !allFav) },
          { label: "作例のプロンプトをまとめてコピー", onSelect: () => copyPrompts(pickedRefs.map((r) => r.prompt)) },
        );
      }
      menu.push(
        "separator",
        { label: "すべて選ぶ（Ctrl+A）", onSelect: pickAll, disabled: picked.size === items.length },
        { label: "選ぶのをやめる（Esc）", onSelect: clearPicks },
      );
      if (nr > 0) menu.push("separator", { label: `選んだ ${nr} 枚の作例を削除${ni === 0 ? "（Delete）" : ""}`, onSelect: () => void removeRefs(pickedRefs), danger: true });
      openMenu(e, menu);
      return;
    }
    // 選んでいないものなら、それだけを選ぶ（エクスプローラーと同じ）
    pickOnly(it);
    openMenu(e, it.kind === "image" ? imageMenu(it) : refMenu(it));
  }

  /** 一覧のキー: Ctrl+A ですべて、Esc で選ぶのをやめる、1〜5 で★（0 で外す）、F で作例のお気に入り、Delete で作例を削除 */
  function gridKey(e: ReactKeyboardEvent) {
    const ctrl = e.ctrlKey || e.metaKey;
    if (ctrl && (e.key === "a" || e.key === "A")) {
      e.preventDefault();
      pickAll();
    } else if (e.key === "Escape" && picked.size > 0) {
      e.preventDefault();
      clearPicks();
    } else if (!ctrl && !e.altKey && /^[0-6]$/.test(e.key) && pickedImages.length > 0) {
      e.preventDefault();
      if (pickedImages.length === 1) void rate(pickedImages[0], Number(e.key), false);
      else void rateMany(pickedImages, Number(e.key), false);
    } else if (!ctrl && !e.altKey && (e.key === "f" || e.key === "F") && pickedRefs.length > 0) {
      e.preventDefault();
      toggleFavorite(pickedRefs);
    } else if (e.key === "Delete" && pickedRefs.length > 0 && pickedImages.length === 0) {
      e.preventDefault();
      void removeRefs(pickedRefs);
    }
  }

  /** カードのボタンに付けるもの: クリックで選ぶ、ダブルクリック・Enter で大きく見る、Ctrl+Space で足す・外す、右クリックのメニュー */
  function cardProps(it: OutItem): ButtonHTMLAttributes<HTMLButtonElement> {
    const sel = picked.has(keyOf(it));
    return {
      type: "button",
      className: `ref-card${sel ? " selected" : ""}${many && sel ? " multi" : ""}`,
      "aria-pressed": sel,
      onClick: (e) => clickCard(e, it),
      onDoubleClick: (e) => {
        if (e.ctrlKey || e.metaKey || e.shiftKey) return;
        view(it);
      },
      onKeyDown: (e) => {
        if (e.key === " " && (e.ctrlKey || e.metaKey)) {
          // Ctrl+Space: 足す・外す（エクスプローラーと同じ）
          e.preventDefault();
          clickCard(e, it);
          return;
        }
        if (e.key !== "Enter" || e.repeat) return;
        e.preventDefault();
        pickOnly(it);
        view(it);
      },
      onContextMenu: (e) => cardMenu(e, it),
    };
  }

  function card(it: OutItem) {
    const k = keyOf(it);
    const check = many && picked.has(k) && (
      <span className="ref-check" aria-hidden="true">
        ✓
      </span>
    );
    if (it.kind === "ref") {
      const r = it;
      const fav = r.favoriteAt != null;
      return (
        <div key={k} className="ref-cell" data-key={k}>
          <button {...cardProps(r)} title={r.prompt || "プロンプトなし"}>
            <RefThumb r={r} />
            {check}
            <span className="ref-cap">
              <span className="ref-base">
                {tab === "all" && <span className="visually-hidden">作例・</span>}
                {r.baseModel || "—"}
                {r.author ? `・${r.author}` : ""}
              </span>
              <span className="ref-prompt">{r.prompt || "（プロンプトなし）"}</span>
            </span>
          </button>
          {tab === "all" && (
            <span className="badge ref" aria-hidden="true">
              作例
            </span>
          )}
          <button
            type="button"
            className={`ref-fav${fav ? " on" : ""}`}
            onClick={() => toggleFavorite([r])}
            aria-pressed={fav}
            aria-label={fav ? "お気に入りから外す" : "お気に入りにする"}
            title={fav ? "お気に入りから外す（F）" : "お気に入りにする（F）"}
          >
            <Icon name={fav ? "heartOn" : "heart"} size={18} />
          </button>
        </div>
      );
    }
    const img = it;
    const wait = upscaleWait(img.id);
    return (
      <div key={k} className="ref-cell" data-key={k}>
        <button {...cardProps(img)} title={img.positive || "プロンプトなし"}>
          {/* 一覧には縮小版を出す（元の PNG を並べると、画面が全部を元の大きさで持って重い）。作れなければ元の画像 */}
          <img
            src={thumbUrl(img.path)}
            alt=""
            loading="lazy"
            decoding="async"
            onError={(e) => {
              const el = e.currentTarget;
              const full = fileUrl(img.path);
              if (el.src !== full) el.src = full;
            }}
          />
          {check}
          <span className="ref-cap">
            <span className="ref-base">
              <span className="visually-hidden">
                {VERDICT_LABEL[img.verdict]}
                {img.rating > 0 ? `・${starText(img.rating)}` : ""}
                {wait === "running" ? "・アップスケール中" : wait != null ? "・アップスケール待ち" : img.upscaled ? "・アップスケール済み" : ""}・
              </span>
              {img.checkpoint ? shortModelName(img.checkpoint) : "—"}・{img.width}×{img.height}
            </span>
            <span className="ref-prompt">{img.positive || "（プロンプトなし）"}</span>
          </span>
        </button>
        {img.verdict !== "fired" && (
          <span className={`badge ${img.verdict}`} aria-hidden="true">
            {VERDICT_LABEL[img.verdict]}
          </span>
        )}
        {(img.upscaled || img.rating > 0 || wait != null) && (
          <span className="out-marks" aria-hidden="true">
            {wait != null ? (
              <span className={`out-mark${wait === "running" ? " busy" : ""}`}>{wait === "running" ? "HD…" : "HD 待ち"}</span>
            ) : (
              img.upscaled && <span className="out-mark">HD</span>
            )}
            {img.rating > 0 && <span className={`out-mark stars${img.rating >= GOD ? " god" : ""}`}>{starText(img.rating)}</span>}
          </span>
        )}
      </div>
    );
  }

  const targets = images.filter((i) => i.rating >= minRating);
  const filtered = tagFilter.length > 0 || day !== null || starFilter.length > 0;

  return (
    <>
      <PageHeader
        title={section.label}
        note={TAB_NOTE[tab]}
        actions={
          tab === "recipes" ? (
            <button type="button" className="btn primary flame-btn" onClick={() => setNewRecipe((n) => n + 1)}>
              レシピを作る
            </button>
          ) : tab === "characters" ? (
            <button type="button" className="btn primary flame-btn" onClick={() => setNewCharacter((n) => n + 1)}>
              キャラクターを作る
            </button>
          ) : (
            isListTab(tab) && (
              <button type="button" className="btn" aria-expanded={exportOpen} onClick={() => setExportOpen((v) => !v)} disabled={images.length === 0}>
                まとめて書き出す
              </button>
            )
          )
        }
      />
      <div className="out-toolbar">
        {sectionTabs.length > 1 && (
          <div className="pill-tabs" role="tablist" aria-label={`${section.label}で開くもの`}>
            {sectionTabs.map((t) => (
              <button key={t.value} type="button" role="tab" aria-selected={tab === t.value} onClick={() => selectTab(t.value)}>
                {t.label}
                {t.count && <span className="pill-count">{t.count(counts, refCount).toLocaleString()}</span>}
              </button>
            ))}
          </div>
        )}
        {isListTab(tab) && (
          <div className="out-tools">
            {counts.fired + counts.cracked + counts.bisque > 0 && (
              <span className="muted out-rate">合格率 {Math.round((counts.fired / (counts.fired + counts.cracked + counts.bisque)) * 100)}%</span>
            )}
            <div className="density" role="group" aria-label="画像の大きさ">
              {DENSITIES.map((d) => (
                <button key={d.value} type="button" aria-pressed={density === d.value} onClick={() => setDensity(d.value)}>
                  {d.label}
                </button>
              ))}
            </div>
          </div>
        )}
      </div>
      {error && (
        <p className="error" role="alert">
          {error}
        </p>
      )}
      {exported && (
        <section className="card" role="status">
          <p style={{ margin: 0 }}>
            {exported.written.length} 枚を書き出しました: <span className="code">{exported.dir}</span>
          </p>
          {exported.failed.length > 0 && (
            <ul className="error" style={{ margin: 0, paddingLeft: 20 }}>
              {exported.failed.map((f) => (
                <li key={f}>{f}</li>
              ))}
            </ul>
          )}
          <div style={{ display: "flex", gap: 8 }}>
            {exported.written[0] && (
              <button type="button" className="btn" onClick={() => revealItemInDir(exported.written[0]).catch((e) => toast(String(e), "bad"))}>
                フォルダを開く
              </button>
            )}
            <button type="button" className="btn" onClick={() => setExported(null)}>
              閉じる
            </button>
          </div>
        </section>
      )}

      {tab === "clips" ? (
        <ClipsPanel imageId={clipImage} onClearImage={() => setClipImage(null)} onOpenRokuro={onOpenRokuro} />
      ) : tab === "explore" ? (
        <ExploreReview onUse={onRegenerate} active={tab === "explore"} />
      ) : tab === "trends" ? (
        <TrendsPanel onUse={onRegenerate} onView={viewOwn} />
      ) : tab === "refs" ? (
        <RefsPanel onUse={onRegenerate} onOpenSite={onOpenSite} models={models} />
      ) : tab === "recipes" ? (
        <RecipesPanel onUse={onUseRecipe} createNonce={newRecipe} />
      ) : tab === "groups" ? (
        <GroupsPanel />
      ) : tab === "characters" ? (
        <CharactersPanel onUse={onUseCharacter} createNonce={newCharacter} />
      ) : comparing && pickedImages.length === 2 ? (
        <ComparePanel a={pickedImages[0]} b={pickedImages[1]} onClose={() => setComparing(false)} />
      ) : (
        <div className="columns refs-columns">
          <div className="col-main">
            {exportOpen && (
              <ExportPanel
                options={exportOptions}
                onChange={setExportOptions}
                count={targets.length}
                minRating={minRating}
                onMinRating={setMinRating}
                busy={exporting}
                onExport={() => void exportIds(targets.map((i) => i.id))}
                onClose={() => setExportOpen(false)}
              />
            )}
            {(items.length > 0 || filtered) && <ImageFilterBar facets={facets} tags={tagFilter} day={day} onTags={setTagFilter} onDay={setDay} stars={starFilter} onStars={setStarFilter} />}
            {items.length === 0 ? (
              !loaded ? (
                <section className="card">
                  <p className="muted" style={{ margin: 0 }}>
                    読み込んでいます…
                  </p>
                </section>
              ) : filtered ? (
                <section className="card">
                  <h2>当てはまる画像がありません</h2>
                  <p className="muted" style={{ margin: 0 }}>
                    {starFilter.length > 0 ? "タグを減らすか、日を「すべての日」にするか、★のチェックを外してください（★は、チェックした★のものだけを出します）。" : "タグを減らすか、日を「すべての日」にしてください。"}
                  </p>
                </section>
              ) : (
                <section className="card">
                  <h2>窯は空です</h2>
                  <p className="muted" style={{ margin: 0 }}>
                    焼成画面で火を入れると、焼いた画像がここに並びます。
                  </p>
                </section>
              )
            ) : (
              <>
                {many ? (
                  <div className="refs-toolbar picking" role="status">
                    <span className="refs-picked">{pickedList.length} 枚を選んでいます</span>
                    {pickedImages.length === 2 && (
                      <button type="button" className="btn small primary" onClick={() => setComparing(true)}>
                        2 枚を並べて比べる
                      </button>
                    )}
                    <button type="button" className="btn small" onClick={() => (pickedImages.length > 0 ? viewPickedImages() : viewPickedRefs())}>
                      ビュワーで見る
                    </button>
                    <button type="button" className="btn small" onClick={pickAll} disabled={picked.size === items.length}>
                      すべて選ぶ
                    </button>
                    <button type="button" className="btn small" onClick={clearPicks}>
                      選ぶのをやめる
                    </button>
                  </div>
                ) : (
                  <div className="refs-toolbar">
                    <span className="muted">
                      {items.length} 枚。ダブルクリック（Enter）で大きく見られます。Ctrl・Shift を押しながらクリックすると、複数選んでまとめて★・焼き直し・アップスケール・書き出しなどができます
                    </span>
                    <button type="button" className="btn small" onClick={() => view()}>
                      ビュワーで見る
                    </button>
                    {groups.length > 1 && (
                      <button
                        type="button"
                        className="btn small"
                        onClick={() => {
                          const close = !groups.every((g) => closedDays.has(g.day));
                          closeNewDays.current = close;
                          setClosedDays(close ? new Set(groups.map((g) => g.day)) : new Set());
                        }}
                        title="日ごとの区切りをまとめて開く・閉じる（見出しを押すと 1 日ずつ）"
                      >
                        {groups.every((g) => closedDays.has(g.day)) ? "日をすべて開く" : "日をすべて閉じる"}
                      </button>
                    )}
                  </div>
                )}
                <div className="out-groups" onKeyDown={gridKey}>
                  {groups.map((g) => {
                    const rated = g.items.filter((i) => i.kind === "image" && i.rating > 0).length;
                    const refs = g.items.filter((i) => i.kind === "ref").length;
                    const closed = closedDays.has(g.day);
                    return (
                      <section key={g.day} className={`day-group${closed ? " closed" : ""}`} aria-label={dayLabel(g.day)}>
                        <h2 className="day-head">
                          <button type="button" className="day-toggle" aria-expanded={!closed} onClick={() => toggleDay(g.day)} title={closed ? "この日の画像を出す" : "この日の画像をたたむ"}>
                            <Icon name="chevron" size={16} className="day-chevron" />
                            {dayLabel(g.day)}
                          </button>
                          <span className="day-count">{g.items.length}枚</span>
                          {tab === "all" && refs > 0 && <span className="day-count">作例 {refs}</span>}
                          {rated > 0 && <span className="day-count">★ {rated}</span>}
                        </h2>
                        {!closed && <div className={`refs-grid out-grid density-${density}`}>{g.items.map(card)}</div>}
                      </section>
                    );
                  })}
                </div>
              </>
            )}
            {hasMore && <LoadMore busy={items.length < shown} onMore={() => setShown((n) => (items.length < n ? n : n + PAGE))} label={`さらに ${PAGE} 枚読み込む（${items.length} 枚表示中）`} />}
          </div>

          <aside className="col-side refs-side" aria-label="選んだもの" ref={fitSide}>
            {many ? (
              <OutPickedSummary list={pickedList} bulk={bulk} />
            ) : current?.kind === "image" ? (
              <OutImageDetail key={current.id} img={current} ops={ops} onView={() => view(current)} />
            ) : current?.kind === "ref" ? (
              <RefDetail
                key={current.id}
                r={current}
                models={models}
                onUse={onRegenerate}
                onOpenSite={onOpenSite}
                onRemove={() => void removeRefs([current])}
                onFavorite={() => toggleFavorite([current])}
                onPost={(p) => openRefViewer({ scope: { label: `投稿 #${p} だけ`, postId: p }, startId: current.id, onChanged: reload, onClosed: reload })}
                onAuthor={(a) => openRefViewer({ scope: { label: `${a} の作例だけ`, author: a }, startId: current.id, onChanged: reload, onClosed: reload })}
                onView={() => openRef(current)}
              />
            ) : (
              <section className="card">
                <h2>焼いた画像</h2>
                <p className="muted" style={{ margin: 0 }}>
                  画像を選ぶと、★・判定・プロンプト・生成の設定と、「同じ設定で再生成」などの操作がここに出ます。ダブルクリック（Enter）で大きく見られます。
                </p>
                <p className="muted" style={{ margin: 0 }}>
                  Ctrl・Shift を押しながらクリック（Ctrl+A ですべて）で複数選ぶと、まとめて★・焼き直し（焼成の予約に入れる）・アップスケール・LLM・書き出し・判定の直しができます（2 枚なら並べて比べられます）。1〜5 のキーで★を付けられます（0 で外す）。右クリックでもいろいろな操作ができます。
                </p>
              </section>
            )}
          </aside>
        </div>
      )}

      {viewing && <OutViewer images={viewerImages} startId={viewing.startId} ops={ops} onClose={closeViewer} />}
    </>
  );
}
