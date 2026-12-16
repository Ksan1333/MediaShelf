// 窯出しの絞り込み: タグ（多いものを押すか、入れて Enter）と、焼いた日と、★（神も。チェックボックスでいくつでも選ぶ）。
import { useState } from "react";
import { dayLabel, type ImageFacets } from "../lib/api";

interface Props {
  facets: ImageFacets | null;
  tags: string[];
  day: string | null;
  onTags: (tags: string[]) => void;
  onDay: (day: string | null) => void;
  /** ★で絞る（選んだ★のどれかに当たるもの。0: ★なし、1〜5: ★n のみ、6: 神のみ。空ならすべて）。onStars がなければ出さない */
  stars?: number[];
  onStars?: (stars: number[]) => void;
}

/** ★の絞り込みの選択肢。チェックボックスでいくつでも選び、何も選ばなければすべて（2026-11-20。前は 1 つだけ選ぶプルダウン） */
const STAR_CHOICES: { value: number; label: string; title: string }[] = [
  { value: 6, label: "神", title: "神を付けたもの" },
  { value: 5, label: "★5", title: "★5 のもの（神は入りません）" },
  { value: 4, label: "★4", title: "★4 のもの" },
  { value: 3, label: "★3", title: "★3 のもの" },
  { value: 2, label: "★2", title: "★2 のもの" },
  { value: 1, label: "★1", title: "★1 のもの" },
  { value: 0, label: "★なし", title: "★を付けていないもの" },
];
const NO_STARS: number[] = [];

/** はじめに見せるタグの候補の数（それ以上は「ほか n 個」で開く） */
const SHOWN_TAGS = 16;

export function ImageFilterBar({ facets, tags, day, onTags, onDay, stars = NO_STARS, onStars }: Props) {
  const [input, setInput] = useState("");
  const [more, setMore] = useState(false);
  const add = (t: string) => {
    const tag = t.trim().toLowerCase().replace(/_/g, " ");
    if (tag && !tags.includes(tag)) onTags([...tags, tag]);
    setInput("");
  };
  const candidates = facets?.tags ?? [];
  const visible = more ? candidates : candidates.slice(0, SHOWN_TAGS);
  const active = tags.length > 0 || day !== null || stars.length > 0;
  /** ★のチェックを付け外しする（並びは神・★5…★なしの順にそろえる） */
  const toggleStar = (n: number) => {
    const on = stars.includes(n);
    const next = on ? stars.filter((s) => s !== n) : [...stars, n];
    onStars?.(STAR_CHOICES.map((c) => c.value).filter((v) => next.includes(v)));
  };

  return (
    <section className="card filter-bar" aria-label="絞り込み">
      <div className="filter-row">
        <form
          className="field"
          style={{ flex: "1 1 240px" }}
          onSubmit={(e) => {
            e.preventDefault();
            add(input);
          }}
        >
          <label htmlFor="tag-filter">タグで絞る（入れて Enter）</label>
          <input
            id="tag-filter"
            className="input"
            list="tag-filter-list"
            placeholder="例: 1girl, rain, green hair"
            value={input}
            onChange={(e) => setInput(e.target.value)}
          />
          <datalist id="tag-filter-list">
            {candidates.map((t) => (
              <option key={t.tag} value={t.tag} />
            ))}
          </datalist>
        </form>
        <div className="field" style={{ flex: "0 1 260px", minWidth: 200 }}>
          <label htmlFor="day-filter">焼いた日</label>
          <select id="day-filter" className="select" value={day ?? ""} onChange={(e) => onDay(e.target.value || null)}>
            <option value="">すべての日</option>
            {(facets?.days ?? []).map((d) => (
              <option key={d.day} value={d.day}>
                {dayLabel(d.day)}・{d.count}枚
              </option>
            ))}
            {day && !(facets?.days ?? []).some((d) => d.day === day) && <option value={day}>{dayLabel(day)}・0枚</option>}
          </select>
        </div>
        {onStars && (
          <fieldset className="field star-filter" title="★で絞るときは、作例（★がない）は並べません">
            <legend>★（いくつでも選べます。選ばなければすべて）</legend>
            <div className="star-checks">
              {STAR_CHOICES.map((c) => {
                const on = stars.includes(c.value);
                return (
                  <label key={c.value} className={`star-check${on ? " on" : ""}${c.value === 6 ? " god" : ""}`} title={c.title}>
                    <input type="checkbox" checked={on} onChange={() => toggleStar(c.value)} />
                    {c.label}
                  </label>
                );
              })}
            </div>
          </fieldset>
        )}
        {active && (
          <button
            type="button"
            className="btn"
            style={{ alignSelf: "flex-end" }}
            onClick={() => {
              onTags([]);
              onDay(null);
              onStars?.([]);
            }}
          >
            絞り込みを解除
          </button>
        )}
      </div>

      {tags.length > 0 && (
        <div className="filter-chips" role="group" aria-label="選んでいるタグ">
          <span className="muted">選んでいるタグ:</span>
          {tags.map((t) => (
            <button key={t} type="button" className="chip filter-chip on" onClick={() => onTags(tags.filter((x) => x !== t))} aria-label={`${t} を外す`}>
              {t}
              <span aria-hidden="true"> ×</span>
            </button>
          ))}
        </div>
      )}

      {candidates.length > 0 && (
        <div className="filter-chips" role="group" aria-label="多いタグ">
          <span className="muted">{tags.length > 0 || day ? "この中に多いタグ:" : "多いタグ:"}</span>
          {visible.map((t) => (
            <button key={t.tag} type="button" className="chip filter-chip" onClick={() => add(t.tag)}>
              {t.tag}
              <span className="filter-count">{t.count}</span>
            </button>
          ))}
          {candidates.length > SHOWN_TAGS && (
            <button type="button" className="chip filter-chip" onClick={() => setMore((v) => !v)} aria-expanded={more}>
              {more ? "少なく表示" : `ほか ${candidates.length - SHOWN_TAGS} 個`}
            </button>
          )}
        </div>
      )}
    </section>
  );
}
