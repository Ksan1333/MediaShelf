// 窯出しの焼いた画像のビュワー: 画像を大きく出すだけ（作例のビュワーと同じ形）。窓より一回り小さく重ね、まわりに後ろの画面が
// 透けて見える（まわりを押すと閉じる）。黒い舞台の左右に前後のボタン、上に戻る・何枚目か・アップスケール前と比べるボタン、
// 下に操作の帯（★・同じ設定で再生成・シードだけ変える・プロンプトをコピー・場所を開く・その他）だけを真ん中に置く。
// 窯出しの一覧でダブルクリック（Enter）すると開く。画像の中身（生成の設定・プロンプトなど）は、一覧の右の欄で見る。
// 舞台・キー・上の帯の札は作例のビュワーと共通（viewerKit.tsx）。
//
// アップスケールした画像は、アップスケール後を出す。上の帯の「アップスケール前と比べる」にポインターを載せている間
// （タッチは押している間、キーは B を押している間）は、同じ大きさ・位置のまま元の画像に替える。押すと切り替えたままにする。
//
// キー: 作例のビュワーと同じ（← → で前後、Ctrl+← → で前後の日、Ctrl+＋/－ で拡大縮小、R で回す、S でスライドショー、
// Esc で閉じる）。1〜5 で★（0 で外す）、B を押している間はアップスケール前。
import { useEffect, useRef, useState, type MouseEvent as ReactMouseEvent } from "react";
import { Icon } from "./icons";
import { openMenu, type MenuItem } from "./Overlay";
import { fmtShot, reviewLabel, StarSelect, upscaleLabel, type ImageOps } from "./OutDetail";
import { copyText, groupTarget, StageWithArrows, useBackdropClose, useFocusOnOpen, useSlideshow, useStage, useViewerKeys, viewMenuItems, ViewerStatus } from "./viewerKit";
import { fileUrl, localDay, VERDICT_LABEL, type ImageRecord } from "../lib/api";

const INTERVAL_KEY = "kiln.outViewer.interval";

const titleOf = (img: ImageRecord) => `${VERDICT_LABEL[img.verdict]}・${fmtShot(img.createdAt)}`;
const dayOf = (img: ImageRecord) => localDay(img.createdAt);
/** アップスケールした画像の名前（…-up2x.png）から倍率を読む */
const factorOf = (path: string) => /-up(\d+(?:\.\d+)?)x(?:-\d+)?\.png$/i.exec(path)?.[1] ?? null;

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
  // アップスケールした画像があれば、そちらを出す（「その他」か比べるボタンを押すと元の画像のままにできる）
  const [original, setOriginal] = useState(false);
  // 比べるボタンにポインターを載せている・押している・B を押している間は、もう一方を出す
  const [peek, setPeek] = useState(false);
  const rootRef = useRef<HTMLDivElement>(null);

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

  // 元にしている画像（src）と、比べるときに重ねるもう一方（other。アップスケールしていなければない）
  const baseUpscaled = !!cur?.upscaled && !original;
  const src = cur ? (baseUpscaled ? cur.upscaled! : cur.path) : "";
  const other = cur?.upscaled ? (baseUpscaled ? cur.path : cur.upscaled) : null;
  // いま見えているのがアップスケール後か
  const showingUpscaled = peek && other ? !baseUpscaled : baseUpscaled;
  const factor = cur?.upscaled ? factorOf(cur.upscaled) : null;

  // 画像が変わったら、アップスケールした画像を出す側に戻す
  useEffect(() => {
    setOriginal(false);
    setPeek(false);
  }, [cur?.id]);

  // B を離したら・窓からフォーカスが外れたら、比べるのをやめる
  useEffect(() => {
    const up = (e: KeyboardEvent) => {
      if (e.key === "b" || e.key === "B") setPeek(false);
    };
    const blur = () => setPeek(false);
    window.addEventListener("keyup", up, true);
    window.addEventListener("blur", blur);
    return () => {
      window.removeEventListener("keyup", up, true);
      window.removeEventListener("blur", blur);
    };
  }, []);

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
  const backdrop = useBackdropClose(close);

  const up = cur ? upscaleLabel(cur, ops) : null;
  const rv = cur ? reviewLabel(cur, ops) : null;

  // 比べるボタン: 載せている間・押している間はもう一方。押す（タッチは短く押す）と、もう一方を出したままにする
  const press = useRef<{ touch: boolean; at: number }>({ touch: false, at: 0 });
  const switchBase = () => {
    setOriginal((v) => !v);
    setPeek(false);
  };
  const compareLabel = baseUpscaled ? "アップスケール前と比べる" : "アップスケール後と比べる";
  const compareTitle = `ポインターを載せている間（タッチは押している間、キーは B を押している間）、${baseUpscaled ? "アップスケール前の元の画像" : "アップスケール後の画像"}を同じ大きさで出します。押すと、そちらを出したままにします`;

  const moreItems = (): MenuItem[] => {
    if (!cur) return [];
    return [
      { label: baseUpscaled ? "アップスケール後で img2img（焼成の画面へ）" : "この画像で img2img（焼成の画面へ）", onSelect: () => ops.regenerate(cur, false, src) },
      { label: up!.text, onSelect: () => ops.upscale(cur), disabled: ops.upscaleWait(cur.id) != null || !ops.canUpscale },
      { label: "書き出す", onSelect: () => ops.exportIds([cur.id]), disabled: ops.exporting },
      { label: rv!.text, onSelect: () => ops.review(cur), disabled: ops.reviewing != null || !ops.canReview },
      "separator",
      ...(cur.upscaled ? [{ label: original ? "アップスケール後を出す" : "元の画像（アップスケール前）を出す", onSelect: switchBase }] : []),
      { label: "ネガティブをコピー", onSelect: () => copyText(cur.negative, "ネガティブ"), disabled: !cur.negative },
      { label: "画像の場所（パス）をコピー", onSelect: () => copyText(src, "画像の場所") },
      "separator",
      cur.verdict === "fired"
        ? {
            label: "ひび割れとして棄却する",
            // 棄却したら次の画像へ（最後なら前の画像）
            onSelect: () => {
              const next = list[index + 1] ?? list[index - 1];
              ops.changeVerdict(cur, "cracked");
              if (next) setCurId(next.id);
            },
            danger: true,
          }
        : { label: "焼き上がりに戻す（誤判定）", onSelect: () => ops.changeVerdict(cur, "fired") },
      "separator",
      { label: "前の日の画像へ（Ctrl+←）", onSelect: () => dayStep(-1), disabled: dayTarget(-1) < 0 },
      { label: "次の日の画像へ（Ctrl+→）", onSelect: () => dayStep(1), disabled: dayTarget(1) < 0 },
      ...viewMenuItems(stage, slideshow, count, !!cur),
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

  // キー（共通のキーと、Ctrl+← → で前後の日・1〜5 で★・0 で外す・B を押している間はアップスケール前）
  useViewerKeys(() => ({
    root: rootRef.current,
    close,
    go,
    step,
    index,
    count,
    stage,
    hasItem: !!cur,
    slideshow,
    extra: (e, ctrl) => {
      if (ctrl && e.key === "ArrowLeft") return dayStep(-1), true;
      if (ctrl && e.key === "ArrowRight") return dayStep(1), true;
      if (ctrl || e.altKey) return false;
      if (cur && /^[0-6]$/.test(e.key)) return ops.rate(cur, Number(e.key), false), true;
      if ((e.key === "b" || e.key === "B") && other) {
        if (!e.repeat) setPeek(true);
        return true;
      }
      return false;
    },
  }));

  return (
    <div ref={rootRef} className="rv" role="dialog" aria-modal="true" aria-label="焼いた画像のビュワー" tabIndex={-1} {...backdrop}>
      <div className="rv-main">
        <header className="rv-top">
          <button type="button" className="btn rv-back" onClick={close} title="閉じて、窯出しの一覧に戻ります（Esc。まわりを押しても閉じます）">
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
          <ViewerStatus stage={stage} slideshow={slideshow} />
          {other && (
            <button
              type="button"
              className={`btn rv-pill rv-compare${peek ? " on" : ""}`}
              aria-pressed={peek}
              title={compareTitle}
              onPointerEnter={() => setPeek(true)}
              onPointerLeave={() => setPeek(false)}
              onPointerCancel={() => setPeek(false)}
              onPointerDown={(e) => {
                press.current = { touch: e.pointerType !== "mouse", at: performance.now() };
                setPeek(true);
              }}
              onBlur={() => setPeek(false)}
              onContextMenu={(e) => e.preventDefault()}
              onClick={() => {
                // タッチで長く押したのは「見比べた」だけなので、切り替えない
                if (press.current.touch && performance.now() - press.current.at > 350) return;
                switchBase();
              }}
            >
              <Icon name="compare" size={16} />
              {compareLabel}
            </button>
          )}
        </header>

        <StageWithArrows index={index} count={count} step={step} noun="画像">
          <div ref={stage.stageRef} className={`rv-stage${stage.zoom > 1 ? " zoomed" : ""}`} onContextMenu={stageMenu} {...stage.handlers}>
            {cur && stage.fit > 0 && (
              <>
                <img
                  key={src}
                  className="rv-img"
                  src={fileUrl(src)}
                  alt={cur.positive ? `焼いた画像: ${cur.positive.slice(0, 80)}` : "焼いた画像"}
                  draggable={false}
                  onLoad={(e) => stage.setNat({ w: e.currentTarget.naturalWidth, h: e.currentTarget.naturalHeight })}
                  style={stage.mediaStyle}
                />
                {/* 比べるときのもう一方。同じ大きさ・位置に重ね、先に読んでおく（載せたときにすぐ替わるように） */}
                {other && <img key={other} className={`rv-img rv-peek${peek ? " on" : ""}`} src={fileUrl(other)} alt="" aria-hidden="true" draggable={false} style={stage.mediaStyle} />}
              </>
            )}
            {count === 0 && <p className="rv-empty">画像はありません。</p>}
          </div>
          {other && (
            <span className={`rv-version${showingUpscaled ? "" : " before"}`} role="status">
              {showingUpscaled ? `アップスケール後${factor ? `（×${factor}）` : ""}` : "アップスケール前（元の画像）"}
            </span>
          )}
        </StageWithArrows>

        <div className="rv-actions" role="toolbar" aria-label="画像の操作">
          <StarSelect value={cur?.rating ?? 0} onRate={(n) => cur && ops.rate(cur, n, false)} disabled={!cur} small marks={cur?.marks} onMark={(m) => cur && ops.toggleMark(cur, m)} />
          <button
            type="button"
            className="btn primary rv-pill"
            onClick={() => cur && ops.regenerate(cur, true)}
            disabled={!cur}
            title={cur?.upscaled ? "同じプロンプト・設定・シードで、焼成の画面に入れます（焼き上がったら同じようにアップスケールします）" : "同じプロンプト・設定・シードで、焼成の画面に入れます"}
          >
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
      </div>
    </div>
  );
}
