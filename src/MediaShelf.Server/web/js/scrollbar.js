// 画面の右の端のスクロールバー（2026-12-02 ユーザー「画面右側にスクロールバーをだしてつまめるようにして（iOS標準）」）。
// iOS の標準のように、動かしている間だけ細い棒を出し、つまむ（押さえてずらす）と太くなって、指の位置まで一気に動かせる。
// つまんでいる間は、いま画面のいちばん上にある本の名前を横に出す（Pocket の日付の吹き出しに当たるもの）。
// ブラウザーの標準のスクロールバーは app.css で隠す（2 本出さないため）。

const HIDE_MS = 1200;
const MIN_THUMB = 44;

export function attachScrollbar(scroller) {
  const bar = document.createElement('div');
  bar.className = 'fastscroll';
  bar.innerHTML = '<span class="fs-thumb" role="scrollbar" aria-orientation="vertical" aria-label="スクロール"></span><span class="fs-label" hidden></span>';
  document.body.append(bar);
  const thumb = bar.querySelector('.fs-thumb');
  const label = bar.querySelector('.fs-label');
  let hideTimer = null;
  let drag = null;   // { offset } つまんだ所と棒の上の端の差

  const track = () => {
    const r = scroller.getBoundingClientRect();
    const cs = getComputedStyle(scroller);
    const top = r.top + parseFloat(cs.paddingTop) - 4;
    const bottom = r.bottom - parseFloat(cs.paddingBottom) + 24;
    return { top, height: Math.max(80, bottom - top) };
  };
  const max = () => scroller.scrollHeight - scroller.clientHeight;

  function place() {
    const m = max();
    if (m <= 4) { bar.classList.remove('show'); return null; }
    const t = track();
    const th = Math.max(MIN_THUMB, t.height * scroller.clientHeight / scroller.scrollHeight);
    const y = (scroller.scrollTop / m) * (t.height - th);
    bar.style.top = `${t.top}px`;
    bar.style.height = `${t.height}px`;
    thumb.style.height = `${th}px`;
    thumb.style.transform = `translateY(${Math.max(0, Math.min(t.height - th, y))}px)`;
    thumb.setAttribute('aria-valuenow', String(Math.round(scroller.scrollTop / m * 100)));
    return { t, th };
  }

  function show() {
    if (!place()) return;
    bar.classList.add('show');
    clearTimeout(hideTimer);
    if (!drag) hideTimer = setTimeout(() => bar.classList.remove('show'), HIDE_MS);
  }

  // いま画面のいちばん上に見えている本の名前（本は上から順に並ぶので、半分ずつ探す）。
  // フォルダーの写真・コミケのサークルなどは、data-name（日付・名前・場所）を出す
  function topTitle() {
    const books = scroller.querySelectorAll('.book, [data-name]');
    if (!books.length) return '';
    const top = scroller.getBoundingClientRect().top + 8;
    let lo = 0, hi = books.length - 1;
    while (lo < hi) {
      const mid = (lo + hi) >> 1;
      if (books[mid].getBoundingClientRect().bottom < top) lo = mid + 1; else hi = mid;
    }
    return books[lo].dataset.name ?? books[lo].querySelector('.t')?.textContent ?? '';
  }

  scroller.addEventListener('scroll', () => {
    show();
    if (drag) {
      const text = topTitle();
      label.hidden = !text;
      label.textContent = text;
      const r = thumb.getBoundingClientRect();
      label.style.top = `${r.top + r.height / 2}px`;
    }
  }, { passive: true });
  window.addEventListener('resize', () => { if (bar.classList.contains('show')) place(); });

  thumb.addEventListener('pointerdown', (e) => {
    if (!bar.classList.contains('show')) return;
    e.preventDefault();
    e.stopPropagation();
    const g = place();
    if (!g) return;
    const thumbTop = thumb.getBoundingClientRect().top;
    drag = { offset: e.clientY - thumbTop };
    thumb.setPointerCapture(e.pointerId);
    bar.classList.add('drag');
    clearTimeout(hideTimer);
    navigator.vibrate?.(8);
  });
  thumb.addEventListener('pointermove', (e) => {
    if (!drag) return;
    e.preventDefault();
    const t = track();
    const th = thumb.getBoundingClientRect().height;
    const ratio = (e.clientY - drag.offset - t.top) / Math.max(1, t.height - th);
    scroller.scrollTop = Math.max(0, Math.min(1, ratio)) * max();
  });
  const end = () => {
    if (!drag) return;
    drag = null;
    bar.classList.remove('drag');
    label.hidden = true;
    show();
  };
  thumb.addEventListener('pointerup', end);
  thumb.addEventListener('pointercancel', end);
  thumb.addEventListener('lostpointercapture', end);
}
