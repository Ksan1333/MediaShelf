// 長い一覧を、見えている所だけ描く（2026-12-16）。PC のフォルダーには 1 つに 2 万を超えるファイルがあり、コミケのサークルは 1 日に 1 万ある。
// 行の高さを先に決めて全部の高さを取っておくので、右の端のスクロールバーも、戻ってきたときの位置もずれない。

const AHEAD = '900px 0px';   // 画面の外のこの先まで描いておく
const PASSING = 130;         // スクロールバーをつまんで通り過ぎるだけの所は描かない（絵を頼まない）

/**
 * @param el 入れ物（.screen の中に入れてから渡す）
 * @param count いくつ並べるか
 * @param layout 幅から { cols: 1 行の数, height: 1 行の高さ（下の余白も入れる） } を決める
 * @param html i 番目の HTML
 */
export function lazyList(el, count, layout, html) {
  const root = el.closest('.screen');
  let io = null, shape = '', builtAt = 0;
  const build = () => {
    const { cols, height } = layout(el.clientWidth);
    if (!el.clientWidth || shape === `${cols}/${height}`) return;
    shape = `${cols}/${height}`;
    builtAt = performance.now();
    io?.disconnect();
    const timers = new Map();
    io = new IntersectionObserver((list) => {
      for (const { target, isIntersecting } of list) {
        clearTimeout(timers.get(target));
        timers.delete(target);
        if (!isIntersecting) target.textContent = '';
        else if (!target.firstChild) {
          if (performance.now() - builtAt < 400) fill(target);
          else timers.set(target, setTimeout(() => fill(target), PASSING));
        }
      }
    }, { root, rootMargin: AHEAD });
    const size = cols * Math.max(4, Math.round(700 / height));
    const fill = (block) => {
      let s = '';
      for (let i = block.from; i < Math.min(count, block.from + size); i++) s += html(i);
      block.innerHTML = s;
    };
    const blocks = document.createDocumentFragment();
    for (let from = 0; from < count; from += size) {
      const b = document.createElement('div');
      b.className = 'lazy';
      b.from = from;
      b.style.height = `${Math.ceil(Math.min(size, count - from) / cols) * height}px`;
      b.style.gridTemplateColumns = `repeat(${cols}, minmax(0, 1fr))`;
      blocks.append(b);
    }
    el.replaceChildren(blocks);
    for (const b of el.children) io.observe(b);
  };
  build();
  new ResizeObserver(() => build()).observe(el);
}
