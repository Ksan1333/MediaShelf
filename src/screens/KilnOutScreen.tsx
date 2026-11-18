// 窯出し画面: 焼いた画像を「焼き上がり」と「ひび割れ・素焼き」に分けて一覧する。保存した作例（Civitai の画像）も
// 「作例」のタブに並べ、「すべて」は焼き上がりと作例をいっしょに並べる。タグの絞り込みは焼いた画像と作例で同じもの。
// 表示はレシピ帳の「作例」と同じ（2026-11-18）: 日ごとに区切ったカード（画像と、モデル・プロンプトの見出し）を並べ、
// クリックで選ぶと右の欄に中身と操作が出る（一覧をスクロールしても見えたまま）。Windows のエクスプローラーと同じく、
// Ctrl＋クリックで足す・外す、Shift＋クリックで範囲、Ctrl+A ですべて。焼いた画像を 2 枚選ぶと並べて比べられ、まとめて書き出せる。
// ダブルクリック（Enter）で大きく見るビュワー（焼いた画像は OutViewer、作例は作例のビュワー）。1〜5 のキーで★。
// 誤判定は手で直せる（直した結果は破綻判定の学習データになる）。
// 後処理（アップスケール・書き出し）と、★の高い画像の傾向、焼いた画像と同じ設定の作例もここから。
import { PageHeader } from "../components/PageHeader";
import { useCallback, useEffect, useMemo, useRef, useState, type ButtonHTMLAttributes, type KeyboardEvent as ReactKeyboardEvent, type MouseEvent as ReactMouseEvent } from "react";
import { revealItemInDir } from "@tauri-apps/plugin-opener";
import { ComparePanel } from "../components/ComparePanel";
import { ImageFilterBar } from "../components/ImageFilterBar";
import { Icon } from "../components/icons";
import { OutImageDetail, OutPickedSummary, type ImageOps } from "../components/OutDetail";
import { OutViewer } from "../components/OutViewer";
import { ask, openMenu, toast, type MenuItem } from "../components/Overlay";
import { type ModelCtx } from "../components/RefInfo";
import { RefThumb } from "../components/RefMedia";
import { RefDetail } from "../components/RefsPanel";
import { openRefViewer } from "../components/RefViewer";
import { TrendsPanel } from "../components/TrendsPanel";
import { copyText } from "../components/viewerKit";
import { isVideoRef, presetFromRef } from "../lib/refs";
import {
  api,
  dayLabel,
  fileUrl,
  localDay,
  onEvent,
  shortModelName,
  VERDICT_LABEL,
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
  type RefView,
  type SaveUpdate,
  type SameRef,
  type Settings,
  type Verdict,
} from "../lib/api";
import type { SitePanel } from "./SiteScreen";

interface Props {
  baseUrl: string;
  connected: boolean;
  settings: Settings;
  onSettingsSaved: (s: Settings) => void;
  /** 「同じ設定で再生成」「シードだけ変える」「傾向の設定を使う」「この設定で焼く」が押されたとき */
  onRegenerate: (preset: FirePreset) => void;
  /** サイトの画面を開く（作例の元のページ・使われたモデル） */
  onOpenSite: (url?: string, panel?: SitePanel) => void;
  /** 作例に使われたモデルの手持ち・ダウンロード */
  models: ModelCtx;
}

type Tab = OutFilter | "trends";

/** 一度に読み込む枚数 */
const PAGE = 120;
/** アップスケールした画像を img2img で仕上げ直すときの強さ（大きい画像を強く焼き直すと、人や物が増えやすい） */
const UPSCALED_DENOISE = 0.35;

/** タブ（「すべて」は焼き上がりと作例。ひび割れ・素焼きは入れない） */
const TABS: { value: Tab; label: string; count?: (c: Counts, refs: number) => number }[] = [
  { value: "fired", label: "焼き上がり", count: (c) => c.fired },
  { value: "rejected", label: "ひび割れ・素焼き", count: (c) => c.cracked + c.bisque },
  { value: "refs", label: "作例", count: (_c, refs) => refs },
  { value: "all", label: "すべて", count: (c, refs) => c.fired + refs },
  { value: "trends", label: "傾向" },
];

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

export function KilnOutScreen({ baseUrl, connected, settings, onSettingsSaved, onRegenerate, onOpenSite, models }: Props) {
  const [tab, setTab] = useState<Tab>("fired");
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
  const [upscaling, setUpscaling] = useState<number | null>(null);
  const [reviewing, setReviewing] = useState<number | null>(null);
  const [density, setDensityState] = useState<Density>(loadDensity);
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
  const [viewing, setViewing] = useState<{ startId: number; ids: number[] | null } | null>(null);

  useEffect(() => setExportOptions(settings.export), [settings.export]);

  const [hasMore, setHasMore] = useState(false);
  const [shown, setShown] = useState(PAGE);

  // 絞り込み（タグはすべて含むもの、日はこの PC の時刻で）
  const [tagFilter, setTagFilter] = useState<string[]>([]);
  const [day, setDay] = useState<string | null>(null);
  const [facets, setFacets] = useState<ImageFacets | null>(null);
  const tagKey = tagFilter.join("\n");

  // タブや絞り込みを変えたら最初のページから
  useEffect(() => setShown(PAGE), [tab, tagKey, day]);

  const reload = useCallback(() => {
    if (tab !== "trends") {
      const query: OutQuery = { filter: tab, tags: tagKey ? tagKey.split("\n") : [], day };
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
  }, [tab, shown, tagKey, day]);

  useEffect(reload, [reload]);
  // 焼成中に新しい画像が出たら一覧を更新する
  useEffect(() => onEvent<{ last: unknown }>("run-update", (u) => u.last && reload()), [reload]);
  // 作例を保存し終えたら一覧を更新する
  useEffect(() => onEvent<SaveUpdate>("refs-save", (u) => u.state === "done" && reload()), [reload]);

  // 一覧を日ごとに区切る（新しい順のまま）
  const groups: { day: string; items: OutItem[] }[] = [];
  for (const it of items) {
    const d = localDay(atOf(it));
    const last = groups[groups.length - 1];
    if (last && last.day === d) last.items.push(it);
    else groups.push({ day: d, items: [it] });
  }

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
    clearPicks();
    setComparing(false);
  }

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
    if (!viewing?.ids) return images;
    const ids = new Set(viewing.ids);
    return images.filter((i) => ids.has(i.id));
  }, [images, viewing]);

  /** ビュワーを閉じた: 一覧で、最後に見ていた画像を選ぶ（選んだ画像だけを見ていたときは、選んだものをそのまま） */
  function closeViewer(lastId: number | null) {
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
      onClosed: () => back && setViewing({ startId: img.id, ids: back.ids }),
    });
  }

  // ---- 焼いた画像の操作（右の欄・ビュワーで同じもの） ----

  /** 一覧の画像の中身を書き換える（★・判定・アップスケール・レビュー） */
  function patchImage(id: number, fields: Partial<ImageRecord>) {
    setItems((cur) => cur.map((it) => (it.kind === "image" && it.id === id ? { ...it, ...fields } : it)));
  }

  async function changeVerdict(img: ImageRecord, verdict: Verdict) {
    try {
      await api.setImageVerdict(img.id, verdict);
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

  function reveal(img: ImageRecord) {
    revealItemInDir(img.upscaled ?? img.path).catch((e) => toast(`エクスプローラーで開けませんでした: ${String(e)}`, "bad"));
  }

  async function upscale(img: ImageRecord) {
    setUpscaling(img.id);
    try {
      const updated = await api.upscaleImage(baseUrl, img.id);
      patchImage(img.id, updated);
      toast("アップスケールしました", "good");
      reload();
    } catch (e) {
      toast(String(e), "bad");
    } finally {
      setUpscaling(null);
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
    rate: (img, n, toggle = true) => void rate(img, n, toggle),
    regenerate: (img, keepSeed, img2imgPath) => void regenerate(img, keepSeed, img2imgPath),
    changeVerdict: (img, v) => void changeVerdict(img, v),
    upscale: (img) => void upscale(img),
    upscaling,
    canUpscale: connected,
    upscaleFactor: settings.upscale_factor,
    exportIds: (ids) => void exportIds(ids),
    exporting,
    review: (img) => void review(img),
    reviewing,
    canReview: !!settings.vision_model,
    reveal,
    openSame,
  };

  // ---- 作例の操作（レシピ帳の作例と同じ） ----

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
      openMenu(e, [
        ...(ni === 2 ? [{ label: "2 枚を並べて比べる", onSelect: () => setComparing(true) }] : []),
        ...(ni > 0 ? [{ label: nr > 0 ? `選んだ焼いた画像 ${ni} 枚をビュワーで見る` : `選んだ ${ni} 枚をビュワーで見る`, onSelect: viewPickedImages }] : []),
        ...(nr > 0 ? [{ label: ni > 0 ? `選んだ作例 ${nr} 枚をビュワーで見る` : `選んだ ${nr} 枚をビュワーで見る`, onSelect: viewPickedRefs }] : []),
        ...(ni > 0 ? [{ label: `選んだ焼いた画像 ${ni} 枚を書き出す`, onSelect: () => void exportIds(pickedImages.map((i) => i.id)), disabled: exporting }] : []),
        ...(nr > 0 ? [{ label: allFav ? `選んだ作例 ${nr} 枚をお気に入りから外す（F）` : `選んだ作例 ${nr} 枚をお気に入りにする（F）`, onSelect: () => void setFavorite(pickedRefs, !allFav) }] : []),
        "separator",
        { label: "すべて選ぶ（Ctrl+A）", onSelect: pickAll, disabled: picked.size === items.length },
        { label: "選ぶのをやめる（Esc）", onSelect: clearPicks },
        ...(nr > 0 && ni === 0 ? ["separator" as const, { label: `選んだ ${nr} 枚の作例を削除（Delete）`, onSelect: () => void removeRefs(pickedRefs), danger: true }] : []),
      ]);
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
    } else if (!ctrl && !e.altKey && /^[0-5]$/.test(e.key) && current?.kind === "image") {
      e.preventDefault();
      void rate(current, Number(e.key), false);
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
    return (
      <div key={k} className="ref-cell" data-key={k}>
        <button {...cardProps(img)} title={img.positive || "プロンプトなし"}>
          <img src={fileUrl(img.path)} alt="" loading="lazy" />
          {check}
          <span className="ref-cap">
            <span className="ref-base">
              <span className="visually-hidden">
                {VERDICT_LABEL[img.verdict]}
                {img.rating > 0 ? `・★${img.rating}` : ""}
                {img.upscaled ? "・アップスケール済み" : ""}・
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
        {(img.upscaled || img.rating > 0) && (
          <span className="out-marks" aria-hidden="true">
            {img.upscaled && (
              <span className="out-mark" title="アップスケール済み">
                HD
              </span>
            )}
            {img.rating > 0 && <span className="out-mark stars">★{img.rating}</span>}
          </span>
        )}
      </div>
    );
  }

  const targets = images.filter((i) => i.rating >= minRating);
  const filtered = tagFilter.length > 0 || day !== null;

  return (
    <>
      <PageHeader
        title="窯出し"
        note="焼き上がった画像"
        actions={
          tab !== "trends" &&
          tab !== "refs" && (
            <button type="button" className="btn" aria-expanded={exportOpen} onClick={() => setExportOpen((v) => !v)} disabled={images.length === 0}>
              まとめて書き出す
            </button>
          )
        }
      />
      <div className="out-toolbar">
        <div className="pill-tabs" role="tablist" aria-label="表示する画像">
          {TABS.map((t) => (
            <button key={t.value} type="button" role="tab" aria-selected={tab === t.value} onClick={() => selectTab(t.value)}>
              {t.label}
              {t.count && <span className="pill-count">{t.count(counts, refCount).toLocaleString()}</span>}
            </button>
          ))}
        </div>
        {tab !== "trends" && (
          <div className="out-tools">
            {tab !== "refs" && counts.fired + counts.cracked + counts.bisque > 0 && (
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

      {tab === "trends" ? (
        <TrendsPanel onUse={onRegenerate} />
      ) : comparing && pickedImages.length === 2 ? (
        <ComparePanel a={pickedImages[0]} b={pickedImages[1]} onClose={() => setComparing(false)} />
      ) : (
        <div className="columns refs-columns">
          <div className="col-main">
            {exportOpen && tab !== "refs" && (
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
            {(items.length > 0 || filtered) && <ImageFilterBar facets={facets} tags={tagFilter} day={day} onTags={setTagFilter} onDay={setDay} />}
            {items.length === 0 ? (
              !loaded ? (
                <section className="card">
                  <p className="muted" style={{ margin: 0 }}>
                    読み込んでいます…
                  </p>
                </section>
              ) : filtered ? (
                <section className="card">
                  <h2>当てはまる{tab === "refs" ? "作例" : "画像"}がありません</h2>
                  <p className="muted" style={{ margin: 0 }}>
                    タグを減らすか、日を「すべての日」にしてください。
                  </p>
                </section>
              ) : tab === "refs" ? (
                <section className="card">
                  <h2>作例はまだありません</h2>
                  <p className="muted" style={{ margin: 0 }}>
                    サイトの画面で Civitai の画像・動画の「保存」を押すと、ここに並びます（投稿ごと、プロンプト・設定も保存します）。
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
                      {items.length} 枚。ダブルクリック（Enter）で大きく見られます。Ctrl・Shift を押しながらクリックすると、複数選んで{tab === "refs" ? "まとめて削除" : "比べたり書き出したり"}できます
                    </span>
                    <button type="button" className="btn small" onClick={() => view()}>
                      ビュワーで見る
                    </button>
                  </div>
                )}
                <div className="out-groups" onKeyDown={gridKey}>
                  {groups.map((g) => {
                    const rated = g.items.filter((i) => i.kind === "image" && i.rating > 0).length;
                    const refs = g.items.filter((i) => i.kind === "ref").length;
                    return (
                      <section key={g.day} className="day-group" aria-label={dayLabel(g.day)}>
                        <h2 className="day-head">
                          {dayLabel(g.day)}
                          <span className="day-count">{g.items.length}枚</span>
                          {tab === "all" && refs > 0 && <span className="day-count">作例 {refs}</span>}
                          {rated > 0 && <span className="day-count">★ {rated}</span>}
                        </h2>
                        <div className={`refs-grid out-grid density-${density}`}>{g.items.map(card)}</div>
                      </section>
                    );
                  })}
                </div>
              </>
            )}
            {hasMore && (
              <div style={{ display: "flex", justifyContent: "center" }}>
                <button type="button" className="btn" onClick={() => setShown((n) => n + PAGE)}>
                  さらに {PAGE} 枚読み込む（{items.length} 枚表示中）
                </button>
              </div>
            )}
          </div>

          <aside className="col-side refs-side" aria-label="選んだもの">
            {many ? (
              <OutPickedSummary
                list={pickedList}
                exporting={exporting}
                onCompare={() => setComparing(true)}
                onViewImages={viewPickedImages}
                onViewRefs={viewPickedRefs}
                onExport={() => void exportIds(pickedImages.map((i) => i.id))}
                onFavorite={(on) => void setFavorite(pickedRefs, on)}
                onClear={clearPicks}
              />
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
            ) : tab === "refs" ? (
              <section className="card">
                <h2>作例</h2>
                <p className="muted" style={{ margin: 0 }}>
                  作例を選ぶと、投稿者・投稿の情報と、プロンプト・生成の設定・使われたモデルがここに出ます。「焼成の画面に反映」で、同じ設定（手持ちのモデル・LoRA）で焼けます。
                </p>
                <p className="muted" style={{ margin: 0 }}>
                  ダブルクリック（Enter）で大きく見られます。Ctrl・Shift を押しながらクリック（Ctrl+A ですべて）で複数選び、Delete でまとめて削除できます。カードの右上のハート（F）でお気に入りにできます。
                </p>
              </section>
            ) : (
              <section className="card">
                <h2>焼いた画像</h2>
                <p className="muted" style={{ margin: 0 }}>
                  画像を選ぶと、★・判定・プロンプト・生成の設定と、「同じ設定で再生成」などの操作がここに出ます。ダブルクリック（Enter）で大きく見られます。
                </p>
                <p className="muted" style={{ margin: 0 }}>
                  Ctrl・Shift を押しながらクリック（Ctrl+A ですべて）で複数選ぶと、2 枚を並べて比べたり、まとめて書き出したりできます。1〜5 のキーで★を付けられます（0 で外す）。右クリックでもいろいろな操作ができます。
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
