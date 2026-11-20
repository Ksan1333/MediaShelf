// 窯出しの「作例」: サイトの画面で保存した画像（Civitai の画像とプロンプト・設定）を見て、焼成に使う。
// 一覧は Windows のエクスプローラーと同じく、クリックで 1 枚、Ctrl＋クリックで足す・外す、Shift＋クリックで範囲、Ctrl+A ですべてを選ぶ。
// 選んだものは Delete・右クリック・ボタンでまとめて削除できる。右の欄は一覧をスクロールしても見えたまま。
// お気に入り（Kiln の中だけ）は、カードの右上のハート・F・右クリック・右の欄で付け外しし、「お気に入りだけ」で絞れる。
// 同じ投稿・同じプロンプトの作例は 1 枚の重ねたカードにまとめ、押すと下の段に中身の一覧カードを開く（2026-11-19）。
// 束のカードを押すと束ごと選び（中の全部を選ぶ）、削除・お気に入りは束の全部に効く。開いた束の中の 1 枚を選べば、その 1 枚だけ（2026-11-20）。
import { Fragment, useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent as ReactKeyboardEvent, type MouseEvent as ReactMouseEvent } from "react";
import { useFitHeight } from "../lib/useFitHeight";
import { revealItemInDir } from "@tauri-apps/plugin-opener";
import { Icon } from "./icons";
import { ask, openMenu, toast, type MenuItem } from "./Overlay";
import { RefModels, RefSource, type ModelCtx } from "./RefInfo";
import { RefThumb } from "./RefMedia";
import { openRefViewer } from "./RefViewer";
import { api, BASE_MODELS, fileUrl, type BaseModel, type FirePreset, type RefAuthor, type RefView } from "../lib/api";
import { settingRows, type ImageImport } from "../lib/civitai";
import { cachedResolve, fmtSaved as fmtDate, guessBase, isVideoRef, presetFromRef } from "../lib/refs";
import type { SitePanel } from "../screens/SiteScreen";

interface Props {
  onUse: (preset: FirePreset) => void;
  onOpenSite: (url?: string, panel?: SitePanel) => void;
  models: ModelCtx;
}

const copy = (text: string, what: string) =>
  navigator.clipboard
    .writeText(text)
    .then(() => toast(`${what}をコピーしました`, "good"))
    .catch((e) => toast(`コピーできませんでした: ${String(e)}`, "bad"));

const sameSet = (a: Set<number>, b: Set<number>) => a.size === b.size && [...a].every((x) => b.has(x));

/** まとめるときのプロンプトの見方（大文字・小文字、空白の違いは同じとみなす） */
const promptKey = (p: string) => p.trim().toLowerCase().replace(/\s+/g, " ");

export interface RefGroup {
  key: string;
  items: RefView[];
  /** すべて同じ投稿なら、その投稿 */
  postId: string | null;
}

/** 同じ投稿か同じプロンプトでつながる作例をまとめる（並びは、それぞれの最初の作例の位置） */
export function groupRefs(items: RefView[]): RefGroup[] {
  const parent = items.map((_, i) => i);
  const find = (i: number): number => (parent[i] === i ? i : (parent[i] = find(parent[i])));
  const union = (a: number, b: number) => {
    const [x, y] = [find(a), find(b)];
    if (x !== y) parent[Math.max(x, y)] = Math.min(x, y);
  };
  const seen = new Map<string, number>();
  items.forEach((r, i) => {
    const keys = [r.postId ? `post:${r.postId}` : null, r.prompt && r.prompt.trim() ? `prompt:${promptKey(r.prompt)}` : null];
    for (const k of keys) {
      if (!k) continue;
      const j = seen.get(k);
      if (j == null) seen.set(k, i);
      else union(i, j);
    }
  });
  const byRoot = new Map<number, RefView[]>();
  items.forEach((r, i) => {
    const root = find(i);
    byRoot.set(root, [...(byRoot.get(root) ?? []), r]);
  });
  return [...byRoot.entries()]
    .sort((a, b) => a[0] - b[0])
    .map(([, list]) => {
      const posts = new Set(list.map((r) => r.postId ?? ""));
      return { key: `g${list[0].id}`, items: list, postId: posts.size === 1 && list[0].postId ? list[0].postId : null };
    });
}

const GROUP_KEY = "kiln.refs.group";

export function RefsPanel({ onUse, onOpenSite, models }: Props) {
  // 右の欄の高さを、窓の中で見えている分にそろえる（下まで見えるように）
  const fitSide = useFitHeight();
  const [items, setItems] = useState<RefView[]>([]);
  const [loaded, setLoaded] = useState(false);
  const [text, setText] = useState("");
  const [sort, setSort] = useState<"new" | "old">("new");
  const [postId, setPostId] = useState<string | null>(null);
  const [author, setAuthor] = useState<string | null>(null);
  const [favOnly, setFavOnly] = useState(false);
  const [authors, setAuthors] = useState<RefAuthor[]>([]);
  // 選んでいる作例（1 枚なら右の欄に中身を出す）。Shift＋クリックの範囲の起点
  const [picked, setPicked] = useState<Set<number>>(new Set());
  const anchor = useRef<number | null>(null);
  const [error, setError] = useState<string | null>(null);
  // 同じ投稿・同じプロンプトをまとめるか（この PC の見え方だけなので、ブラウザーの保存に覚える）と、開いている束
  const [grouping, setGroupingState] = useState(() => {
    try {
      return localStorage.getItem(GROUP_KEY) !== "off";
    } catch {
      return true;
    }
  });
  const setGrouping = (on: boolean) => {
    setGroupingState(on);
    try {
      localStorage.setItem(GROUP_KEY, on ? "on" : "off");
    } catch {
      /* 覚えられなくても困らない */
    }
  };
  const [openGroup, setOpenGroup] = useState<string | null>(null);
  // 束のカードを押して束ごと選んでいる（その束の key。選んだものは束の全部）。ほかを選ぶと外す（2026-11-20）
  const [stackSel, setStackSel] = useState<string | null>(null);

  const reload = useCallback(() => {
    api
      .refsList({ text, postId, author, sort, favorite: favOnly })
      .then((list) => {
        setItems(list);
        setLoaded(true);
        setError(null);
      })
      .catch((e) => setError(String(e)));
  }, [text, postId, author, sort, favOnly]);

  const reloadAuthors = useCallback(() => {
    api
      .refsAuthors()
      .then(setAuthors)
      .catch(() => {});
  }, []);

  useEffect(() => {
    const t = setTimeout(reload, 200);
    return () => clearTimeout(t);
  }, [reload]);
  useEffect(reloadAuthors, [reloadAuthors]);

  // 一覧から消えたもの（絞り込み・削除）は、選んだものからも外す
  useEffect(() => {
    setPicked((cur) => {
      const next = new Set([...cur].filter((id) => items.some((r) => r.id === id)));
      return sameSet(cur, next) ? cur : next;
    });
  }, [items]);

  const pickedList = useMemo(() => items.filter((r) => picked.has(r.id)), [items, picked]);
  // 同じ投稿だけに絞っているときは、全部が 1 つの束になるのでまとめない
  const groups = useMemo(() => (grouping && !postId ? groupRefs(items) : items.map((r) => ({ key: `g${r.id}`, items: [r], postId: r.postId ?? null }))), [items, grouping, postId]);
  const stacks = groups.filter((g) => g.items.length > 1).length;
  const current = pickedList.length === 1 ? pickedList[0] : null;
  const many = pickedList.length > 1;
  // 束ごと選んでいる束（選んだものが、ちょうどその束の全部のときだけ）
  const selStack = useMemo(() => {
    if (!stackSel) return null;
    const g = groups.find((x) => x.key === stackSel);
    return g && g.items.length > 1 && picked.size === g.items.length && g.items.every((x) => picked.has(x.id)) ? g : null;
  }, [stackSel, groups, picked]);

  /** 作例のビュワーで見る（いまの一覧の並び・絞り込みのまま） */
  const view = (r?: RefView | null) => openRefViewer({ items, startId: (r ?? current)?.id ?? null, onChanged: () => (reload(), reloadAuthors()) });
  const viewPicked = () => openRefViewer({ items: pickedList, startId: pickedList[0]?.id ?? null, onChanged: () => (reload(), reloadAuthors()) });
  const openFolder = () => api.refsOpenFolder().catch((e) => toast(String(e instanceof Error ? e.message : e), "bad"));

  function pickOnly(id: number) {
    setPicked(new Set([id]));
    anchor.current = id;
    setStackSel(null);
  }
  /** 束ごと選ぶ（中の全部を選ぶ）。削除・お気に入り・ビュワーは束の全部に効く */
  function pickStack(g: RefGroup) {
    setPicked(new Set(g.items.map((x) => x.id)));
    anchor.current = g.items[0].id;
    setStackSel(g.key);
  }
  const pickAll = () => {
    setPicked(new Set(items.map((r) => r.id)));
    setStackSel(null);
  };
  const clearPicks = () => {
    setPicked(new Set());
    setStackSel(null);
  };

  /** クリック: 1 枚を選ぶ。Ctrl で足す・外す、Shift で起点からの範囲（Ctrl も押していれば足す） */
  function clickCard(e: ReactMouseEvent, r: RefView, index: number) {
    const ctrl = e.ctrlKey || e.metaKey;
    // 束ごと選んでいても、Ctrl・Shift なら束の全部に足す（選んだものは束の全部のまま。束ごとの扱いはやめる）
    setStackSel(null);
    if (e.shiftKey && anchor.current != null) {
      const a = items.findIndex((x) => x.id === anchor.current);
      const [lo, hi] = a < 0 ? [index, index] : [Math.min(a, index), Math.max(a, index)];
      const range = items.slice(lo, hi + 1).map((x) => x.id);
      setPicked((cur) => new Set(ctrl ? [...cur, ...range] : range));
    } else if (ctrl) {
      setPicked((cur) => {
        const next = new Set(cur);
        if (next.has(r.id)) next.delete(r.id);
        else next.add(r.id);
        return next;
      });
      anchor.current = r.id;
    } else pickOnly(r.id);
  }

  /** 束のカードのクリック: 束を開閉して束ごと選ぶ。Ctrl・Shift なら、束の全部を選んだものに足す・外す（開閉しない） */
  function clickStack(e: ReactMouseEvent, g: RefGroup, open: boolean) {
    if (e.ctrlKey || e.metaKey || e.shiftKey) {
      const all = g.items.every((x) => picked.has(x.id));
      setPicked((cur) => {
        const next = new Set(cur);
        for (const x of g.items) {
          if (all) next.delete(x.id);
          else next.add(x.id);
        }
        return next;
      });
      setStackSel(null);
      anchor.current = g.items[0].id;
      return;
    }
    setOpenGroup(open ? null : g.key);
    pickStack(g);
  }

  /** お気に入りにする（`on`）・外す。すでにそうなっているものは飛ばす */
  async function setFavorite(list: RefView[], on: boolean) {
    const ids = new Set(list.filter((r) => (r.favoriteAt != null) !== on).map((r) => r.id));
    if (ids.size === 0) return;
    try {
      await api.refsSetFavorite([...ids], on);
      const now = Math.floor(Date.now() / 1000);
      setItems((cur) => cur.map((r) => (ids.has(r.id) ? { ...r, favoriteAt: on ? now : null } : r)));
      // お気に入りだけを見ているときに外したら、一覧から消す
      if (favOnly && !on) reload();
      if (ids.size > 1) toast(on ? `${ids.size} 枚をお気に入りにしました` : `${ids.size} 枚をお気に入りから外しました`, on ? "good" : undefined);
    } catch (e) {
      toast(String(e), "bad");
    }
  }
  /** 全部お気に入りなら外し、そうでなければ全部お気に入りにする */
  const toggleFavorite = (list: RefView[]) => void setFavorite(list, !list.every((r) => r.favoriteAt != null));

  async function remove(r: RefView) {
    const ok = await ask({ title: "この作例を削除しますか？", message: "保存した画像のファイルも消します（Civitai の元のページには残っています）。", ok: "削除する", danger: true });
    if (!ok) return;
    try {
      await api.refsDelete(r.id);
      reload();
      reloadAuthors();
      toast("作例を削除しました");
    } catch (e) {
      toast(String(e), "bad");
    }
  }

  /** まとめて削除する。stack: 束ごと選んで消す（確かめる文を束の言い方にする） */
  async function removeMany(list: RefView[], stack = false) {
    if (list.length === 0) return;
    if (list.length === 1) return remove(list[0]);
    const ok = await ask({
      title: stack ? `この束の ${list.length} 枚の作例をすべて削除しますか？` : `選んだ ${list.length} 枚の作例を削除しますか？`,
      message: stack
        ? "束の中の作例をすべて消し、保存した画像のファイルも消します（Civitai の元のページには残っています）。1 枚だけを消すときは、束を開いて、その 1 枚を選んでから削除します。"
        : "保存した画像のファイルも消します（Civitai の元のページには残っています）。",
      ok: `${list.length} 枚を削除する`,
      danger: true,
    });
    if (!ok) return;
    try {
      const n = await api.refsDeleteMany(list.map((r) => r.id));
      toast(`作例を ${n} 枚削除しました`);
    } catch (e) {
      toast(String(e), "bad");
    }
    clearPicks();
    reload();
    reloadAuthors();
  }

  function cardMenu(e: ReactMouseEvent, r: RefView) {
    // 選んだものの上なら、選んだものすべてへの操作（束ごと選んでいるときに、開いた束の中の 1 枚を右クリックしたら、その 1 枚だけ）
    if (many && picked.has(r.id) && !selStack) {
      const n = pickedList.length;
      const allFav = pickedList.every((x) => x.favoriteAt != null);
      openMenu(e, [
        { label: `選んだ ${n} 枚をビュワーで見る`, onSelect: viewPicked },
        { label: allFav ? `選んだ ${n} 枚をお気に入りから外す（F）` : `選んだ ${n} 枚をお気に入りにする（F）`, onSelect: () => void setFavorite(pickedList, !allFav) },
        "separator",
        { label: "すべて選ぶ（Ctrl+A）", onSelect: pickAll, disabled: picked.size === items.length },
        { label: "選ぶのをやめる（Esc）", onSelect: clearPicks },
        "separator",
        { label: `選んだ ${n} 枚を削除（Delete）`, onSelect: () => void removeMany(pickedList), danger: true },
      ]);
      return;
    }
    // 選んでいないものなら、それだけを選ぶ（エクスプローラーと同じ）
    pickOnly(r.id);
    const items_: MenuItem[] = [
      { label: "ビュワーで見る", onSelect: () => view(r) },
      { label: r.favoriteAt != null ? "お気に入りから外す（F）" : "お気に入りにする（F）", onSelect: () => toggleFavorite([r]) },
      { label: "プロンプトをコピー", onSelect: () => copy(r.prompt, "プロンプト"), disabled: !r.prompt },
      { label: "元のページを開く（サイトの画面）", onSelect: () => onOpenSite(r.pageUrl) },
      ...(r.postId ? [{ label: "同じ投稿の作例だけを見る", onSelect: () => setPostId(r.postId) }] : []),
      ...(r.author ? [{ label: "同じ投稿者の作例だけを見る", onSelect: () => setAuthor(r.author) }] : []),
      "separator",
      { label: "すべて選ぶ（Ctrl+A）", onSelect: pickAll },
      { label: "エクスプローラーで表示", onSelect: () => revealItemInDir(r.filePath).catch((err) => toast(String(err), "bad")) },
      { label: "作例のフォルダを開く", onSelect: openFolder },
      "separator",
      { label: "削除（Delete）", onSelect: () => void remove(r), danger: true },
    ];
    openMenu(e, items_);
  }

  /** 束のカードの右クリック: 束ごと選んで、束の全部への操作（ほかも選んでいて、束の全部がその中なら、選んだものすべてへの操作） */
  function stackMenu(e: ReactMouseEvent, g: RefGroup) {
    const head = g.items[0];
    if (many && !selStack && g.items.every((x) => picked.has(x.id))) return cardMenu(e, head);
    pickStack(g);
    const n = g.items.length;
    const open = openGroup === g.key;
    const allFav = g.items.every((x) => x.favoriteAt != null);
    const menu: MenuItem[] = [
      { label: `束の ${n} 枚をビュワーで見る`, onSelect: () => openRefViewer({ items: g.items, startId: head.id, onChanged: () => (reload(), reloadAuthors()) }) },
      { label: open ? "束を閉じる" : "束を開く（下に並べる）", onSelect: () => setOpenGroup(open ? null : g.key) },
      { label: allFav ? `束の ${n} 枚をお気に入りから外す（F）` : `束の ${n} 枚をお気に入りにする（F）`, onSelect: () => void setFavorite(g.items, !allFav) },
      { label: "プロンプトをコピー", onSelect: () => copy(head.prompt, "プロンプト"), disabled: !head.prompt },
      { label: "元のページを開く（サイトの画面）", onSelect: () => onOpenSite(head.pageUrl) },
      ...(g.postId ? [{ label: "同じ投稿の作例だけを見る", onSelect: () => setPostId(g.postId) }] : []),
      ...(head.author ? [{ label: "同じ投稿者の作例だけを見る", onSelect: () => setAuthor(head.author) }] : []),
      "separator",
      { label: "すべて選ぶ（Ctrl+A）", onSelect: pickAll },
      { label: "作例のフォルダを開く", onSelect: openFolder },
      "separator",
      { label: `束の ${n} 枚をすべて削除（Delete）`, onSelect: () => void removeMany(g.items, true), danger: true },
    ];
    openMenu(e, menu);
  }

  /** 一覧のキー: Ctrl+A ですべて、Esc で選ぶのをやめる、Delete で選んだものを削除、F でお気に入り、Ctrl+Space で足す・外す */
  function gridKey(e: ReactKeyboardEvent) {
    const ctrl = e.ctrlKey || e.metaKey;
    if (!ctrl && !e.altKey && (e.key === "f" || e.key === "F") && pickedList.length > 0) {
      e.preventDefault();
      toggleFavorite(pickedList);
    } else if (ctrl && (e.key === "a" || e.key === "A")) {
      e.preventDefault();
      pickAll();
    } else if (e.key === "Escape" && picked.size > 0) {
      e.preventDefault();
      clearPicks();
    } else if (e.key === "Delete" && pickedList.length > 0) {
      e.preventDefault();
      void removeMany(pickedList, !!selStack);
    }
  }

  /** 作例 1 枚のカード（束の中・まとめないものも同じ） */
  const cell = (r: RefView) => {
    const i = items.indexOf(r);
    return (
      <div key={r.id} className="ref-cell">
        <button
          type="button"
          className={`ref-card${picked.has(r.id) ? " selected" : ""}${many && picked.has(r.id) ? " multi" : ""}`}
          onClick={(e) => clickCard(e, r, i)}
          onDoubleClick={(e) => {
            if (e.ctrlKey || e.metaKey || e.shiftKey) return;
            view(r);
          }}
          onKeyDown={(e) => {
            if (e.key === " " && (e.ctrlKey || e.metaKey)) {
              // Ctrl+Space: 足す・外す（エクスプローラーと同じ）
              e.preventDefault();
              clickCard(e as unknown as ReactMouseEvent, r, i);
              return;
            }
            if (e.key !== "Enter" || e.repeat) return;
            e.preventDefault();
            pickOnly(r.id);
            view(r);
          }}
          onContextMenu={(e) => cardMenu(e, r)}
          aria-pressed={picked.has(r.id)}
          title={r.prompt || "プロンプトなし"}
        >
          <RefThumb r={r} />
          {many && picked.has(r.id) && (
            <span className="ref-check" aria-hidden="true">
              ✓
            </span>
          )}
          <span className="ref-cap">
            <span className="ref-base">
              {r.baseModel || "—"}
              {r.author ? `・${r.author}` : ""}
            </span>
            <span className="ref-prompt">{r.prompt || "（プロンプトなし）"}</span>
          </span>
        </button>
        <button
          type="button"
          className={`ref-fav${r.favoriteAt != null ? " on" : ""}`}
          onClick={() => toggleFavorite([r])}
          aria-pressed={r.favoriteAt != null}
          aria-label={r.favoriteAt != null ? "お気に入りから外す" : "お気に入りにする"}
          title={r.favoriteAt != null ? "お気に入りから外す（F）" : "お気に入りにする（F）"}
        >
          <Icon name={r.favoriteAt != null ? "heartOn" : "heart"} size={18} />
        </button>
      </div>
    );
  };

  const authorMissing = author != null && !authors.some((a) => a.author === author);

  return (
    <div className="columns refs-columns">
      <div className="col-main">
        <div className="lib-toolbar">
          <label htmlFor="refs-q" className="visually-hidden">
            作例を検索
          </label>
          <input id="refs-q" className="input lib-search" type="search" placeholder="プロンプト・投稿者・投稿の題名・タグで検索" value={text} onChange={(e) => setText(e.target.value)} />
          <label htmlFor="refs-author" className="visually-hidden">
            投稿者で絞る
          </label>
          <select id="refs-author" className="select" value={author ?? ""} onChange={(e) => setAuthor(e.target.value || null)} title="投稿者で絞る">
            <option value="">すべての投稿者</option>
            {authorMissing && <option value={author}>{author}</option>}
            {authors.map((a) => (
              <option key={a.author} value={a.author}>
                {a.author}（{a.count}）
              </option>
            ))}
          </select>
          <button
            type="button"
            className={`btn fav-toggle${favOnly ? " on" : ""}`}
            aria-pressed={favOnly}
            onClick={() => setFavOnly(!favOnly)}
            title="お気に入りにした作例だけを表示します"
          >
            <Icon name={favOnly ? "heartOn" : "heart"} size={16} />
            お気に入りだけ
          </button>
          <label htmlFor="refs-sort" className="visually-hidden">
            並び順
          </label>
          <select id="refs-sort" className="select" value={sort} onChange={(e) => setSort(e.target.value as "new" | "old")}>
            <option value="new">保存の新しい順</option>
            <option value="old">保存の古い順</option>
          </select>
          <button type="button" className="btn" onClick={() => onOpenSite(undefined, "saved")}>
            Civitai の保存したものを取り込む
          </button>
          <button type="button" className="btn" onClick={openFolder} title="作例の画像を置いているフォルダを、エクスプローラーで開きます">
            作例のフォルダを開く
          </button>
        </div>
        {postId && (
          <div className="filter-note">
            <span>投稿 #{postId} の作例だけを表示しています</span>
            <button type="button" className="btn small" onClick={() => setPostId(null)}>
              すべてに戻す
            </button>
          </div>
        )}
        {author && (
          <div className="filter-note">
            <span>投稿者「{author}」の作例だけを表示しています</span>
            <button type="button" className="btn small" onClick={() => setAuthor(null)}>
              すべての投稿者に戻す
            </button>
          </div>
        )}
        {error && <p className="error">{error}</p>}
        {items.length === 0 ? (
          <section className="card">
            <p className="muted" style={{ margin: 0 }}>
              {!loaded
                ? "読み込んでいます…"
                : favOnly && !text && !postId && !author
                  ? "お気に入りの作例はまだありません。作例のカードの右上のハート（または右クリック・F）で、お気に入りにできます。"
                  : text || postId || author || favOnly
                    ? "条件に合う作例はありません。"
                  : "作例はまだありません。サイトの画面で Civitai の画像の右上の「保存」を押すか、アカウントの「保存したもの」を取り込むと、画像とプロンプト・設定がここに入ります。"}
            </p>
            {loaded && !text && !postId && !author && !favOnly && (
              <div>
                <button type="button" className="btn" onClick={() => onOpenSite()}>
                  サイトの画面を開く
                </button>
              </div>
            )}
          </section>
        ) : (
          <>
            {many ? (
              <div className="refs-toolbar picking" role="status">
                <span className="refs-picked">{selStack ? `束の ${pickedList.length} 枚を選んでいます` : `${pickedList.length} 枚を選んでいます`}</span>
                <button type="button" className="btn small" onClick={viewPicked}>
                  ビュワーで見る
                </button>
                <button type="button" className="btn small" onClick={pickAll} disabled={picked.size === items.length}>
                  すべて選ぶ
                </button>
                <button type="button" className="btn small" onClick={clearPicks}>
                  選ぶのをやめる
                </button>
                <button type="button" className="btn small danger-ghost" onClick={() => void removeMany(pickedList, !!selStack)}>
                  {selStack ? `束の ${pickedList.length} 枚を削除` : `選んだ ${pickedList.length} 枚を削除`}
                </button>
              </div>
            ) : (
              <div className="refs-toolbar">
                <span className="muted">
                  {items.length} 枚{stacks > 0 ? `（同じ投稿・プロンプトの ${stacks} 束にまとめています。束を押すと束ごと選んで下に開き、削除すると束の中をすべて消します。1 枚だけ消すときは、開いた中からその 1 枚を選びます）` : ""}。ダブルクリック（Enter）で大きく見られます。Ctrl・Shift を押しながらクリックすると、複数選んでまとめて削除できます
                </span>
                <button type="button" className="btn small" onClick={() => view()}>
                  ビュワーで見る
                </button>
                {!postId && (
                  <label className="check-line" title="同じ投稿か同じプロンプトの作例を、1 枚の重ねたカードにまとめます">
                    <input type="checkbox" checked={grouping} onChange={(e) => setGrouping(e.target.checked)} />
                    同じ投稿・プロンプトをまとめる
                  </label>
                )}
              </div>
            )}
            <div className="refs-grid refs-grid-grouped" onKeyDown={gridKey}>
              {groups.map((g) => {
                if (g.items.length === 1) return cell(g.items[0]);
                const open = openGroup === g.key;
                const head = g.items[0];
                const label = g.postId ? `投稿 #${g.postId}` : "同じプロンプト";
                // 束の全部を選んでいれば、束のカードを選んだ形にする（中の 1 枚だけのときは、開いた形だけ）
                const allPicked = g.items.every((x) => picked.has(x.id));
                return (
                  <Fragment key={g.key}>
                    <div className="ref-cell ref-stack-cell">
                      <button
                        type="button"
                        className={`ref-card ref-stack${open ? " open" : ""}${allPicked ? " selected" : ""}`}
                        aria-expanded={open}
                        aria-pressed={allPicked}
                        onClick={(e) => clickStack(e, g, open)}
                        onDoubleClick={(e) => {
                          if (e.ctrlKey || e.metaKey || e.shiftKey) return;
                          openRefViewer({ items: g.items, startId: head.id, onChanged: () => (reload(), reloadAuthors()) });
                        }}
                        onContextMenu={(e) => stackMenu(e, g)}
                        title={`${label}の ${g.items.length} 枚（押すと束ごと選んで下に並べます。削除すると ${g.items.length} 枚とも消します）`}
                      >
                        <RefThumb r={head} />
                        <span className="ref-stack-count">{g.items.length} 枚</span>
                        <span className="ref-cap">
                          <span className="ref-base">
                            {label}
                            {head.author ? `・${head.author}` : ""}
                          </span>
                          <span className="ref-prompt">{head.prompt || "（プロンプトなし）"}</span>
                        </span>
                      </button>
                    </div>
                    {open && (
                      <section className="ref-group-panel" aria-label={`${label}の作例`}>
                        <div className="ref-group-head">
                          <strong>
                            {label}の {g.items.length} 枚
                          </strong>
                          <button type="button" className="btn small" onClick={() => openRefViewer({ items: g.items, startId: picked.size === 1 && g.items.some((x) => picked.has(x.id)) ? [...picked][0] : head.id, onChanged: () => (reload(), reloadAuthors()) })}>
                            ビュワーで見る
                          </button>
                          <button type="button" className="btn small" onClick={() => setOpenGroup(null)}>
                            閉じる
                          </button>
                        </div>
                        <div className="refs-grid">{g.items.map(cell)}</div>
                      </section>
                    )}
                  </Fragment>
                );
              })}
            </div>
          </>
        )}
      </div>
      <aside className="col-side refs-side" aria-label="選んだ作例" ref={fitSide}>
        {many ? (
          <>
            <PickedSummary
              list={pickedList}
              stack={selStack ? (selStack.postId ? `投稿 #${selStack.postId}` : "同じプロンプト") : null}
              onView={viewPicked}
              onClear={clearPicks}
              onRemove={() => void removeMany(pickedList, !!selStack)}
              onFavorite={(on) => void setFavorite(pickedList, on)}
            />
            {/* 束ごと選んでいるときは、先頭の 1 枚の中身も出す（焼成の画面に反映など。削除・お気に入りは上の束の欄で） */}
            {selStack && (
              <RefDetail
                key={selStack.items[0].id}
                r={selStack.items[0]}
                models={models}
                onUse={onUse}
                onOpenSite={onOpenSite}
                onPost={(p) => setPostId(p)}
                onAuthor={(a) => setAuthor(a)}
                onView={viewPicked}
              />
            )}
          </>
        ) : current ? (
          <RefDetail
            key={current.id}
            r={current}
            models={models}
            onUse={onUse}
            onOpenSite={onOpenSite}
            onRemove={() => void remove(current)}
            onFavorite={() => toggleFavorite([current])}
            onPost={(p) => setPostId(p)}
            onAuthor={(a) => setAuthor(a)}
            onView={() => view(current)}
          />
        ) : (
          <section className="card">
            <h2>作例</h2>
            <p className="muted" style={{ margin: 0 }}>
              画像を選ぶと、投稿者・投稿の情報と、プロンプト・生成の設定・使われたモデルがここに出ます。「焼成の画面に反映」で、同じ設定（手持ちのモデル・LoRA）で焼けます。手持ちにないモデルは、ここからダウンロードできます。
            </p>
            <p className="muted" style={{ margin: 0 }}>
              Ctrl・Shift を押しながらクリック（Ctrl+A ですべて）で複数選び、Delete でまとめて削除できます。束（重ねたカード）を選んで削除すると、束の中をすべて消します。カードの右上のハート（F）でお気に入りにでき、「お気に入りだけ」で絞れます。右クリックでもいろいろな操作ができます。
            </p>
          </section>
        )}
      </aside>
    </div>
  );
}

/** 複数選んでいるとき: 選んだものの数と、まとめての操作 */
function PickedSummary({
  list,
  stack,
  onView,
  onClear,
  onRemove,
  onFavorite,
}: {
  list: RefView[];
  /** 束ごと選んでいるとき、その束の名前（投稿 #… か「同じプロンプト」） */
  stack?: string | null;
  onView: () => void;
  onClear: () => void;
  onRemove: () => void;
  onFavorite: (on: boolean) => void;
}) {
  const favs = list.filter((r) => r.favoriteAt != null).length;
  const posts = new Set(list.map((r) => r.postId).filter(Boolean)).size;
  const people = new Set(list.map((r) => r.author).filter(Boolean)).size;
  return (
    <section className="card picked-summary" aria-label={stack ? "選んだ束" : "選んだ作例"}>
      <h2>{stack ? `束の ${list.length} 枚を選んでいます` : `${list.length} 枚を選んでいます`}</h2>
      <span className="muted">
        {(stack ? [stack, people ? `投稿者 ${people} 人` : "", favs ? `お気に入り ${favs} 枚` : ""] : [posts ? `投稿 ${posts} 件` : "", people ? `投稿者 ${people} 人` : "", favs ? `お気に入り ${favs} 枚` : ""])
          .filter(Boolean)
          .join("・")}
      </span>
      <div className="picked-thumbs">
        {list.slice(0, 12).map((r) => (
          <RefThumb key={r.id} r={r} compact />
        ))}
      </div>
      {list.length > 12 && <span className="muted">ほか {list.length - 12} 枚</span>}
      <div className="row-actions">
        <button type="button" className="btn" onClick={onView}>
          ビュワーで見る
        </button>
        {favs < list.length && (
          <button type="button" className="btn fav-toggle" onClick={() => onFavorite(true)}>
            <Icon name="heart" size={16} />
            お気に入りにする
          </button>
        )}
        {favs > 0 && (
          <button type="button" className="btn" onClick={() => onFavorite(false)}>
            お気に入りから外す{favs < list.length ? `（${favs} 枚）` : ""}
          </button>
        )}
        <button type="button" className="btn" onClick={onClear}>
          選ぶのをやめる
        </button>
        <button type="button" className="btn danger-ghost" onClick={onRemove}>
          {stack ? `束の ${list.length} 枚を削除` : `選んだ ${list.length} 枚を削除`}
        </button>
      </div>
      <p className="muted" style={{ margin: 0 }}>
        {stack
          ? "削除（Delete）・お気に入り（F）は、束の中の作例すべてに効きます。1 枚だけにするときは、開いた束の中からその 1 枚を選びます。下に先頭の 1 枚の中身を出しています。削除すると、保存した画像のファイルも消します。"
          : "Ctrl＋クリックで足す・外す、Shift＋クリックで範囲、Ctrl+A ですべて、Esc で選ぶのをやめます。F でお気に入りの付け外し、Delete で削除します。削除すると、保存した画像のファイルも消します。"}
      </p>
    </section>
  );
}

/** 1 枚選んだ作例の中身と操作（窯出しの右の欄でも使う） */
export function RefDetail({
  r,
  models,
  onUse,
  onOpenSite,
  onRemove,
  onFavorite,
  onPost,
  onAuthor,
  onView,
}: {
  r: RefView;
  models: ModelCtx;
  onUse: (p: FirePreset) => void;
  onOpenSite: (url?: string, panel?: SitePanel) => void;
  /** なければ削除のボタンを出さない（束ごと選んでいるときは、束の欄で消す） */
  onRemove?: () => void;
  /** なければお気に入りのボタンを出さない（同じく束の欄で） */
  onFavorite?: () => void;
  onPost: (postId: string) => void;
  onAuthor: (author: string) => void;
  onView: () => void;
}) {
  const [resolving, setResolving] = useState(false);
  const [base, setBase] = useState<BaseModel>(() => cachedResolve(r.id)?.baseModel ?? guessBase(r.baseModel));
  const [keepSeed, setKeepSeed] = useState(true);
  const [useNegative, setUseNegative] = useState(true);
  const g = r.generation;
  const onResolved = useCallback((res: ImageImport) => {
    if (res.baseModel) setBase(res.baseModel);
  }, []);

  async function apply(img2img = false) {
    // 使われたモデルをまだ調べていなければ、調べてから反映する（手持ちを当てはめ、LoRA をすべて入れる）。
    // 調べられなければ（つながらないなど）、プロンプトと設定だけ。img2img なら、この作例の画像をもとの画像にする
    setResolving(!cachedResolve(r.id) && !!g);
    try {
      const out = await presetFromRef(r, { base, keepSeed, useNegative, img2img });
      onUse(out.preset);
    } finally {
      setResolving(false);
    }
  }

  return (
    <section className="card ref-detail" aria-label="作例の中身">
      <button type="button" className="ref-big-open" onClick={onView} title="ビュワーで大きく見る">
        {isVideoRef(r) ? (
          <span className="ref-media">
            {r.thumbPath ? (
              <img className="ref-big" src={fileUrl(r.thumbPath)} alt="作例の動画（押すとビュワーで再生します）" />
            ) : (
              <video className="ref-big" src={fileUrl(r.filePath)} muted playsInline preload="metadata" aria-label="作例の動画（押すとビュワーで再生します）" />
            )}
            <span className="ref-video-mark big">▶ 動画（押すと再生）</span>
          </span>
        ) : (
          <img className="ref-big" src={fileUrl(r.filePath)} alt="作例の画像（押すとビュワーで大きく見られます）" />
        )}
      </button>
      <div className="ref-detail-head">
        <div className="chips">
          {r.baseModel && <span className="chip">{r.baseModel}</span>}
          <span className="chip">
            {r.width} × {r.height}
          </span>
        </div>
        {onFavorite && (
          <button
            type="button"
            className={`btn small fav-toggle${r.favoriteAt != null ? " on" : ""}`}
            aria-pressed={r.favoriteAt != null}
            onClick={onFavorite}
            title={r.favoriteAt != null ? "お気に入りから外す（F）" : "お気に入りにする（F）"}
          >
            <Icon name={r.favoriteAt != null ? "heartOn" : "heart"} size={16} />
            {r.favoriteAt != null ? "お気に入り" : "お気に入りにする"}
          </button>
        )}
      </div>
      <span className="muted">保存: {fmtDate(r.savedAt)}</span>
      <RefSource r={r} onOpenSite={(url) => onOpenSite(url)} onAuthor={onAuthor} onPost={onPost} />
      {g && (
        <dl className="civ-settings">
          {settingRows(g).map(([k, v]) => (
            <div key={k}>
              <dt>{k}</dt>
              <dd>{v}</dd>
            </div>
          ))}
        </dl>
      )}
      <div className="field">
        <span className="label-text">プロンプト</span>
        <div className="civ-text">{r.prompt || "（なし）"}</div>
      </div>
      <div className="field">
        <span className="label-text">ネガティブ</span>
        <div className="civ-text">{r.negative || "（なし）"}</div>
      </div>

      <div className="field">
        <label htmlFor="ref-base">ベースモデル</label>
        <select id="ref-base" className="select" value={base} onChange={(e) => setBase(e.target.value as BaseModel)}>
          {BASE_MODELS.map((b) => (
            <option key={b.value} value={b.value}>
              {b.label}
            </option>
          ))}
        </select>
      </div>
      <label className="check-line">
        <input type="checkbox" checked={keepSeed} onChange={(e) => setKeepSeed(e.target.checked)} disabled={g?.seed == null} />
        同じシードで焼く（1 枚だけ）
      </label>
      <label className="check-line">
        <input type="checkbox" checked={useNegative} onChange={(e) => setUseNegative(e.target.checked)} disabled={!r.negative} />
        ネガティブも使う
      </label>

      <RefModels r={r} ctx={models} onOpenSite={(url) => onOpenSite(url)} onResolved={onResolved} />

      <div className="row-actions">
        <button type="button" className="btn primary" onClick={() => void apply()} disabled={!r.prompt || resolving}>
          {resolving ? "使われたモデルを調べています…" : "焼成の画面に反映"}
        </button>
        <button
          type="button"
          className="btn"
          onClick={() => void apply(true)}
          disabled={resolving || isVideoRef(r)}
          title={isVideoRef(r) ? "動画は img2img のもとの画像にできません" : "この作例の画像をもとの画像にして、同じプロンプト・設定で焼成の画面に入れます"}
        >
          この画像で img2img
        </button>
        <button type="button" className="btn" onClick={() => copy(r.prompt, "プロンプト")} disabled={!r.prompt}>
          プロンプトをコピー
        </button>
      </div>
      <div className="row-actions">
        <button type="button" className="btn" onClick={() => onOpenSite(r.pageUrl)}>
          元のページを開く
        </button>
        <button type="button" className="btn" onClick={onView}>
          ビュワーで見る
        </button>
        <button type="button" className="btn" onClick={() => revealItemInDir(r.filePath).catch((e) => toast(String(e), "bad"))}>
          エクスプローラーで表示
        </button>
        {onRemove && (
          <button type="button" className="btn danger-ghost" onClick={onRemove}>
            削除
          </button>
        )}
      </div>
    </section>
  );
}
