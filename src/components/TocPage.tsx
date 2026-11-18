// 節を 1 ページに上から並べ、目次（広い窓では左の列、狭い窓では上に貼り付く札の並び）で選ぶとその節へ送る画面の部品。
// 設定とガイドで使う（MediaShelf の設定と同じ形）。スクロールすると、目次の印がいま見ている節に動く。
// 見た目は theme.css の .settings-page・.settings-toc・.toc-item・.settings-body・.settings-section。
import { useEffect, useLayoutEffect, useRef, useState, type CSSProperties, type ReactNode } from "react";
import { Icon, type IconName } from "./icons";

/** 節（目次の項目と、節の見出し）。色は節の地・枠・タイルに使う（白いアイコンとの差を 3:1 以上にする） */
export interface TocSection<T extends string> {
  id: T;
  label: string;
  icon: IconName;
  color: string;
}

/**
 * 目次で節へ送る動き。節の要素の id は `${prefix}${節の id}`（TocSectionBox が付ける）。
 * 開いたとき・`jump` が変わったときは、`initial` の節へ送る（ほかの画面から節を指定して開くとき）。
 * `focus`（欄の id）もあれば、節へ送ったあと、その欄を窓の真ん中に出して選んでおく（焼成の画面の「設定を開く」→ ローカル LLM のモデル）。
 */
export function useTocScroll<T extends string>(sections: readonly TocSection<T>[], prefix: string, initial: T, jump = 0, focus: string | null = null) {
  const pageRef = useRef<HTMLDivElement>(null);
  const [current, setCurrent] = useState<T>(initial);
  // 目次で選んだ節へ送っている間は、その節を選んだままにする（ホイール・キー・つまみ・指で動かしたらやめる）
  const settle = useRef<T | null>(null);
  /** 節の中の欄まで送ったとき、その欄の id（中身の読み込みで高さが変わったら、節ではなくこの欄へ合わせ直す） */
  const settleField = useRef<string | null>(null);
  /** スクロールする枠（.main）と、目次が横にあるか（広い窓）・上に貼り付く札か（狭い窓）、節の頭を合わせる高さ */
  function frame() {
    const page = pageRef.current;
    const main = page?.closest<HTMLElement>(".main") ?? null;
    const toc = page?.querySelector<HTMLElement>(".settings-toc") ?? null;
    const body = page?.querySelector<HTMLElement>(".settings-body") ?? null;
    if (!main || !toc || !body) return null;
    const side = toc.getBoundingClientRect().right <= body.getBoundingClientRect().left;
    // 狭い窓の目次は、窓の上から 8px に貼り付く（.settings-toc の top: -20px と .main の上の余白 28px）
    const offset = side ? 16 : 8 + toc.offsetHeight + 12;
    return { main, offset, top: main.getBoundingClientRect().top };
  }
  function go(id: T, smooth: boolean) {
    const f = frame();
    const el = document.getElementById(`${prefix}${id}`);
    if (!f || !el) return;
    settleField.current = null;
    settle.current = id;
    setCurrent(id);
    const behavior: ScrollBehavior = smooth && !matchMedia("(prefers-reduced-motion: reduce)").matches ? "smooth" : "auto";
    const y = id === sections[0].id ? 0 : f.main.scrollTop + el.getBoundingClientRect().top - f.top - f.offset;
    f.main.scrollTo({ top: Math.max(0, y), behavior });
  }
  /** 欄を窓の真ん中あたりに出す（狭い窓で上に貼り付く目次には重ねない） */
  function goField(id: string) {
    const f = frame();
    const el = document.getElementById(id);
    if (!f || !el) return;
    const r = el.getBoundingClientRect();
    const y = f.main.scrollTop + r.top - f.top - Math.max(f.offset, (f.main.clientHeight - r.height) / 2);
    f.main.scrollTo({ top: Math.max(0, y), behavior: "auto" });
  }
  useLayoutEffect(() => {
    go(initial, false);
    const field = focus ? document.getElementById(focus) : null;
    if (focus && field) {
      settleField.current = focus;
      goField(focus);
      field.focus({ preventScroll: true });
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [jump]);
  useEffect(() => {
    const f = frame();
    if (!f) return;
    const main = f.main;
    const spy = () => {
      if (settle.current) return;
      const g = frame();
      if (!g) return;
      let cur: T = sections[0].id;
      if (main.scrollTop > 0 && main.scrollTop + main.clientHeight >= main.scrollHeight - 2) cur = sections[sections.length - 1].id;
      else
        for (const sec of sections) {
          const el = document.getElementById(`${prefix}${sec.id}`);
          if (el && el.getBoundingClientRect().top - g.top <= g.offset + 48) cur = sec.id;
        }
      setCurrent(cur);
    };
    const stop = () => {
      settle.current = null;
      settleField.current = null;
    };
    // 節へ送ったあとで、上の節の中身が読み込まれて高さが変わったら（ディスクの使用量・バックアップの一覧など）、
    // 窓の幅が変わって目次の置き方が変わったら、選んだ節へ合わせ直す（自分で動かしたあとは合わせない）
    const ro = new ResizeObserver(() => {
      if (settleField.current) goField(settleField.current);
      else if (settle.current) go(settle.current, false);
    });
    const body = pageRef.current?.querySelector(".settings-body");
    if (body) ro.observe(body);
    main.addEventListener("scroll", spy, { passive: true });
    main.addEventListener("wheel", stop, { passive: true });
    main.addEventListener("touchstart", stop, { passive: true });
    main.addEventListener("pointerdown", stop);
    document.addEventListener("keydown", stop);
    return () => {
      ro.disconnect();
      main.removeEventListener("scroll", spy);
      main.removeEventListener("wheel", stop);
      main.removeEventListener("touchstart", stop);
      main.removeEventListener("pointerdown", stop);
      document.removeEventListener("keydown", stop);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  return { pageRef, current, go };
}

/** 目次（押すとその節へ送る。いま見ている節に印） */
export function TocNav<T extends string>({
  label,
  sections,
  current,
  go,
}: {
  label: string;
  sections: readonly TocSection<T>[];
  current: T;
  go: (id: T, smooth: boolean) => void;
}) {
  return (
    <nav className="settings-toc" aria-label={label}>
      {sections.map((sec) => (
        <button
          key={sec.id}
          type="button"
          className="toc-item"
          aria-current={current === sec.id ? "true" : undefined}
          style={{ "--sec": sec.color } as CSSProperties}
          onClick={() => go(sec.id, true)}
        >
          <span className="toc-glyph" aria-hidden="true">
            <Icon name={sec.icon} size={15} />
          </span>
          <span className="toc-label">{sec.label}</span>
        </button>
      ))}
    </nav>
  );
}

/** 節の囲み（地と枠に節の色。見出しは節の色の文字と、色付きのタイル） */
export function TocSectionBox<T extends string>({ sec, prefix, children }: { sec: TocSection<T>; prefix: string; children: ReactNode }) {
  return (
    <section id={`${prefix}${sec.id}`} className="settings-section" style={{ "--sec": sec.color } as CSSProperties} aria-labelledby={`${prefix}h-${sec.id}`}>
      <h2 className="settings-section-label" id={`${prefix}h-${sec.id}`}>
        <span className="settings-glyph" aria-hidden="true">
          <Icon name={sec.icon} size={17} />
        </span>
        {sec.label}
      </h2>
      {children}
    </section>
  );
}
