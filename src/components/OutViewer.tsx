// 窯出しの焼いた画像のビュワー（作例のビュワーと同じ形。MediaShelf のビューアにならう）: 左に画像の一覧、真ん中に黒い舞台、
// 下に位置のつまみ・前後の日・前後・スライドショー・拡大縮小と、操作の帯（情報・★・同じ設定で再生成・シードだけ変える・
// プロンプトをコピー・場所を開く・その他）、右に情報の欄（判定・LLM のレビュー・ファイル・生成の設定・プロンプト・同じ設定の作例）。
// 窯出しの一覧でダブルクリック（Enter）すると開く。舞台・下の帯・キーは作例のビュワーと共通（viewerKit.tsx）。
//
// キー: 作例のビュワーと同じ（← → で前後、Ctrl+← → で前後の日、Ctrl+＋/－ で拡大縮小、R で回す、S でスライドショー、
// I で情報の欄、F11 で画像だけ、Esc で閉じる）。1〜5 で★（0 で外す）。
import { useEffect, useRef, useState, type MouseEvent as ReactMouseEvent } from "react";
import { Icon } from "./icons";
import { openMenu, type MenuItem } from "./Overlay";
import { fmtFull, fmtShot, ImageReview, imageSettingRows, reviewLabel, StarPicker, upscaleLabel, type ImageOps } from "./OutDetail";
import { SameRefs } from "./SameRefs";
import { copyText, fileName, folderOf, groupTarget, kindOf, useFocusOnOpen, useLocalFlag, useSlideshow, useStage, useViewerKeys, ViewerControls } from "./viewerKit";
import { dayLabel, fileUrl, localDay, shortModelName, VERDICT_LABEL, type ImageRecord } from "../lib/api";

const INFO_KEY = "kiln.outViewer.info";
const INTERVAL_KEY = "kiln.outViewer.interval";

const titleOf = (img: ImageRecord) => `${VERDICT_LABEL[img.verdict]}・${fmtShot(img.createdAt)}`;
const dayOf = (img: ImageRecord) => localDay(img.createdAt);

export function OutViewer({
  images,
  startId,
  ops,
  onClose,
}: {
  /** 並べる画像（窯出しの一覧の並び・絞り込みのまま。★・判定を変えると、一覧と一緒に変わる） */
  images: ImageRecord[];
  startId: number | null;
  ops: ImageOps;
  /** 閉じた（最後に見ていた画像の id。一覧でその画像を選ぶ） */
  onClose: (lastId: number | null) => void;
}) {
  const [curId, setCurId] = useState<number | null>(startId ?? images[0]?.id ?? null);
  const [info, setInfo] = useLocalFlag(INFO_KEY, true);
  const [full, setFull] = useState(false);
  // アップスケールした画像があれば、そちらを出す（元の画像に切り替えられる）
  const [original, setOriginal] = useState(false);
  const rootRef = useRef<HTMLDivElement>(null);
  const curItemRef = useRef<HTMLButtonElement>(null);
  const infoRef = useRef<HTMLElement>(null);

  // 開いたらビュワーにフォーカスし、閉じたら元の場所に戻す
  useFocusOnOpen(rootRef);

  const list = images;
  const count = list.length;
  // 判定を変えて一覧から外れたら（焼き上がりの一覧でひび割れにしたなど）、同じ位置の次の画像を出す
  const lastIndex = useRef(0);
  const found = list.findIndex((i) => i.id === curId);
  const index = found >= 0 ? found : Math.max(0, Math.min(lastIndex.current, count - 1));
  lastIndex.current = index;
  const cur = list[index] ?? null;
  useEffect(() => {
    if (cur && cur.id !== curId) setCurId(cur.id);
  }, [cur, curId]);
  // 一覧が空になったら閉じる
  useEffect(() => {
    if (count === 0) onClose(null);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [count]);

  const src = cur ? (cur.upscaled && !original ? cur.upscaled : cur.path) : "";

  // 画像が変わったら、アップスケールした画像を出す側に戻す
  useEffect(() => setOriginal(false), [cur?.id]);

  // 一覧の中の今の画像が見えるようにする
  useEffect(() => {
    curItemRef.current?.scrollIntoView({ block: "nearest" });
  }, [cur?.id, full]);

  // 前後の画像を先に読んでおく
  useEffect(() => {
    for (const i of [list[index + 1], list[index - 1]]) if (i) new Image().src = fileUrl(i.upscaled ?? i.path);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [cur?.id, count]);

  const go = (i: number) => {
    const img = list[Math.min(count - 1, Math.max(0, i))];
    if (img) setCurId(img.id);
  };
  const step = (d: number) => go(index + d);
  /** 前後の日の最初の画像の位置（なければ -1） */
  const dayTarget = (d: 1 | -1): number => (cur ? groupTarget(list, index, d, dayOf) : -1);
  const dayStep = (d: 1 | -1) => {
    const i = dayTarget(d);
    if (i >= 0) go(i);
  };
  // 黒い舞台（拡大縮小・回す・ドラッグ・ホイールで前後）と、スライドショー（最後の画像を出したら止まる）
  const stage = useStage(cur?.id ?? null, cur ? { w: cur.width, h: cur.height } : null, step);
  const slideshow = useSlideshow(index, count, go, cur?.id, INTERVAL_KEY);
  const close = () => onClose(cur?.id ?? null);

  const up = cur ? upscaleLabel(cur, ops) : null;
  const rv = cur ? reviewLabel(cur, ops) : null;
  const showModels = () => {
    setInfo(true);
    setTimeout(() => infoRef.current?.querySelector(".viewer-section")?.scrollIntoView({ block: "start", behavior: "smooth" }), 60);
  };

  const moreItems = (): MenuItem[] => {
    if (!cur) return [];
    return [
      { label: "この画像で img2img（焼成の画面へ）", onSelect: () => ops.regenerate(cur, false, true) },
      { label: up!.text, onSelect: () => ops.upscale(cur), disabled: ops.upscaling != null || !ops.canUpscale },
      { label: "書き出す", onSelect: () => ops.exportIds([cur.id]), disabled: ops.exporting },
      { label: rv!.text, onSelect: () => ops.review(cur), disabled: ops.reviewing != null || !ops.canReview },
      { label: "同じ設定の作例（情報の欄）", onSelect: showModels },
      "separator",
      ...(cur.upscaled ? [{ label: original ? "アップスケール後を見る" : "元の画像を見る", onSelect: () => setOriginal(!original) }] : []),
      { label: "ネガティブをコピー", onSelect: () => copyText(cur.negative, "ネガティブ"), disabled: !cur.negative },
      { label: "画像の場所（パス）をコピー", onSelect: () => copyText(src, "画像の場所") },
      "separator",
      cur.verdict === "fired"
        ? { label: "ひび割れとして棄却する", onSelect: () => ops.changeVerdict(cur, "cracked"), danger: true }
        : { label: "焼き上がりに戻す（誤判定）", onSelect: () => ops.changeVerdict(cur, "fired") },
      "separator",
      { label: "回す（R）", onSelect: stage.rotate },
      { label: "画像だけにする（F11）", onSelect: () => setFull(true) },
    ];
  };
  const stageMenu = (e: ReactMouseEvent) => {
    if (!cur) return;
    openMenu(e, [
      { label: "同じ設定で再生成", onSelect: () => ops.regenerate(cur, true) },
      { label: "シードだけ変える", onSelect: () => ops.regenerate(cur, false) },
      { label: "プロンプトをコピー", onSelect: () => copyText(cur.positive, "プロンプト"), disabled: !cur.positive },
      { label: "場所を開く（エクスプローラー）", onSelect: () => ops.reveal(cur) },
      "separator",
      ...moreItems(),
    ]);
  };

  // キー（共通のキーと、Ctrl+← → で前後の日・1〜5 で★・0 で外す）
  useViewerKeys(() => ({
    root: rootRef.current,
    full,
    setFull,
    close,
    go,
    step,
    index,
    count,
    stage,
    hasItem: !!cur,
    slideshow,
    toggleInfo: () => setInfo(!info),
    extra: (e, ctrl) => {
      if (ctrl && e.key === "ArrowLeft") return dayStep(-1), true;
      if (ctrl && e.key === "ArrowRight") return dayStep(1), true;
      if (ctrl || e.altKey) return false;
      if (cur && /^[0-5]$/.test(e.key)) return ops.rate(cur, Number(e.key), false), true;
      return false;
    },
  }));

  return (
    <div ref={rootRef} className={`rv${full ? " full" : ""}${info && !full ? " with-info" : ""}`} role="dialog" aria-modal="true" aria-label="焼いた画像のビュワー" tabIndex={-1}>
      {!full && (
        <nav className="rv-list" aria-label="画像の一覧">
          <div className="rv-list-head">
            <span>焼いた画像（{count}）</span>
          </div>
          <div className="rv-list-body">
            {list.map((img, i) => (
              <button
                key={img.id}
                ref={i === index ? curItemRef : undefined}
                type="button"
                className="rv-item"
                aria-current={i === index ? "true" : undefined}
                onClick={() => go(i)}
                title={img.positive || "プロンプトなし"}
              >
                <img src={fileUrl(img.path)} alt="" loading="lazy" />
                <span className="rv-item-text">
                  <span className="rv-item-title">
                    {img.rating > 0 && <span className="rv-item-stars">★{img.rating}</span>}
                    {fmtShot(img.createdAt)}
                    {img.verdict !== "fired" && <span className={`rv-item-verdict ${img.verdict}`}>{VERDICT_LABEL[img.verdict]}</span>}
                  </span>
                  <span className="rv-item-sub">
                    {img.checkpoint ? shortModelName(img.checkpoint) : "—"}・{img.positive || "（プロンプトなし）"}
                  </span>
                </span>
              </button>
            ))}
          </div>
        </nav>
      )}

      <div className="rv-main">
        {!full && (
          <header className="rv-top">
            <button type="button" className="btn rv-back" onClick={close} title="閉じて、窯出しの一覧に戻ります（Esc）">
              <Icon name="back" size={18} />
              戻る
            </button>
            <span className="rv-title">{cur ? titleOf(cur) : "焼いた画像"}</span>
            {count > 0 && (
              <span className="rv-count">
                {index + 1} / {count}
              </span>
            )}
            <span className="rv-spacer" />
            {cur?.upscaled && (
              <div className="segmented rv-seg" role="group" aria-label="表示する画像">
                <button type="button" aria-pressed={original} onClick={() => setOriginal(true)}>
                  元の画像
                </button>
                <button type="button" aria-pressed={!original} onClick={() => setOriginal(false)}>
                  アップスケール後
                </button>
              </div>
            )}
            <button type="button" className="rv-round" onClick={() => setFull(true)} disabled={!cur} aria-label="画像だけにする（F11）" title="画像だけにする（F11）">
              <Icon name="expand" size={18} />
            </button>
          </header>
        )}

        <div ref={stage.stageRef} className={`rv-stage${stage.zoom > 1 ? " zoomed" : ""}`} onContextMenu={stageMenu} {...stage.handlers}>
          {cur && stage.fit > 0 && (
            <img
              key={src}
              className="rv-img"
              src={fileUrl(src)}
              alt={cur.positive ? `焼いた画像: ${cur.positive.slice(0, 80)}` : "焼いた画像"}
              draggable={false}
              onLoad={(e) => stage.setNat({ w: e.currentTarget.naturalWidth, h: e.currentTarget.naturalHeight })}
              style={stage.mediaStyle}
            />
          )}
          {count === 0 && <p className="rv-empty">画像はありません。</p>}
          {full && <span className="rv-full-hint">Esc・F11 で戻る</span>}
        </div>

        {!full && (
          <ViewerControls
            index={index}
            count={count}
            go={go}
            step={step}
            noun="画像"
            stage={stage}
            slideshow={slideshow}
            hasItem={!!cur}
            left={
              <>
                <button type="button" className="btn rv-pill" onClick={() => dayStep(-1)} disabled={dayTarget(-1) < 0} title="前の日の画像へ（Ctrl+←）">
                  <Icon name="skipBack" size={16} />
                  日
                </button>
                <button type="button" className="btn rv-pill" onClick={() => dayStep(1)} disabled={dayTarget(1) < 0} title="次の日の画像へ（Ctrl+→）">
                  日
                  <Icon name="skipForward" size={16} />
                </button>
              </>
            }
          />
        )}

        {!full && (
          <div className="rv-actions" role="toolbar" aria-label="画像の操作">
            <button type="button" className={`btn rv-pill${info ? " on" : ""}`} aria-pressed={info} onClick={() => setInfo(!info)} title="情報の欄（I）">
              <Icon name="info" size={16} />
              情報
            </button>
            <StarPicker value={cur?.rating ?? 0} onRate={(n) => cur && ops.rate(cur, n)} disabled={!cur} small />
            <button type="button" className="btn primary rv-pill" onClick={() => cur && ops.regenerate(cur, true)} disabled={!cur} title="同じプロンプト・設定・シードで、焼成の画面に入れます">
              同じ設定で再生成
            </button>
            <button type="button" className="btn rv-pill" onClick={() => cur && ops.regenerate(cur, false)} disabled={!cur} title="シードだけを変えて、焼成の画面に入れます">
              シードだけ変える
            </button>
            <button type="button" className="btn rv-pill" onClick={() => cur && copyText(cur.positive, "プロンプト")} disabled={!cur?.positive}>
              <Icon name="copy" size={16} />
              プロンプトをコピー
            </button>
            <button type="button" className="btn rv-pill" onClick={() => cur && ops.reveal(cur)} disabled={!cur} title="画像のあるフォルダを、画像を選んだ状態でエクスプローラーで開きます">
              <Icon name="folder" size={16} />
              場所を開く
            </button>
            <button type="button" className="btn rv-pill" onClick={(e) => openMenu(e, moreItems())} disabled={!cur} aria-haspopup="menu">
              <Icon name="more" size={16} />
              その他 ▾
            </button>
          </div>
        )}
      </div>

      {info && !full && cur && (
        <aside ref={infoRef} className="rv-info" aria-label="画像の情報">
          <div className="rv-info-head">
            <h2>情報</h2>
            <button type="button" className="rv-round" onClick={() => setInfo(false)} aria-label="情報の欄をしまう（I）" title="情報の欄をしまう（I）">
              <Icon name="close" size={16} />
            </button>
          </div>
          <div className="chips">
            <span className={`chip verdict-chip ${cur.verdict}`}>{VERDICT_LABEL[cur.verdict]}</span>
            {cur.upscaled && <span className="chip">アップスケール済み</span>}
          </div>
          {cur.reasons.length > 0 && (
            <ul className="out-reasons">
              {cur.reasons.map((r) => (
                <li key={r}>{r}</li>
              ))}
            </ul>
          )}
          {cur.review && <ImageReview review={cur.review} />}
          <dl className="rv-dl">
            <div>
              <dt>評価</dt>
              <dd>{cur.rating > 0 ? `${"★".repeat(cur.rating)}（1〜5 のキーで変える）` : "なし（1〜5 のキーで付ける）"}</dd>
            </div>
            <div>
              <dt>焼いた日時</dt>
              <dd>
                {fmtFull(cur.createdAt)}（{dayLabel(dayOf(cur))}）
              </dd>
            </div>
            <div>
              <dt>種類</dt>
              <dd>{kindOf(src)}</dd>
            </div>
            <div>
              <dt>ファイル名</dt>
              <dd className="rv-path">{fileName(src)}</dd>
            </div>
            <div>
              <dt>場所</dt>
              <dd className="rv-path">{folderOf(src)}</dd>
            </div>
          </dl>
          <h4 className="rv-info-sub">生成の設定</h4>
          <dl className="rv-dl">
            {imageSettingRows(cur).map(([k, v]) => (
              <div key={k}>
                <dt>{k}</dt>
                <dd>{v}</dd>
              </div>
            ))}
          </dl>
          <div className="field">
            <span className="label-text">プロンプト</span>
            <div className="civ-text">{cur.positive || "（なし）"}</div>
          </div>
          <div className="field">
            <span className="label-text">ネガティブ</span>
            <div className="civ-text">{cur.negative || "（なし）"}</div>
          </div>
          {cur.tags.length > 0 && (
            <details>
              <summary className="muted" style={{ cursor: "pointer" }}>
                タガーが推定したタグ（{cur.tags.length}）
              </summary>
              <p className="code" style={{ marginTop: 8 }}>
                {cur.tags.join(", ")}
              </p>
            </details>
          )}
          <SameRefs img={cur} onOpen={(l, i) => ops.openSame(cur, l, i)} />
        </aside>
      )}
    </div>
  );
}
