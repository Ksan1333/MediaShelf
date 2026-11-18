// ガイド: 上手に焼くコツ（イラスト・実写）と、Kiln での進め方。中身は lib/guide.ts。
// 設定と同じく、すべての節を 1 ページに上から並べ、左（狭い窓では上）に目次を置く（TocPage.tsx）。
// 最後に見ていた節は、アプリを閉じるまで覚えておく（ほかの画面へ行って戻っても、同じ節を開く）。
import { useEffect, type ReactNode } from "react";
import { PageHeader } from "../components/PageHeader";
import { TocNav, TocSectionBox, useTocScroll, type TocSection } from "../components/TocPage";
import { Icon } from "../components/icons";
import { copyText } from "../components/viewerKit";
import { GUIDE, type GuideBlock, type GuideId } from "../lib/guide";

/** 節の目次・見出しのアイコンと色（設定の節と同じく、白いアイコンとの差を 3:1 以上にしてある） */
const SECTIONS: TocSection<GuideId>[] = GUIDE.map((g) => ({
  id: g.id,
  label: g.label,
  ...{
    flow: { icon: "fire", color: "#D9622B" },
    illust: { icon: "pen", color: "#B87D17" },
    photo: { icon: "camera", color: "#4A7DBF" },
    video: { icon: "wheel", color: "#B07A3A" },
    terms: { icon: "sliders", color: "#3E8F82" },
    trouble: { icon: "help", color: "#9A6440" },
  }[g.id] as Pick<TocSection<GuideId>, "icon" | "color">,
}));

let lastSection: GuideId = "flow";

/** 文中の `…` を、タグ・語として等幅で見せる */
function rich(text: string): ReactNode {
  return text.split("`").map((part, i) =>
    i % 2 === 1 ? (
      <code key={i} className="guide-tag">
        {part}
      </code>
    ) : (
      part
    ),
  );
}

function Block({ block }: { block: GuideBlock }) {
  if ("p" in block) return <p className="guide-p">{rich(block.p)}</p>;
  if ("list" in block) {
    const items = block.list.map((t, i) => <li key={i}>{rich(t)}</li>);
    return block.ordered ? <ol className="guide-list">{items}</ol> : <ul className="guide-list">{items}</ul>;
  }
  if ("prompt" in block)
    return (
      <div className="guide-prompt">
        <div className="guide-prompt-head">
          <span>{block.label}</span>
          <button type="button" className="btn small" onClick={() => copyText(block.prompt, block.label)}>
            <Icon name="copy" size={14} />
            コピー
          </button>
        </div>
        <p className="code">{block.prompt}</p>
      </div>
    );
  return (
    <dl className="guide-rows">
      {block.rows.map(([k, v]) => (
        <div key={k}>
          <dt>{k}</dt>
          <dd>{rich(v)}</dd>
        </div>
      ))}
    </dl>
  );
}

export function GuideScreen() {
  const { pageRef, current, go } = useTocScroll(SECTIONS, "guide-", lastSection);
  useEffect(() => {
    lastSection = current;
  }, [current]);

  return (
    <>
      <PageHeader title="ガイド" note="上手に焼くコツ（イラスト・実写）と、Kiln での進め方" />

      <div className="settings-page" ref={pageRef}>
        <TocNav label="ガイドの節" sections={SECTIONS} current={current} go={go} />

        <div className="settings-body">
          {GUIDE.map((part, i) => (
            <TocSectionBox key={part.id} sec={SECTIONS[i]} prefix="guide-">
              <p className="guide-lead">{part.lead}</p>
              {part.cards.map((card) => (
                <section key={card.title} className="card guide-card">
                  <h3>{card.title}</h3>
                  {card.blocks.map((b, j) => (
                    <Block key={j} block={b} />
                  ))}
                </section>
              ))}
            </TocSectionBox>
          ))}
        </div>
      </div>
    </>
  );
}
