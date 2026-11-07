// 窯出しの絞り込み: タグ（多いものを押すか、入れて Enter）と、焼いた日。
import { useState } from "react";
import { dayLabel, type ImageFacets } from "../lib/api";

interface Props {
  facets: ImageFacets | null;
  tags: string[];
  day: string | null;
  onTags: (tags: string[]) => void;
  onDay: (day: string | null) => void;
  /** 見えているタグの候補の数（それ以上は「もっと見る」） */
  shownTags?: number;
}

export function ImageFilterBar({ facets, tags, day, onTags, onDay, shownTags = 16 }: Props) {
  const [input, setInput] = useState("");
  const [more, setMore] = useState(false);
  const add = (t: string) => {
    const tag = t.trim().toLowerCase().replace(/_/g, " ");
    if (tag && !tags.includes(tag)) onTags([...tags, tag]);
    setInput("");
  };
  const candidates = facets?.tags ?? [];
  const visible = more ? candidates : candidates.slice(0, shownTags);
  const active = tags.length > 0 || day !== null;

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
        {active && (
          <button
            type="button"
            className="btn"
            style={{ alignSelf: "flex-end" }}
            onClick={() => {
              onTags([]);
              onDay(null);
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
          {candidates.length > shownTags && (
            <button type="button" className="chip filter-chip" onClick={() => setMore((v) => !v)} aria-expanded={more}>
              {more ? "少なく表示" : `ほか ${candidates.length - shownTags} 個`}
            </button>
          )}
        </div>
      )}
    </section>
  );
}
