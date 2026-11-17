// 窯出し画面: 焼いた画像を「焼き上がり」と「ひび割れ・素焼き」に分けて一覧する。保存した作例（Civitai の画像）も
// 「作例」のタブに並べ、「すべて」は焼き上がりと作例をいっしょに並べる。タグの絞り込みは焼いた画像と作例で同じもの。
// 誤判定は手で直せる（直した結果は破綻判定の学習データになる）。
// 後処理（アップスケール・書き出し）と、★の高い画像の傾向、焼いた画像と同じ設定の作例もここから。
import { PageHeader } from "../components/PageHeader";
import { useCallback, useEffect, useState, type MouseEvent as ReactMouseEvent } from "react";
import { revealItemInDir } from "@tauri-apps/plugin-opener";
import { ComparePanel } from "../components/ComparePanel";
import { ImageFilterBar } from "../components/ImageFilterBar";
import { ImageViewer } from "../components/ImageViewer";
import { Icon } from "../components/icons";
import { openMenu, toast } from "../components/Overlay";
import { RefThumb } from "../components/RefMedia";
import { openRefViewer } from "../components/RefViewer";
import { SameRefs } from "../components/SameRefs";
import { TrendsPanel } from "../components/TrendsPanel";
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

interface Props {
  baseUrl: string;
  connected: boolean;
  settings: Settings;
  onSettingsSaved: (s: Settings) => void;
  /** 「同じ設定で再生成」「シードだけ変える」「傾向の設定を使う」が押されたとき */
  onRegenerate: (preset: FirePreset) => void;
}

type Tab = OutFilter | "trends";

/** 一度に読み込む枚数 */
const PAGE = 120;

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

export function KilnOutScreen({ baseUrl, connected, settings, onSettingsSaved, onRegenerate }: Props) {
  const [tab, setTab] = useState<Tab>("fired");
  const [items, setItems] = useState<OutItem[]>([]);
  // 焼いた画像（書き出し・比べる・画像の詳細で前後に移るのは、焼いた画像だけ）と作例
  const images: ImageRecord[] = items.flatMap((i) => (i.kind === "image" ? [i] : []));
  const refItems: RefView[] = items.flatMap((i) => (i.kind === "ref" ? [i] : []));
  const [counts, setCounts] = useState<Counts>({ fired: 0, cracked: 0, bisque: 0 });
  const [refCount, setRefCount] = useState(0);
  const [selected, setSelected] = useState<ImageRecord | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [exportOpen, setExportOpen] = useState(false);
  const [exportOptions, setExportOptions] = useState<ExportOptions>(settings.export);
  const [minRating, setMinRating] = useState(0);
  const [exporting, setExporting] = useState(false);
  const [exported, setExported] = useState<ExportResult | null>(null);
  const [upscaling, setUpscaling] = useState(false);
  const [reviewing, setReviewing] = useState(false);

  async function review(img: ImageRecord) {
    setReviewing(true);
    setError(null);
    try {
      setSelected(await api.visionReview(img.id));
    } catch (e) {
      setError(String(e));
    } finally {
      setReviewing(false);
    }
  }
  const [showUpscaled, setShowUpscaled] = useState(true);
  const [density, setDensityState] = useState<Density>(loadDensity);
  function setDensity(d: Density) {
    setDensityState(d);
    try {
      localStorage.setItem(DENSITY_KEY, d);
    } catch {
      // 覚えられなくても表示は変わる
    }
  }
  // 比べる候補（最大2枚）と、比較を表示しているか
  const [picked, setPicked] = useState<ImageRecord[]>([]);
  const [comparing, setComparing] = useState(false);

  function togglePick(img: ImageRecord) {
    setPicked((cur) => (cur.some((p) => p.id === img.id) ? cur.filter((p) => p.id !== img.id) : [...cur, img].slice(-2)));
  }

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
        })
        .catch((e) => setError(String(e)));
      api.outFacets(query).then(setFacets).catch(() => setFacets(null));
    }
    api.imageCounts().then(setCounts).catch(() => {});
    api.refsCount().then(setRefCount).catch(() => {});
  }, [tab, shown, tagKey, day]);

  // 一覧を日ごとに区切る（新しい順のまま）
  const groups: { day: string; items: OutItem[] }[] = [];
  for (const it of items) {
    const d = localDay(atOf(it));
    const last = groups[groups.length - 1];
    if (last && last.day === d) last.items.push(it);
    else groups.push({ day: d, items: [it] });
  }

  useEffect(reload, [reload]);
  // 焼成中に新しい画像が出たら一覧を更新する
  useEffect(() => onEvent<{ last: unknown }>("run-update", (u) => u.last && reload()), [reload]);
  // 作例を保存し終えたら一覧を更新する
  useEffect(() => onEvent<SaveUpdate>("refs-save", (u) => u.state === "done" && reload()), [reload]);

  // ---- 作例 ----

  /** 作例をビュワーで開く（今の一覧の作例を、同じ順に並べる） */
  function openRef(r: RefView) {
    openRefViewer({ items: refItems, startId: r.id, onChanged: reload, onClosed: reload });
  }

  /** 焼いた画像と同じ設定の作例をビュワーで開く。閉じたら、その画像の詳細に戻る */
  function openSame(img: ImageRecord, list: SameRef[], index: number) {
    setSelected(null);
    openRefViewer({
      items: list,
      startId: list[index]?.id ?? null,
      onChanged: reload,
      onClosed: () => open(img),
    });
  }

  /** 作例の設定を焼成の画面に入れる。img2img なら、作例の画像をもとの画像にする */
  async function fireFromRef(r: RefView, img2img = false) {
    try {
      const out = await presetFromRef(r, { img2img });
      onRegenerate(out.preset);
    } catch (e) {
      setError(String(e));
    }
  }

  async function favoriteRef(r: RefView) {
    try {
      await api.refsSetFavorite([r.id], r.favoriteAt == null);
      reload();
    } catch (e) {
      setError(String(e));
    }
  }

  /** 作例の右クリックメニュー */
  function refMenu(e: ReactMouseEvent, r: RefView) {
    openMenu(e, [
      { label: "開く", onSelect: () => openRef(r) },
      { label: "この設定で焼く", onSelect: () => void fireFromRef(r) },
      { label: "この画像で img2img", onSelect: () => void fireFromRef(r, true), disabled: isVideoRef(r) },
      "separator",
      { label: r.favoriteAt != null ? "お気に入りから外す" : "お気に入りにする", onSelect: () => void favoriteRef(r) },
      {
        label: "プロンプトをコピー",
        disabled: !r.prompt,
        onSelect: () =>
          navigator.clipboard
            .writeText(r.prompt)
            .then(() => toast("プロンプトをコピーしました", "good"))
            .catch((err) => setError(`コピーできませんでした: ${String(err)}`)),
      },
      { label: "エクスプローラーで表示", onSelect: () => revealItemInDir(r.filePath).catch((err) => setError(`エクスプローラーで開けませんでした: ${String(err)}`)) },
    ]);
  }

  async function changeVerdict(img: ImageRecord, verdict: Verdict) {
    try {
      await api.setImageVerdict(img.id, verdict);
      setSelected((cur) => (cur && cur.id === img.id ? { ...cur, verdict } : cur));
      reload();
      toast(verdict === "fired" ? "焼き上がりに戻しました" : "ひび割れとして棄却しました", "good");
    } catch (e) {
      setError(String(e));
    }
  }

  /**
   * 画像に埋め込まれた設定を読み、焼成画面へ渡す。keepSeed が false ならシードは毎回新しくする。
   * img2img なら、この画像をもとの画像にする。そうでなければ、焼いたときと同じ（img2img で焼いた画像なら同じもとの画像、
   * txt2img なら外す）。
   */
  async function regenerate(img: ImageRecord, keepSeed: boolean, img2img = false) {
    try {
      const s = await api.imageSummary(img.id);
      onRegenerate({
        label: img2img ? "窯出しの画像（img2img）" : "窯出しの画像の設定",
        initImage: img2img ? { path: img.path } : img.initImage ? { path: img.initImage, denoise: img.initDenoise } : null,
        body: s.positive ?? img.positive,
        checkpoint: s.checkpoint,
        seed: keepSeed ? (s.seed ?? img.seed) : null,
        size: s.width && s.height ? [s.width, s.height] : [img.width, img.height],
        steps: s.steps,
        cfg: s.cfg,
        sampler: s.sampler,
        loras: s.loras ?? [],
      });
    } catch (e) {
      setError(String(e));
    }
  }

  /** ★を付ける。toggle なら、同じ★をもう一度押すと外す（キーの 1〜5 はそのまま付け、0 で外す） */
  async function rate(img: ImageRecord, rating: number, toggle = true) {
    const next = toggle && img.rating === rating ? 0 : rating;
    try {
      await api.setImageRating(img.id, next);
      setSelected((cur) => (cur && cur.id === img.id ? { ...cur, rating: next } : cur));
      reload();
    } catch (e) {
      setError(String(e));
    }
  }

  function reveal(img: ImageRecord) {
    revealItemInDir(img.upscaled ?? img.path).catch((e) => setError(`エクスプローラーで開けませんでした: ${String(e)}`));
  }

  /** 一覧の画像の右クリックメニュー */
  function tileMenu(e: ReactMouseEvent, img: ImageRecord) {
    const isPicked = picked.some((p) => p.id === img.id);
    openMenu(e, [
      { label: "開く", onSelect: () => open(img) },
      { label: isPicked ? "比べる候補から外す" : "比べる候補にする", onSelect: () => togglePick(img) },
      "separator",
      { label: "同じ設定で再生成", onSelect: () => regenerate(img, true) },
      { label: "シードだけ変える", onSelect: () => regenerate(img, false) },
      { label: "この画像で img2img", onSelect: () => regenerate(img, false, true) },
      "separator",
      { label: "書き出す", onSelect: () => exportIds([img.id]), disabled: exporting },
      {
        label: "プロンプトをコピー",
        onSelect: () =>
          navigator.clipboard
            .writeText(img.positive)
            .then(() => toast("プロンプトをコピーしました", "good"))
            .catch((err) => setError(`コピーできませんでした: ${String(err)}`)),
      },
      { label: "エクスプローラーで表示", onSelect: () => reveal(img) },
      "separator",
      img.verdict === "fired"
        ? { label: "ひび割れとして棄却する", onSelect: () => changeVerdict(img, "cracked"), danger: true }
        : { label: "焼き上がりに戻す（誤判定）", onSelect: () => changeVerdict(img, "fired") },
    ]);
  }

  async function upscale(img: ImageRecord) {
    setUpscaling(true);
    setError(null);
    try {
      const updated = await api.upscaleImage(baseUrl, img.id);
      setSelected(updated);
      setShowUpscaled(true);
      reload();
    } catch (e) {
      setError(String(e));
    } finally {
      setUpscaling(false);
    }
  }

  async function exportIds(ids: number[]) {
    setExporting(true);
    setError(null);
    setExported(null);
    try {
      // 選んだ書き出し設定は次回のために残す
      if (JSON.stringify(exportOptions) !== JSON.stringify(settings.export)) {
        const next = { ...settings, export: exportOptions };
        await api.saveSettings(next);
        onSettingsSaved(next);
      }
      setExported(await api.exportImages(ids, exportOptions));
    } catch (e) {
      setError(String(e));
    } finally {
      setExporting(false);
    }
  }

  /** 画像を大きく開く（モーダル）。前後へ移るときもこれを使う */
  function open(img: ImageRecord) {
    setSelected(img);
    setShowUpscaled(true);
    setCopied(false);
  }
  const [copied, setCopied] = useState(false);
  async function copyPrompt(text: string) {
    try {
      await navigator.clipboard.writeText(text);
      setCopied(true);
    } catch (e) {
      setError(`コピーできませんでした: ${String(e)}`);
    }
  }

  const targets = images.filter((i) => i.rating >= minRating);
  const detailPath = selected ? (showUpscaled && selected.upscaled ? selected.upscaled : selected.path) : "";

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
            <button
              key={t.value}
              type="button"
              role="tab"
              aria-selected={tab === t.value}
              onClick={() => {
                setTab(t.value);
                setSelected(null);
              }}
            >
              {t.label}
              {t.count && <span className="pill-count">{t.count(counts, refCount).toLocaleString()}</span>}
            </button>
          ))}
        </div>
        {tab !== "trends" && (
          <div className="out-tools">
            {tab !== "refs" && counts.fired + counts.cracked + counts.bisque > 0 && (
              <span className="muted out-rate">
                合格率 {Math.round((counts.fired / (counts.fired + counts.cracked + counts.bisque)) * 100)}%
              </span>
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
              <button type="button" className="btn" onClick={() => revealItemInDir(exported.written[0]).catch((e) => setError(String(e)))}>
                フォルダを開く
              </button>
            )}
            <button type="button" className="btn" onClick={() => setExported(null)}>
              閉じる
            </button>
          </div>
        </section>
      )}

      {tab !== "trends" && picked.length > 0 && !comparing && (
        <section className="card" style={{ flexDirection: "row", alignItems: "center", gap: 12, flexWrap: "wrap" }} role="status">
          <span>
            比べる画像: {picked.length} / 2 枚{picked.length < 2 && "（もう1枚選んで「比べる」を押してください）"}
          </span>
          <button type="button" className="btn primary" disabled={picked.length < 2} onClick={() => setComparing(true)}>
            並べて比べる
          </button>
          <button type="button" className="btn" onClick={() => setPicked([])}>
            選び直す
          </button>
        </section>
      )}

      {tab === "trends" ? (
        <TrendsPanel onUse={onRegenerate} />
      ) : comparing && picked.length === 2 ? (
        <ComparePanel a={picked[0]} b={picked[1]} onClose={() => setComparing(false)} />
      ) : (
        <div className="columns">
          <div className="col-main">
            {exportOpen && tab !== "refs" && (
              <ExportPanel
                options={exportOptions}
                onChange={setExportOptions}
                count={targets.length}
                minRating={minRating}
                onMinRating={setMinRating}
                busy={exporting}
                onExport={() => exportIds(targets.map((i) => i.id))}
                onClose={() => setExportOpen(false)}
              />
            )}
            {(items.length > 0 || tagFilter.length > 0 || day !== null) && (
              <ImageFilterBar facets={facets} tags={tagFilter} day={day} onTags={setTagFilter} onDay={setDay} />
            )}
            {items.length === 0 ? (
              tagFilter.length > 0 || day !== null ? (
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
              groups.map((g) => {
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
                    <div className={`tile-grid density-${density}`}>
                      {g.items.map((it) => {
                        if (it.kind === "ref") {
                          const r = it;
                          return (
                            <div key={`r-${r.id}`} className="tile ref-tile" onContextMenu={(e) => refMenu(e, r)}>
                              <button
                                type="button"
                                className="tile-open"
                                aria-label={`作例を開く${r.author ? `（${r.author}）` : ""}`}
                                title={r.prompt || "プロンプトなし"}
                                onClick={() => openRef(r)}
                              >
                                <RefThumb r={r} />
                              </button>
                              {tab === "all" && <span className="badge ref">作例</span>}
                              {r.favoriteAt != null && (
                                <span className="tile-fav" title="お気に入り">
                                  <Icon name="heartOn" size={15} />
                                </span>
                              )}
                              <div className="tile-meta" aria-hidden="true">
                                <span className="tile-info">
                                  {r.width}×{r.height}
                                  {r.author ? `・${r.author}` : ""}
                                </span>
                              </div>
                            </div>
                          );
                        }
                        const img = it;
                        const isPicked = picked.some((p) => p.id === img.id);
                        return (
                          <div key={img.id} className={`tile${isPicked ? " picked" : ""}`} onContextMenu={(e) => tileMenu(e, img)}>
                            <button
                              type="button"
                              className="tile-open"
                              aria-label={`${VERDICT_LABEL[img.verdict]}の画像を開く`}
                              aria-haspopup="dialog"
                              onClick={() => open(img)}
                            >
                              <img src={fileUrl(img.path)} alt="" loading="lazy" />
                            </button>
                            {img.verdict !== "fired" && <span className={`badge ${img.verdict}`}>{VERDICT_LABEL[img.verdict]}</span>}
                            {img.upscaled && (
                              <span className="tile-hd" title="アップスケール済み">
                                HD
                              </span>
                            )}
                            <button
                              type="button"
                              className="tile-pick"
                              aria-pressed={isPicked}
                              aria-label={isPicked ? "比べる候補から外す" : "比べる候補にする"}
                              title={isPicked ? "比べる候補から外す" : "比べる候補にする"}
                              onClick={() => togglePick(img)}
                            >
                              ✓
                            </button>
                            <div className="tile-meta" aria-hidden="true">
                              {img.rating > 0 && <span className="tile-stars">{"★".repeat(img.rating)}</span>}
                              <span className="tile-info">
                                {img.width}×{img.height}
                                {img.checkpoint ? `・${shortModelName(img.checkpoint)}` : ""}
                              </span>
                            </div>
                          </div>
                        );
                      })}
                    </div>
                  </section>
                );
              })
            )}
            {hasMore && (
              <div style={{ display: "flex", justifyContent: "center" }}>
                <button type="button" className="btn" onClick={() => setShown((n) => n + PAGE)}>
                  さらに {PAGE} 枚読み込む（{items.length} 枚表示中）
                </button>
              </div>
            )}
          </div>

          {selected && (
            <ImageViewer images={images} current={selected} src={detailPath} onSelect={open} onClose={() => setSelected(null)} onRate={(n) => rate(selected, n, false)}>
              <div style={{ display: "flex", alignItems: "center", gap: 12, flexWrap: "wrap", paddingRight: 48 }}>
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
              {selected.upscaled && (
                <div className="segmented" role="group" aria-label="表示する画像" style={{ gridTemplateColumns: "repeat(2, minmax(0, 1fr))" }}>
                  <button type="button" aria-pressed={!showUpscaled} onClick={() => setShowUpscaled(false)}>
                    元の画像
                  </button>
                  <button type="button" aria-pressed={showUpscaled} onClick={() => setShowUpscaled(true)}>
                    アップスケール後
                  </button>
                </div>
              )}
              {selected.reasons.length > 0 && (
                <ul style={{ margin: 0, paddingLeft: 20 }} className="muted">
                  {selected.reasons.map((r) => (
                    <li key={r}>{r}</li>
                  ))}
                </ul>
              )}
              {selected.review && (
                <div className="card" style={{ background: "var(--panel-2)", padding: 14, gap: 6 }}>
                  <strong style={{ fontSize: 14 }}>
                    LLM のレビュー: {"★".repeat(selected.review.score)}
                    {"☆".repeat(5 - selected.review.score)}・{selected.review.follows ? "指示どおり" : "指示と違う"}
                  </strong>
                  {selected.review.note && <span className="muted">{selected.review.note}</span>}
                  {selected.review.issues.length > 0 && (
                    <ul style={{ margin: 0, paddingLeft: 20, fontSize: 14 }}>
                      {selected.review.issues.map((i) => (
                        <li key={i}>{i}</li>
                      ))}
                    </ul>
                  )}
                  <span className="muted">
                    LLM の見立てです。見落としや思い込みがあるので、判定は画像を見てご自分で決めてください。
                  </span>
                </div>
              )}

              <div className="viewer-section">
                <div className="viewer-section-head">
                  <h3>プロンプト</h3>
                  <button type="button" className="btn" style={{ minHeight: 34, padding: "0 12px", fontSize: 13 }} onClick={() => copyPrompt(selected.positive)}>
                    {copied ? "コピーしました" : "コピー"}
                  </button>
                </div>
                <p className="code">{selected.positive}</p>
                {selected.negative && (
                  <details>
                    <summary className="muted" style={{ cursor: "pointer" }}>
                      ネガティブ
                    </summary>
                    <p className="code" style={{ marginTop: 8, color: "var(--sub)" }}>
                      {selected.negative}
                    </p>
                  </details>
                )}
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
              </div>

              <div className="viewer-section">
                <h3>生成情報</h3>
                <dl className="viewer-info">
                  <dt>モデル</dt>
                  <dd>{selected.checkpoint ?? "不明"}</dd>
                  {selected.loras.length > 0 && (
                    <>
                      <dt>LoRA</dt>
                      <dd>{selected.loras.join(", ")}</dd>
                    </>
                  )}
                  <dt>大きさ</dt>
                  <dd>
                    {selected.width} × {selected.height}
                  </dd>
                  <dt>シード</dt>
                  <dd>{selected.seed ?? "不明"}</dd>
                  <dt>ステップ・CFG</dt>
                  <dd>
                    {selected.steps ?? "—"}・{selected.cfg ?? "—"}
                  </dd>
                  <dt>サンプラー</dt>
                  <dd>{[selected.sampler, selected.scheduler].filter(Boolean).join("・") || "不明"}</dd>
                  {selected.initImage && (
                    <>
                      <dt>img2img</dt>
                      <dd title={selected.initImage}>
                        強さ {selected.initDenoise?.toFixed(2) ?? "—"}・もとの画像 {selected.initImage.split(/[\\/]/).pop()}
                      </dd>
                    </>
                  )}
                  <dt>焼いた日時</dt>
                  <dd>{new Date(selected.createdAt * 1000).toLocaleString("ja-JP")}</dd>
                </dl>
              </div>

              <SameRefs img={selected} onOpen={(list, i) => openSame(selected, list, i)} />

              <div className="viewer-section">
                <h3>操作</h3>
                <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
                  <button type="button" className="btn primary flame-btn" onClick={() => regenerate(selected, true)}>
                    同じ設定で再生成
                  </button>
                  <button type="button" className="btn" onClick={() => regenerate(selected, false)}>
                    シードだけ変える
                  </button>
                  <button type="button" className="btn" onClick={() => regenerate(selected, false, true)} title="この画像をもとの画像にして、同じプロンプト・設定で焼き直します（焼成の画面で強さを選べます）">
                    この画像で img2img
                  </button>
                </div>
                <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
                  <button type="button" className="btn" onClick={() => upscale(selected)} disabled={upscaling || !connected}>
                    {upscaling ? "アップスケール中…" : `アップスケール（×${settings.upscale_factor}）${selected.upscaled ? "をやり直す" : ""}`}
                  </button>
                  <button type="button" className="btn" onClick={() => exportIds([selected.id])} disabled={exporting}>
                    書き出す
                  </button>
                  <button type="button" className="btn" onClick={() => review(selected)} disabled={reviewing || !settings.vision_model}>
                    {reviewing ? "見てもらっています…" : selected.review ? "LLM にもう一度見てもらう" : "LLM に見てもらう"}
                  </button>
                  <button type="button" className="btn" aria-pressed={picked.some((p) => p.id === selected.id)} onClick={() => togglePick(selected)}>
                    {picked.some((p) => p.id === selected.id) ? "比べる候補から外す" : "比べる候補にする"}
                  </button>
                  <button type="button" className="btn" onClick={() => reveal(selected)}>
                    エクスプローラーで表示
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
                {error && (
                  <p className="error" role="alert">
                    {error}
                  </p>
                )}
              </div>
            </ImageViewer>
          )}
        </div>
      )}
    </>
  );
}
