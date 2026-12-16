// サイトの画面: 開けるサイト、URL から読み取ること、ページに重ねたボタンの状態。
import { parseHfRef, type DownloadUpdate, type LocalModel, type SaveUpdate, type SiteButtonState } from "./api";

export interface SiteDef {
  id: string;
  name: string;
  /** はじめに開くページ（Civitai は設定の接続先を使う） */
  home: (civitaiBase: string) => string;
  hosts: string[];
  note: string;
  /** アドレス欄に入れた言葉で探すページ（確かなものだけ。ないサイトは、ページの中の検索欄を使う） */
  search?: (civitaiBase: string, words: string) => string;
}

export const SITES: SiteDef[] = [
  {
    id: "civitai",
    name: "Civitai",
    home: (base) => `${base.replace(/\/+$/, "")}/models`,
    hosts: ["civitai.red", "civitai.com", "civitai.green"],
    search: (base, q) => `${base.replace(/\/+$/, "")}/search/models?query=${encodeURIComponent(q)}`,
    note: "モデル・LoRA の配布と作例。サムネイルの右上の「DL」でダウンロードして配置し、画像の「保存」で作例（窯出しの「作例」）に保存します。",
  },
  {
    id: "hf",
    name: "Hugging Face",
    home: () => "https://huggingface.co/models?pipeline_tag=text-to-image&sort=trending",
    hosts: ["huggingface.co"],
    search: (_, q) => `https://huggingface.co/models?search=${encodeURIComponent(q)}`,
    note: "モデルの配布。リポジトリの「Files」でモデルのファイルの横の「Kiln で配置」を押すと、この欄で種類を選んで配置できます。",
  },
  {
    id: "aipictors",
    name: "AIピクターズ",
    home: () => "https://www.aipictors.com/",
    hosts: ["aipictors.com"],
    note: "日本の AI イラストの投稿サイト。作品のページに生成の情報が載っていることがあります。",
  },
  {
    id: "chichipui",
    name: "ちちぷい",
    home: () => "https://www.chichi-pui.com/",
    hosts: ["chichi-pui.com"],
    note: "日本の AI イラストの投稿サイト。作品のページにプロンプトが載っていることがあります。",
  },
  {
    id: "pixai",
    name: "PixAI",
    home: () => "https://pixai.art/",
    hosts: ["pixai.art"],
    note: "アニメ系の AI イラストの投稿・生成サイト。",
  },
  {
    id: "tensorart",
    name: "Tensor.Art",
    home: () => "https://tensor.art/",
    hosts: ["tensor.art"],
    note: "モデルの配布と AI イラストの投稿サイト。",
  },
  {
    id: "moescape",
    name: "Moescape",
    home: () => "https://moescape.ai/",
    hosts: ["moescape.ai"],
    note: "アニメ系の AI イラストの投稿サイト。",
  },
  {
    id: "pixiv",
    name: "pixiv（AI）",
    home: () => "https://www.pixiv.net/tags/AI%E3%82%A4%E3%83%A9%E3%82%B9%E3%83%88/artworks",
    hosts: ["pixiv.net"],
    // pixiv はタグで探す（空白で区切ると、すべてのタグが付いた作品）
    search: (_, q) => `https://www.pixiv.net/tags/${encodeURIComponent(q)}/artworks`,
    note: "pixiv の「AIイラスト」タグの作品。",
  },
];

/** 成人向けの作品の見方（どのサイトも、サイトでログインして設定で表示をオンにする） */
export const ADULT_NOTE =
  "成人向けの作品を見るには、そのサイトでログインし、サイトの設定で表示をオンにしてください。ログインは Kiln が覚えるので、次からはそのまま見られます。";

const hostOf = (url: string): string => {
  try {
    return new URL(url).hostname.toLowerCase().replace(/^www\./, "");
  } catch {
    return "";
  }
};

/** URL がどのサイトか */
export function siteOfUrl(url: string): SiteDef | undefined {
  const h = hostOf(url);
  return SITES.find((s) => s.hosts.some((x) => h === x || h.endsWith(`.${x}`)));
}

export type CivitaiItem =
  | { kind: "model"; id: number; versionId: number | null }
  | { kind: "image"; id: number }
  | { kind: "post"; id: number };

/** Civitai のモデル・画像・投稿のページか */
export function civitaiItem(url: string): CivitaiItem | null {
  if (!/^civitai\.(com|red|green)$/.test(hostOf(url))) return null;
  try {
    const u = new URL(url);
    let m = u.pathname.match(/^\/models\/(\d+)/);
    if (m) return { kind: "model", id: Number(m[1]), versionId: Number(u.searchParams.get("modelVersionId")) || null };
    m = u.pathname.match(/^\/images\/(\d+)/);
    if (m) return { kind: "image", id: Number(m[1]) };
    m = u.pathname.match(/^\/posts\/(\d+)/);
    if (m) return { kind: "post", id: Number(m[1]) };
  } catch {
    // URL として読めなければ、ページの品物ではない
  }
  return null;
}

/** 同じ品物か（モデルは版まで見る） */
export const itemKey = (i: CivitaiItem): string => (i.kind === "model" ? `m:${i.id}:${i.versionId ?? ""}` : `${i.kind[0]}:${i.id}`);

// Hugging Face のリポジトリではない、最初の階層
const HF_RESERVED = new Set([
  "models",
  "datasets",
  "spaces",
  "docs",
  "blog",
  "settings",
  "login",
  "join",
  "organizations",
  "papers",
  "pricing",
  "enterprise",
  "collections",
  "tasks",
  "learn",
  "chat",
  "posts",
  "search",
  "new",
  "notifications",
  "api",
  "huggingface",
  "welcome",
  "terms-of-service",
  "privacy",
]);

/** Hugging Face のリポジトリ（とファイル）のページか */
export function hfRepoOf(url: string): { repo: string; file: string | null } | null {
  if (hostOf(url) !== "huggingface.co") return null;
  try {
    const parts = new URL(url).pathname.split("/").filter(Boolean);
    if (parts.length < 2 || HF_RESERVED.has(parts[0])) return null;
  } catch {
    return null;
  }
  return parseHfRef(url);
}

// ---- 覚えておくこと（この端末だけ） ----

const KEY = "kiln.site";

function read<T>(name: string, fallback: T): T {
  try {
    const v = localStorage.getItem(`${KEY}.${name}`);
    return v === null ? fallback : (JSON.parse(v) as T);
  } catch {
    return fallback;
  }
}

function write(name: string, value: unknown) {
  try {
    localStorage.setItem(`${KEY}.${name}`, JSON.stringify(value));
  } catch {
    // 覚えられなくても動く
  }
}

export const memory = {
  site: () => read<string>("current", "civitai"),
  setSite: (id: string) => write("current", id),
  /** サイトごとに最後に見ていたページ */
  urls: () => read<Record<string, string>>("urls", {}),
  setUrls: (urls: Record<string, string>) => write("urls", urls),
  panelWidth: () => read<number>("panel", 400),
  setPanelWidth: (w: number) => write("panel", w),
  panelOpen: () => read<boolean>("panelOpen", true),
  setPanelOpen: (v: boolean) => write("panelOpen", v),
};

// ---- ページに重ねたボタンの状態 ----

export interface StateInputs {
  /** 手持ち（ON・OFF）の Civitai のモデル */
  on: Set<number>;
  off: Set<number>;
  /** 手持ち（ON・OFF）の Hugging Face のファイル（"持ち主/名前/ファイル"） */
  hfOn: Set<string>;
  hfOff: Set<string>;
  downloads: DownloadUpdate[];
  /** 押されて、ダウンロードを頼む前のモデル */
  pendingModels: Set<number>;
  failedModels: Set<number>;
  /** 作例に保存済みの画像 */
  saved: Set<number>;
  refJobs: SaveUpdate[];
}

/** 手持ちのモデルを、Civitai のモデルの id と Hugging Face のファイルに分ける */
export function localIndex(list: LocalModel[]) {
  const on = new Set<number>();
  const off = new Set<number>();
  const hfOn = new Set<string>();
  const hfOff = new Set<string>();
  for (const m of list) {
    const s = m.sidecar;
    if (!s) continue;
    if (s.modelId > 0) (m.archived ? off : on).add(s.modelId);
    else if (s.url.includes("huggingface.co") && s.versionName) (m.archived ? hfOff : hfOn).add(`${s.modelName}/${s.versionName}`);
  }
  return { on, off, hfOn, hfOff };
}

const pct = (d: DownloadUpdate) => (d.total ? Math.round((d.received / d.total) * 100) : -1);

export function buttonStates(keys: string[], x: StateInputs): Record<string, SiteButtonState> {
  const out: Record<string, SiteButtonState> = {};
  const running = x.refJobs.filter((j) => j.state === "running");
  for (const key of keys) {
    if (key.startsWith("m:")) {
      const id = Number(key.slice(2));
      const live = x.downloads.filter((d) => d.modelId === id);
      const now = live.find((d) => d.state === "downloading") ?? live.find((d) => d.state === "waiting");
      if (now) out[key] = now.state === "downloading" ? { s: "busy", p: pct(now) } : { s: "queued" };
      else if (x.on.has(id)) out[key] = { s: "local" };
      else if (x.off.has(id)) out[key] = { s: "off" };
      else if (x.pendingModels.has(id)) out[key] = { s: "queued" };
      else if (x.failedModels.has(id) || live.some((d) => d.state === "error")) out[key] = { s: "fail" };
    } else if (key.startsWith("i:")) {
      const id = Number(key.slice(2));
      if (x.saved.has(id)) out[key] = { s: "saved" };
      else if (running.some((j) => j.imageIds.includes(id))) out[key] = { s: "busy" };
    } else if (key.startsWith("f:")) {
      const file = key.slice(2);
      const d = x.downloads.find((y) => y.key === `hf:${file}` && (y.state === "downloading" || y.state === "waiting"));
      if (d) out[key] = d.state === "downloading" ? { s: "busy", p: pct(d) } : { s: "queued" };
      else if (x.hfOn.has(file)) out[key] = { s: "local" };
      else if (x.hfOff.has(file)) out[key] = { s: "off" };
    }
  }
  return out;
}
