// 素材画面: 手持ちのモデル・LoRA の一覧（ON = ComfyUI の models、OFF = 退避先）、ON/OFF の切り替え・削除・照合、退避先の場所。
// モデルを探して入れるのは、サイトの画面（Civitai・Hugging Face）で行う。
import { useCallback, useEffect, useMemo, useRef, useState, type MouseEvent as ReactMouseEvent } from "react";
import { Icon } from "../components/icons";
import { useFitHeight } from "../lib/useFitHeight";
import { compareGenres, NO_GENRE } from "../lib/genre";
import { revealItemInDir } from "@tauri-apps/plugin-opener";
import { ModelThumbs } from "../components/ModelThumbs";
import { ask, openMenu, toast } from "../components/Overlay";
import { PageHeader } from "../components/PageHeader";
import { PathField } from "../components/PathField";
import { ActivityList, isLive } from "../components/site/Activity";
import { api, formatBytes, inTauri, loraTriggerWords, modelKey, previewsOf, usageKey, type DownloadUpdate, type MaterialUse, type FirePreset, type LocalModel, type MoveUpdate, type SaveUpdate, type Settings } from "../lib/api";
import type { SitePanel } from "./SiteScreen";

interface Props {
  downloads: DownloadUpdate[];
  moves: MoveUpdate[];
  refJobs: SaveUpdate[];
  settings: Settings;
  onSettingsSaved: (s: Settings) => void;
  onUse: (preset: FirePreset) => void;
  onOpenSettings: () => void;
  /** サイトの画面を開く */
  onOpenSite: (url?: string, panel?: SitePanel) => void;
  onToggle: (path: string, active: boolean) => void;
  onClearDone: () => void;
}

const KIND_LABEL: Record<string, string> = {
  Checkpoint: "モデル（Checkpoint）",
  LORA: "LoRA",
  VAE: "VAE",
  TextEncoder: "テキストエンコーダー",
  TextualInversion: "Embedding",
  Upscaler: "アップスケーラー",
  Controlnet: "ControlNet",
  DiffusionModel: "拡散モデル（動画のモデルなど）",
};

/** 種類ごとにまとめる（Checkpoint・LoRA を先に） */
function groupByKind(list: LocalModel[]): [string, LocalModel[]][] {
  const order = Object.keys(KIND_LABEL);
  const map = new Map<string, LocalModel[]>();
  for (const m of list) map.set(m.kind, [...(map.get(m.kind) ?? []), m]);
  const rank = (k: string) => (order.indexOf(k) < 0 ? order.length : order.indexOf(k));
  return [...map.entries()].sort((x, y) => rank(x[0]) - rank(y[0]));
}

/** LoRA の分け方（2026-11-20）。なし・ベースモデル（Illustrious・Anima など）・ジャンル（絵柄・キャラなど）・フォルダ */
type LoraSplit = "none" | "base" | "genre" | "folder";
const LORA_SPLIT_KEY = "kiln.materials.loraSplit";
const loraKey = (s: string) => s.trim().replace(/\\/g, "/").toLowerCase();

/**
 * 種類ごとに分け、LoRA はさらに split で分ける。見出しの鍵は「LORA」か「LORA::<分けた名前>」
 * （分けた名前の順: ベースモデルは名前の順・分からないものは最後、ジャンルは決まった順、フォルダは名前の順・フォルダなしは最初）
 */
function groupModels(list: LocalModel[], split: LoraSplit, genreOf: (m: LocalModel) => string | null): [string, string, LocalModel[]][] {
  const out: [string, string, LocalModel[]][] = [];
  for (const [kind, items] of groupByKind(list)) {
    const label = KIND_LABEL[kind] ?? kind;
    if (kind !== "LORA" || split === "none") {
      out.push([kind, label, items]);
      continue;
    }
    const sub = new Map<string, LocalModel[]>();
    for (const m of items) {
      const k =
        split === "base"
          ? m.sidecar?.baseModel || ""
          : split === "genre"
            ? genreOf(m) || ""
            : m.name.replace(/\\/g, "/").split("/").slice(0, -1).join(" / ");
      sub.set(k, [...(sub.get(k) ?? []), m]);
    }
    const keys = [...sub.keys()].sort((a, b) => {
      if (split === "genre") return compareGenres(a || null, b || null);
      if (!a || !b) return split === "folder" ? (a ? 1 : 0) - (b ? 1 : 0) : (a ? 0 : 1) - (b ? 0 : 1);
      return a.localeCompare(b, "ja");
    });
    for (const k of keys) {
      const name = k || (split === "base" ? "ベースモデル不明" : split === "genre" ? NO_GENRE : "フォルダなし");
      out.push([`LORA::${k}`, `${label}・${name}`, sub.get(k)!]);
    }
  }
  return out;
}

type Filter = "all" | "on" | "off";

const sum = (list: LocalModel[]) => list.reduce((n, m) => n + m.size, 0);

export function MaterialsScreen({ downloads, moves, refJobs, settings, onSettingsSaved, onUse, onOpenSettings, onOpenSite, onToggle, onClearDone }: Props) {
  const hasComfyDir = settings.comfy_dir.trim() !== "";
  const [list, setList] = useState<LocalModel[]>([]);
  const [loaded, setLoaded] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [identifying, setIdentifying] = useState<string | null>(null);
  const [filter, setFilter] = useState<Filter>("all");
  // 一覧カードは窓の高さに収め、中の一覧だけをスクロールする
  const fitList = useFitHeight();
  /** 閉じている種類（見出しを押して開閉する） */
  const [closedKinds, setClosedKinds] = useState<Set<string>>(() => new Set());
  const toggleKind = (k: string) =>
    setClosedKinds((prev) => {
      const next = new Set(prev);
      if (next.has(k)) next.delete(k);
      else next.add(k);
      return next;
    });
  // LoRA の分け方（この PC のブラウザーの保存に覚える）と、手で決めたジャンル
  const [loraSplit, setLoraSplitState] = useState<LoraSplit>(() => {
    try {
      const v = localStorage.getItem(LORA_SPLIT_KEY);
      if (v === "base" || v === "genre" || v === "folder") return v;
    } catch {
      /* 読めなければ分けない */
    }
    return "none";
  });
  const setLoraSplit = (v: LoraSplit) => {
    setLoraSplitState(v);
    try {
      localStorage.setItem(LORA_SPLIT_KEY, v);
    } catch {
      /* 覚えられなくても切り替えはする */
    }
  };
  const [loraGenreManual, setLoraGenreManual] = useState<Record<string, string>>({});
  useEffect(() => {
    api
      .getLoraGenres()
      .then(setLoraGenreManual)
      .catch(() => {});
  }, []);
  const genreOf = (m: LocalModel) => loraGenreManual[loraKey(m.name)] ?? m.genre ?? null;
  const [text, setText] = useState("");
  // 使った回数（焼いた画像とろくろの動画から）と並べ方
  const [usage, setUsage] = useState<Map<string, MaterialUse>>(new Map());
  const [order, setOrder] = useState<"name" | "used" | "recent">("name");
  const [archiveDraft, setArchiveDraft] = useState(settings.model_archive_dir);
  const [savingArchive, setSavingArchive] = useState(false);
  useEffect(() => setArchiveDraft(settings.model_archive_dir), [settings.model_archive_dir]);
  const hasArchive = settings.model_archive_dir.trim() !== "";

  const load = useCallback(() => {
    if (!hasComfyDir || !inTauri()) return;
    Promise.all([api.localModels(), api.archivedModels().catch(() => [] as LocalModel[])])
      .then(([on, off]) => {
        setList([...on, ...off]);
        setLoaded(true);
        setError(null);
      })
      .catch((e) => setError(String(e)));
  }, [hasComfyDir]);

  // はじめと、ダウンロード・移動が終わったとき・退避先を変えたときに読み直す
  const finished = downloads.filter((d) => d.state === "done").length + moves.filter((m) => m.state === "done" || m.state === "error").length;
  useEffect(() => load(), [load, finished, settings.model_archive_dir]);
  // 使った回数は画面を開くたびに数え直す（焼いた分がすぐ増えるように）
  useEffect(() => {
    if (!inTauri()) return;
    api
      .materialUsage()
      .then((list) => setUsage(new Map(list.map((u) => [u.key, u]))))
      .catch(() => {});
  }, [finished]);
  const useOf = (m: LocalModel) => usage.get(usageKey(m.name));

  // 前の版でダウンロード・照合したモデルは、作例の画像を 1 枚しか覚えていない。4 枚まで Civitai から取って書き足す
  // （画面を開いて最初に読んだときに 1 回。少しずつ取り、取れた分から一覧に出す）
  const filling = useRef(false);
  useEffect(() => {
    if (!loaded || filling.current) return;
    const need = list.filter((m) => m.sidecar && m.sidecar.versionId > 0 && !(m.sidecar.previews && m.sidecar.previews.length > 0)).map((m) => m.path);
    if (need.length === 0) return;
    filling.current = true;
    void (async () => {
      for (let i = 0; i < need.length; i += 6) {
        let got: Record<string, string[]>;
        try {
          got = await api.materialsFillPreviews(need.slice(i, i + 6));
        } catch {
          return;
        }
        if (Object.keys(got).length > 0) {
          setList((prev) => prev.map((m) => (m.sidecar && got[m.path] ? { ...m, sidecar: { ...m.sidecar, previews: got[m.path] } } : m)));
        }
      }
    })();
  }, [loaded, list]);

  // 移動の進み具合（場所ごとの最新）
  const moving = useMemo(() => {
    const map = new Map<string, MoveUpdate>();
    for (const m of moves) map.set(m.key, m);
    return map;
  }, [moves]);

  const on = list.filter((m) => !m.archived);
  const off = list.filter((m) => m.archived);
  // SSD と退避先の両方にあるもの（手で写したときなど）
  const both = useMemo(() => {
    const keys = new Set(on.map(modelKey));
    return new Set(off.map(modelKey).filter((k) => keys.has(k)));
  }, [list]);

  const shown = list.filter((m) => {
    if (filter === "on" && m.archived) return false;
    if (filter === "off" && !m.archived) return false;
    const q = text.trim().toLowerCase();
    if (!q) return true;
    return [m.name, m.sidecar?.modelName ?? "", m.sidecar?.baseModel ?? "", ...(m.sidecar?.trainedWords ?? [])].some((x) => x.toLowerCase().includes(q));
  });
  if (order !== "name") {
    const score = (m: LocalModel) => {
      const u = useOf(m);
      if (!u) return -1;
      return order === "used" ? u.images + u.clips : u.lastUsed;
    };
    shown.sort((a, b) => score(b) - score(a));
  }

  async function saveArchive() {
    const path = archiveDraft.trim();
    setSavingArchive(true);
    try {
      const usable = path ? await api.modelArchiveCheck(path) : "";
      const next = { ...settings, model_archive_dir: usable };
      await api.saveSettings(next);
      onSettingsSaved(next);
      toast(usable ? `退避先を「${usable}」にしました` : "退避先を外しました（OFF のモデルは、そのフォルダに残っています）", "good");
    } catch (e) {
      toast(String(e), "bad");
    } finally {
      setSavingArchive(false);
    }
  }

  async function identify(m: LocalModel) {
    setIdentifying(m.path);
    try {
      const found = await api.identifyModel(m.path);
      if (!found) toast(`「${m.name}」は Civitai で見つかりませんでした`, "warn");
      else toast(`「${found.modelName}」と分かりました`, "good");
      load();
    } catch (e) {
      toast(String(e), "bad");
    } finally {
      setIdentifying(null);
    }
  }

  function use(m: LocalModel) {
    if (m.kind === "Checkpoint") onUse({ checkpoint: m.name });
    else if (m.kind === "LORA") onUse({ addLora: { name: m.name, triggerWords: loraTriggerWords(m) } });
  }

  async function remove(m: LocalModel) {
    const file = m.name.split(/[\\/]/).pop() ?? m.name;
    const key = modelKey(m);
    const where = both.has(key) ? "SSD（ComfyUI）と退避先（HDD）の両方" : m.archived ? "退避先（HDD）" : "SSD（ComfyUI）";
    const ok = await ask({
      title: `「${file}」を削除しますか？`,
      message: `${where}からごみ箱へ移します（${formatBytes(m.size)}）。付随情報（Civitai の情報・プレビュー）も一緒に移します。もう片方にあるときも、両方とも消します。ドライブの空きは、ごみ箱を空にすると増えます。`,
      ok: "ごみ箱へ移す",
      danger: true,
    });
    if (!ok) return;
    try {
      const r = await api.modelDelete(m.path);
      toast(`「${file}」をごみ箱へ移しました（${r.copies} か所・${formatBytes(r.bytes)}）`, "good");
      load();
    } catch (e) {
      toast(String(e), "bad");
    }
  }

  function toggle(m: LocalModel) {
    if (!hasArchive) {
      toast("OFF にするには、上の「退避先」でフォルダを決めてください", "warn");
      return;
    }
    onToggle(m.path, m.archived);
  }

  /** 手持ちの素材の右クリックメニュー */
  function modelMenu(e: ReactMouseEvent, m: LocalModel) {
    const file = m.name.split(/[\\/]/).pop() ?? m.name;
    const mv = moving.get(modelKey(m));
    const busy = !!mv && isLive(mv);
    openMenu(e, [
      { label: "この素材で焼く", onSelect: () => use(m), disabled: m.archived || (m.kind !== "Checkpoint" && m.kind !== "LORA") },
      { label: m.archived ? "ON にする（ComfyUI に戻す）" : "OFF にする（退避先へ移す）", onSelect: () => toggle(m), disabled: busy || !hasArchive },
      { label: m.sidecar ? "Civitai でもう一度照合する" : "照合する", onSelect: () => identify(m), disabled: identifying !== null || busy },
      ...(m.sidecar?.url ? [{ label: "配布元のページを開く（サイトの画面）", onSelect: () => onOpenSite(m.sidecar!.url) }] : []),
      "separator",
      { label: "エクスプローラーで表示", onSelect: () => revealItemInDir(m.path).catch((err) => toast(`エクスプローラーで開けませんでした: ${String(err)}`, "bad")) },
      {
        label: "ファイル名をコピー",
        onSelect: () =>
          navigator.clipboard
            .writeText(file)
            .then(() => toast("ファイル名をコピーしました", "good"))
            .catch((err) => toast(`コピーできませんでした: ${String(err)}`, "bad")),
      },
      "separator",
      { label: "削除（SSD と退避先の両方から）", onSelect: () => remove(m), disabled: busy, danger: true },
    ]);
  }

  const activity = downloads.length + moves.length + refJobs.length > 0;

  return (
    <>
      <PageHeader title="素材" note="手持ちのモデル・LoRA（ON / OFF）" />

      {!hasComfyDir && (
        <section className="card">
          <h2>ComfyUI のインストール先が未設定です</h2>
          <p className="muted" style={{ margin: 0 }}>
            手持ちの一覧とダウンロードした素材の自動配置には、ComfyUI のフォルダ（models を含むフォルダ）の指定が必要です。
          </p>
          <div>
            <button type="button" className="btn" onClick={onOpenSettings}>
              設定を開く
            </button>
          </div>
        </section>
      )}
      {error && <p className="error">{error}</p>}

      <div className="columns">
        <div className="col-main" style={activity ? undefined : { flexBasis: "100%" }}>
          <section className="card">
            <div className="mat-head">
              <div className="mat-sum">
                <div>
                  <span className="sum-label">ON（ComfyUI・SSD）</span>
                  <strong>{on.length} 件</strong>
                  <span className="muted">{formatBytes(sum(on))}</span>
                </div>
                <div>
                  <span className="sum-label">OFF（退避先）</span>
                  <strong>{off.length} 件</strong>
                  <span className="muted">{formatBytes(sum(off))}</span>
                </div>
              </div>
              <div className="row-actions">
                <button type="button" className="btn primary" onClick={() => onOpenSite(`${(settings.civitai_base || "https://civitai.red").replace(/\/+$/, "")}/models`)}>
                  サイトでモデルを探す
                </button>
                <button type="button" className="btn" onClick={() => onOpenSite(undefined, "saved")}>
                  Civitai の保存したもの
                </button>
              </div>
            </div>
            <div className="archive-row">
              <PathField
                id="archive-dir"
                label="退避先（OFF にしたモデルを置くフォルダ。HDD など）"
                value={archiveDraft}
                onChange={setArchiveDraft}
                placeholder="例: E:\Kiln\models"
                disabled={!hasComfyDir}
              />
              <button type="button" className="btn" onClick={saveArchive} disabled={savingArchive || archiveDraft.trim() === settings.model_archive_dir.trim()}>
                {savingArchive ? "確かめています…" : "この場所にする"}
              </button>
            </div>
            <p className="muted" style={{ margin: 0 }}>
              OFF にすると、モデルを退避先へ移して ComfyUI から見えなくし、SSD を空けます。ON に戻すと ComfyUI の models の同じ場所へ戻します。削除は SSD と退避先の両方からごみ箱へ移すので、間違えても戻せます。
            </p>
          </section>

          <section className="card mat-list-card" ref={fitList}>
            <div className="mat-filter">
              <div className="segmented" role="radiogroup" aria-label="表示するもの">
                {(
                  [
                    ["all", `すべて ${list.length}`],
                    ["on", `ON ${on.length}`],
                    ["off", `OFF ${off.length}`],
                  ] as [Filter, string][]
                ).map(([v, label]) => (
                  <button key={v} type="button" role="radio" aria-checked={filter === v} onClick={() => setFilter(v)}>
                    {label}
                  </button>
                ))}
              </div>
              <label htmlFor="mat-q" className="visually-hidden">
                名前・トリガー語で絞り込む
              </label>
              <input id="mat-q" className="input" type="search" placeholder="名前・トリガー語で絞り込む" value={text} onChange={(e) => setText(e.target.value)} style={{ flex: "1 1 200px" }} />
              <label htmlFor="mat-order" className="visually-hidden">
                並べ方
              </label>
              <select id="mat-order" className="select mat-order" value={order} onChange={(e) => setOrder(e.target.value as typeof order)} title="並べ方（種類ごとの中で）">
                <option value="name">名前順</option>
                <option value="used">よく使う順</option>
                <option value="recent">最近使った順</option>
              </select>
              <label htmlFor="mat-split" className="visually-hidden">
                LoRA の分け方
              </label>
              <select id="mat-split" className="select mat-order" value={loraSplit} onChange={(e) => setLoraSplit(e.target.value as LoraSplit)} title="LoRA を分けて見出しを付ける（見出しを押すと開閉）">
                <option value="none">LoRA を分けない</option>
                <option value="base">LoRA をベースモデルで分ける</option>
                <option value="genre">LoRA をジャンルで分ける</option>
                <option value="folder">LoRA をフォルダで分ける</option>
              </select>
            </div>
            {shown.length === 0 ? (
              <p className="muted" style={{ margin: 0 }}>
                {!hasComfyDir
                  ? "ComfyUI のインストール先を設定すると表示されます。"
                  : !loaded
                    ? "読み込んでいます…"
                    : list.length === 0
                      ? "モデルが見つかりません。サイトの画面で Civitai・Hugging Face から入れられます。"
                      : "条件に合うモデルはありません。"}
              </p>
            ) : (
              <div className="model-groups">
                {groupModels(shown, loraSplit, genreOf).map(([kind, kindLabel, items]) => (
                  <section key={kind} aria-label={kind} className={closedKinds.has(kind) ? "model-group closed" : "model-group"}>
                    <h3 className="model-group-head">
                      <button type="button" className="model-group-toggle" aria-expanded={!closedKinds.has(kind)} onClick={() => toggleKind(kind)} title={closedKinds.has(kind) ? "開く" : "たたむ"}>
                        <Icon name="chevron" size={16} className="model-group-chevron" />
                        {kindLabel}
                        <span className="muted">{items.length}</span>
                      </button>
                    </h3>
                    {!closedKinds.has(kind) && (
                    <ul className="model-list">
                      {items.map((m) => {
                        const parts = m.name.split(/[\\/]/);
                        const file = parts.pop() ?? m.name;
                        const folder = parts.join(" / ");
                        const key = modelKey(m);
                        const mv = moving.get(key);
                        const busy = !!mv && isLive(mv);
                        const pct = mv && mv.total ? Math.round((mv.copied / mv.total) * 100) : 0;
                        return (
                          <li key={m.path} className={`model-row${m.archived ? " is-off" : ""}`} onContextMenu={(e) => modelMenu(e, m)}>
                            <button
                              type="button"
                              role="switch"
                              aria-checked={!m.archived}
                              aria-label={`${file}: ${m.archived ? "OFF（退避中）" : "ON（ComfyUI）"}`}
                              title={!hasArchive ? "退避先を決めると OFF にできます" : m.archived ? "ON にする（ComfyUI の models に戻す）" : "OFF にする（退避先へ移す）"}
                              className={`switch${m.archived ? "" : " on"}`}
                              disabled={busy || (!m.archived && !hasArchive)}
                              onClick={() => toggle(m)}
                            >
                              <span className="switch-knob" aria-hidden="true" />
                              <span className="switch-text">{m.archived ? "OFF" : "ON"}</span>
                            </button>
                            <div className="model-info">
                              <div className="model-name" title={m.path}>
                                {file}
                              </div>
                              <div className="model-meta">
                                {folder && <span>{folder}</span>}
                                <span>{formatBytes(m.size)}</span>
                                {m.archived && <span className="off-text">退避中・ComfyUI からは見えません</span>}
                                {both.has(key) && <span style={{ color: "var(--warn)" }}>SSD と退避先の両方にあります</span>}
                                {m.sidecar && m.sidecar.baseModel && <span className="chip">{m.sidecar.baseModel}</span>}
                                {m.sidecar && <span>出どころ: {m.sidecar.modelName}</span>}
                              </div>
                              <UsageLine u={useOf(m)} />
                              {m.sidecar && m.sidecar.trainedWords.length > 0 && <div className="model-meta">トリガー語: {m.sidecar.trainedWords.join(", ")}</div>}
                              {!(m.sidecar?.trainedWords ?? []).some((w) => w.trim()) && (m.fileTriggers?.length ?? 0) > 0 && <div className="model-meta" title="Civitai にトリガー語がないので、ファイルの学習の情報から推定しました">トリガー語（推定）: {m.fileTriggers!.join(", ")}</div>}
                              {busy && mv && (
                                <div className="move-line">
                                  <span>
                                    {mv.toArchive ? "退避先へ移しています" : "ComfyUI に戻しています"}
                                    {mv.state === "moving" && mv.total ? `… ${pct}%` : "…"}
                                  </span>
                                  <div className="act-bar" role="progressbar" aria-label={`${file}の移動`} aria-valuemin={0} aria-valuemax={100} aria-valuenow={pct}>
                                    <div style={{ width: `${pct}%`, background: "var(--accent)" }} />
                                  </div>
                                </div>
                              )}
                              {mv && mv.state === "error" && <div className="act-msg bad">{mv.message}</div>}
                            </div>
                            <ModelThumbs urls={previewsOf(m.sidecar)} name={file} />
                            <div className="model-actions">
                              {!m.sidecar && (
                                <button type="button" className="btn" onClick={() => identify(m)} disabled={identifying !== null || busy}>
                                  {identifying === m.path ? "照合中…" : "照合する"}
                                </button>
                              )}
                              {!m.archived && (m.kind === "Checkpoint" || m.kind === "LORA") && (
                                <button type="button" className="btn" onClick={() => use(m)}>
                                  この素材で焼く
                                </button>
                              )}
                              <button type="button" className="btn danger-ghost" onClick={() => remove(m)} disabled={busy} title="SSD と退避先の両方からごみ箱へ移します">
                                削除
                              </button>
                            </div>
                          </li>
                        );
                      })}
                    </ul>
                    )}
                  </section>
                ))}
              </div>
            )}
            <p className="muted" style={{ margin: 0 }}>
              右クリックで、エクスプローラーで表示・ファイル名のコピー・配布元のページを開けます。「照合する」はファイルのハッシュを計算して Civitai で探します（大きなファイルは数十秒かかります）。
            </p>
          </section>
        </div>

        {activity && (
          <aside className="col-side">
            <section className="card" aria-label="進み具合">
              <h2>進み具合</h2>
              <ActivityList downloads={downloads} refJobs={refJobs} moves={moves} onClearDone={onClearDone} />
              <p className="muted" style={{ margin: 0 }}>
                ダウンロードは同時に2件まで。SHA256 を照合してから配置し、配置後は ComfyUI のモデル一覧に自動で出ます。
              </p>
            </section>
          </aside>
        )}
      </div>
    </>
  );
}

/** 素材を使った回数の 1 行（焼いた枚数・そのうち焼き上がり・ろくろの動画・最後に使った日） */
function UsageLine({ u }: { u: MaterialUse | undefined }) {
  if (!u || u.images + u.clips === 0) {
    return <div className="model-meta usage-line none">まだ使っていません</div>;
  }
  const d = new Date(u.lastUsed * 1000);
  const day = `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;
  return (
    <div className="model-meta usage-line" title="焼いた画像（生成に失敗したものは除く）とろくろの動画から数えています">
      {u.images > 0 && (
        <span className="usage-count">
          焼いた <strong>{u.images.toLocaleString()}</strong> 枚
          {u.fired > 0 && <span className="muted">（焼き上がり {u.fired.toLocaleString()}）</span>}
        </span>
      )}
      {u.clips > 0 && (
        <span className="usage-count">
          動画 <strong>{u.clips.toLocaleString()}</strong> 本
        </span>
      )}
      <span className="muted">最後に使った日 {day}</span>
    </div>
  );
}
