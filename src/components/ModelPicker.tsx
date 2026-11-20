// モデル・LoRA を、Civitai の作例（参考の画像）を見ながら選ぶ一覧。
// 欄を押すと下（入らなければ上）に一覧が開き、行ごとに作例を 4 枚まで並べる。
// 名前で絞り込め、↑↓・Enter・Esc で選べる。一覧は body の直下に出す（カードの端で切れないように）。
// LoRA にジャンル（絵柄・キャラなど）があれば、ジャンルごとに見出しを付けて並べ、上の札でジャンルだけに絞り込める。
// 選べない候補（blocked。見本の「組」で、ほかの組に入っている LoRA など）は、理由を添えて灰色で出し、押しても足さない。
import { useEffect, useLayoutEffect, useMemo, useRef, useState, type CSSProperties } from "react";
import { createPortal } from "react-dom";
import { civitaiThumb } from "../lib/api";
import type { LoraFit } from "../lib/family";
import { compareGenres, genreLabel } from "../lib/genre";

export interface PickerOption {
  value: string;
  /** 一覧に出す名前（なければ value） */
  label?: string;
  /** 作例の画像の URL（Civitai。4 枚まで使う） */
  previews: string[];
  /** ベースモデルなど、名前の横の小さな印 */
  note?: string | null;
  /** 名前の下に小さく出し、絞り込みにも使う語（Civitai のモデル名など。作品名で、その作品の LoRA が見つかる） */
  keywords?: string | null;
  /**
   * モデルに合うか（LoRA の一覧）。good → unknown → weak の順に並べ、bad は「合わないものも表示」を押すまで隠す。
   * どれにもなければ分けない
   */
  fit?: LoraFit | null;
  /** LoRA のジャンル（絵柄・キャラなど。分からなければ null）。どれかにあれば、ジャンルごとに分けて並べる */
  genre?: string | null;
  /** 選べない理由（「『キャラ』に入っています」など）。あれば灰色にして押せなくし、「まとめて足す」にも入れない。同じジャンルの中では後ろに並べる */
  blocked?: string | null;
}

const FIT_ORDER: Record<LoraFit, number> = { good: 0, unknown: 1, weak: 2, bad: 3 };
const FIT_HEAD: Record<LoraFit, string> = {
  good: "このモデルに合うもの",
  unknown: "ベースモデルが分からないもの",
  weak: "同じ SDXL 系の別の種類（効きが弱いことがあります）",
  bad: "このモデルには合わないもの（読み込まれず効きません）",
};
const FIT_MARK: Partial<Record<LoraFit, string>> = { unknown: "ベースモデル不明", weak: "効きが弱いことがあります", bad: "効きません" };

function placeList(el: HTMLElement): CSSProperties {
  const r = el.getBoundingClientRect();
  const vw = window.innerWidth;
  const vh = window.innerHeight;
  const margin = 8;
  const width = Math.min(Math.max(r.width, 420), vw - margin * 2);
  const left = Math.max(margin, Math.min(r.left, vw - width - margin));
  const below = vh - r.bottom - margin - 4;
  const above = r.top - margin - 4;
  const down = below >= 260 || below >= above;
  const maxHeight = Math.max(160, Math.min(560, down ? below : above));
  return down ? { left, width, top: r.bottom + 4, maxHeight } : { left, width, bottom: vh - r.top + 4, maxHeight };
}

/** 作例の小さな並び。読めなかった画像は出さない */
function Thumbs({ urls, size }: { urls: string[]; size: "row" | "chip" }) {
  const [broken, setBroken] = useState<ReadonlySet<string>>(new Set());
  const shown = urls.filter((u) => !broken.has(u)).slice(0, size === "chip" ? 1 : 4);
  if (shown.length === 0) return size === "row" ? <span className="mp-nothumb">作例なし</span> : null;
  return (
    <span className={`mp-thumbs ${size}`} aria-hidden="true">
      {shown.map((u) => (
        <img key={u} src={civitaiThumb(u, 160)} alt="" loading="lazy" decoding="async" draggable={false} onError={() => setBroken((b) => new Set(b).add(u))} />
      ))}
    </span>
  );
}

export function ModelPicker({
  id,
  value,
  options,
  onPick,
  onPickMany,
  placeholder,
  ariaLabel,
  disabled = false,
  onRowMenu,
  keepOpen = false,
}: {
  id?: string;
  /** 選んでいるもの（足すだけの欄なら空） */
  value: string;
  options: PickerOption[];
  onPick: (value: string) => void;
  /** あれば、絞り込んだときに「見つかった n 個をまとめて足す」を出す（足すだけの欄） */
  onPickMany?: (values: string[]) => void;
  /** 何も選んでいないときの文 */
  placeholder: string;
  ariaLabel?: string;
  disabled?: boolean;
  /** 行の右クリック（ジャンルを変えるメニューなど）。メニューやダイアログを使う間も一覧は閉じない */
  onRowMenu?: (value: string, e: React.MouseEvent) => void;
  /**
   * 選んでも一覧を閉じない（足すだけの欄。続けて何個でも選べる。選んだものは呼ぶ側が options から外すので、一覧から消える）。
   * 閉じるのは Esc・「閉じる」・一覧の外を押したとき
   */
  keepOpen?: boolean;
}) {
  const [open, setOpen] = useState(false);
  const [q, setQ] = useState("");
  // ジャンルの絞り込み（undefined はすべて、null はジャンルなし）
  const [genre, setGenre] = useState<string | null | undefined>(undefined);
  const [hi, setHi] = useState(0);
  const [spot, setSpot] = useState<CSSProperties | null>(null);
  // 合わないもの（fit が bad）も出すか
  const [showBad, setShowBad] = useState(false);
  const btn = useRef<HTMLButtonElement>(null);
  const pop = useRef<HTMLDivElement>(null);
  const listRef = useRef<HTMLUListElement>(null);

  const current = options.find((o) => o.value === value) ?? null;
  const grouped = options.some((o) => o.fit);
  const genred = options.some((o) => o.genre);
  const { shown, hiddenBad, genres } = useMemo(() => {
    const words = q.trim().toLowerCase().split(/\s+/).filter(Boolean);
    const hit = options.filter((o) => {
      const t = `${o.label ?? o.value} ${o.value} ${o.note ?? ""} ${o.keywords ?? ""} ${o.genre ?? ""}`.toLowerCase();
      return words.every((w) => t.includes(w));
    });
    // 合うものから順に、同じ組の中はジャンルの順に（同じジャンルの中は選べるものを先に、あとは今までの順）
    const sorted = hit
      .map((o, i) => ({ o, i }))
      .sort(
        (a, b) =>
          (grouped ? FIT_ORDER[a.o.fit ?? "unknown"] - FIT_ORDER[b.o.fit ?? "unknown"] : 0) ||
          (genred ? compareGenres(a.o.genre, b.o.genre) : 0) ||
          Number(!!a.o.blocked) - Number(!!b.o.blocked) ||
          a.i - b.i,
      )
      .map((x) => x.o);
    const bad = grouped ? sorted.filter((o) => o.fit === "bad").length : 0;
    const visible = grouped && !showBad ? sorted.filter((o) => o.fit !== "bad") : sorted;
    // ジャンルの札（見えているものの数）
    const count = new Map<string | null, number>();
    for (const o of visible) count.set(o.genre ?? null, (count.get(o.genre ?? null) ?? 0) + 1);
    const genres = genred ? [...count.entries()].sort((a, b) => compareGenres(a[0], b[0])) : [];
    const inGenre = genre === undefined ? visible : visible.filter((o) => (o.genre ?? null) === genre);
    return { shown: inGenre, hiddenBad: showBad ? 0 : bad, genres };
  }, [options, q, grouped, genred, showBad, genre]);
  // 一覧に出ているうちの、選べるもの（「まとめて足す」に使う）
  const free = useMemo(() => shown.filter((o) => !o.blocked), [shown]);

  const close = (focus = true) => {
    setOpen(false);
    setQ("");
    setGenre(undefined);
    setShowBad(false);
    if (focus) btn.current?.focus();
  };
  const search = useRef<HTMLInputElement>(null);
  const choose = (v: string) => {
    // 選べない候補は足さない（Enter・クリックとも）
    if (options.find((o) => o.value === v)?.blocked) return;
    onPick(v);
    if (!keepOpen) return close();
    // 続けて選べるよう、絞り込みはそのままにして、絞り込みの欄に戻る
    search.current?.focus();
  };
  // 選んだものが一覧から消えたら、選んでいる行を一覧の中に収める
  useEffect(() => setHi((h) => Math.max(0, Math.min(h, shown.length - 1))), [shown.length]);

  useLayoutEffect(() => {
    if (!open || !btn.current) return;
    setSpot(placeList(btn.current));
    const i = Math.max(0, options.findIndex((o) => o.value === value));
    setHi(i);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open]);
  useEffect(() => setHi(0), [q, genre]);
  // 開いたまま選ぶと、呼ぶ側の欄が伸びて（足した行のぶん）ボタンが動くので、一覧の位置を置き直す
  useLayoutEffect(() => {
    if (open && btn.current) setSpot(placeList(btn.current));
  }, [open, options.length]);
  useEffect(() => {
    if (!open) return;
    const again = () => btn.current && setSpot(placeList(btn.current));
    const away = (e: PointerEvent) => {
      const t = e.target as Node;
      // 行の右クリックで出したメニューと、そこから開いたダイアログ（新しいジャンルの名前など）を使う間は閉じない
      const el = t instanceof Element ? t : t.parentElement;
      if (el?.closest(".ctx-menu, dialog.ask")) return;
      if (!pop.current?.contains(t) && !btn.current?.contains(t)) close(false);
    };
    const onScroll = (e: Event) => {
      if (pop.current?.contains(e.target as Node)) return;
      again();
    };
    window.addEventListener("resize", again);
    window.addEventListener("scroll", onScroll, true);
    document.addEventListener("pointerdown", away, true);
    return () => {
      window.removeEventListener("resize", again);
      window.removeEventListener("scroll", onScroll, true);
      document.removeEventListener("pointerdown", away, true);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open]);
  // 選んでいる行を見える所に
  useEffect(() => {
    if (!open) return;
    listRef.current?.querySelector<HTMLElement>(`[data-i="${hi}"]`)?.scrollIntoView({ block: "nearest" });
  }, [hi, open]);

  const onKey = (e: React.KeyboardEvent) => {
    if (e.nativeEvent.isComposing) return;
    if (e.key === "ArrowDown") {
      e.preventDefault();
      setHi((h) => Math.min(shown.length - 1, h + 1));
    } else if (e.key === "ArrowUp") {
      e.preventDefault();
      setHi((h) => Math.max(0, h - 1));
    } else if (e.key === "Enter") {
      e.preventDefault();
      const o = shown[hi];
      if (o) choose(o.value);
    } else if (e.key === "Escape") {
      e.preventDefault();
      e.stopPropagation();
      close();
    }
  };

  return (
    <>
      <button
        ref={btn}
        id={id}
        type="button"
        className={`select mp-trigger${open ? " open" : ""}`}
        aria-haspopup="listbox"
        aria-expanded={open}
        aria-label={ariaLabel}
        disabled={disabled}
        onClick={() => (open ? close() : setOpen(true))}
        onKeyDown={(e) => {
          if (!open && (e.key === "ArrowDown" || e.key === "ArrowUp")) {
            e.preventDefault();
            setOpen(true);
          }
        }}
      >
        {current && <Thumbs urls={current.previews} size="chip" />}
        <span className={`mp-trigger-text${current ? "" : " placeholder"}`} title={current ? current.value : undefined}>
          {current ? (current.label ?? current.value) : value || placeholder}
        </span>
      </button>
      {open &&
        spot &&
        createPortal(
          <div ref={pop} className="mp-pop" style={spot} onKeyDown={onKey}>
            <input
              ref={search}
              className="input mp-search"
              autoFocus
              placeholder={`名前で絞り込む（${options.length} 件）`}
              aria-label="名前で絞り込む"
              value={q}
              onChange={(e) => setQ(e.target.value)}
            />
            {genres.length > 1 && (
              <div className="mp-genres" role="group" aria-label="ジャンルで絞り込む">
                <button type="button" className="mp-genre" aria-pressed={genre === undefined} onClick={() => setGenre(undefined)}>
                  すべて
                </button>
                {genres.map(([g, n]) => (
                  <button key={g ?? ""} type="button" className="mp-genre" aria-pressed={genre === g} onClick={() => setGenre(genre === g ? undefined : g)}>
                    {genreLabel(g)} <span className="mp-genre-n">{n}</span>
                  </button>
                ))}
              </div>
            )}
            {onPickMany && (q.trim() || genre !== undefined) && free.length > 1 && (
              <button
                type="button"
                className="btn small mp-many"
                title={`絞り込んで一覧に出ているものを、すべて足します（隠している合わないもの${free.length < shown.length ? "と、灰色の選べないもの" : ""}は足しません）`}
                onClick={() => {
                  onPickMany(free.map((o) => o.value));
                  close();
                }}
              >
                {q.trim() ? `見つかった ${free.length} 個をまとめて足す` : `「${genreLabel(genre)}」の ${free.length} 個をまとめて足す`}
              </button>
            )}
            <ul ref={listRef} className="mp-list" role="listbox" aria-label={ariaLabel ?? placeholder}>
              {shown.length === 0 && <li className="mp-empty muted">見つかりません</li>}
              {shown.map((o, i) => [
                <FitHead key={`h-${o.value}`} grouped={grouped} fit={o.fit} prev={i > 0 ? shown[i - 1].fit : undefined} />,
                // ジャンルの見出し（ジャンルで絞り込んでいないとき、ジャンルか合う・合わないの組が変わる所に）
                genred && genre === undefined && (i === 0 || (shown[i - 1].genre ?? null) !== (o.genre ?? null) || (grouped && (shown[i - 1].fit ?? "unknown") !== (o.fit ?? "unknown"))) ? (
                  <li key={`g-${o.value}`} className="mp-genre-head" role="presentation">
                    {genreLabel(o.genre)}
                  </li>
                ) : null,
                <li
                  key={o.value}
                  data-i={i}
                  role="option"
                  aria-selected={o.value === value}
                  aria-disabled={o.blocked ? true : undefined}
                  className={`mp-row${i === hi ? " hi" : ""}${o.value === value ? " on" : ""}${o.fit === "bad" ? " bad" : ""}${o.blocked ? " blocked" : ""}`}
                  onPointerMove={() => setHi(i)}
                  onClick={() => choose(o.value)}
                  onContextMenu={
                    onRowMenu
                      ? (e) => {
                          e.preventDefault();
                          setHi(i);
                          onRowMenu(o.value, e);
                        }
                      : undefined
                  }
                  title={o.blocked ? `${o.value}（${o.blocked}。選べません）` : o.genre ? `${o.value}（ジャンル: ${o.genre}）` : o.value}
                >
                  <span className="mp-row-text">
                    <span className="mp-name">{o.label ?? o.value}</span>
                    {o.keywords && <span className="mp-sub">{o.keywords}</span>}
                    {(o.note || (o.fit && FIT_MARK[o.fit]) || o.blocked) && (
                      <span className="mp-note">
                        {o.note}
                        {o.fit && FIT_MARK[o.fit] && <span className={`mp-fit ${o.fit}`}>{FIT_MARK[o.fit]}</span>}
                        {o.blocked && <span className="mp-blocked">{o.blocked}</span>}
                      </span>
                    )}
                  </span>
                  <Thumbs urls={o.previews} size="row" />
                </li>,
              ])}
            </ul>
            {grouped && (hiddenBad > 0 || showBad) && (
              <button type="button" className="btn small mp-showbad" onClick={() => setShowBad((v) => !v)}>
                {showBad ? "合わないものを隠す" : `合わないものも表示（${hiddenBad} 件）`}
              </button>
            )}
            {keepOpen && (
              <div className="mp-foot">
                <span className="muted">続けて選べます（足したものは一覧から消えます）</span>
                <button type="button" className="btn small" onClick={() => close()}>
                  閉じる
                </button>
              </div>
            )}
          </div>,
          document.body,
        )}
    </>
  );
}

/** 組（合う・分からない・弱い・合わない）の見出し。組が変わる所にだけ出す */
function FitHead({ grouped, fit, prev }: { grouped: boolean; fit: LoraFit | null | undefined; prev: LoraFit | null | undefined | "none" }) {
  if (!grouped) return null;
  const f = fit ?? "unknown";
  if (prev !== undefined && (prev ?? "unknown") === f) return null;
  return (
    <li className={`mp-head ${f}`} role="presentation">
      {FIT_HEAD[f]}
    </li>
  );
}
