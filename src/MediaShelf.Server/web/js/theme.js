// 画面の色（2026-12-17）：端末に合わせる（auto）・ライト（light）・ダーク（dark）。
// 描き始める前に決めないと一瞬明るく光るので、main.js（module）とは別に、head で先に読むふつうのスクリプトにしている。
(() => {
  const dark = matchMedia('(prefers-color-scheme: dark)');
  const read = () => { try { return JSON.parse(localStorage.getItem('msgo.theme')) ?? 'auto'; } catch { return 'auto'; } };
  const apply = () => {
    const on = read() === 'dark' || (read() === 'auto' && dark.matches);
    document.documentElement.dataset.theme = on ? 'dark' : 'light';
    document.querySelector('meta[name="theme-color"]')?.setAttribute('content', on ? '#101218' : '#F5F6F8');
  };
  dark.addEventListener('change', apply);
  window.addEventListener('msgo:theme', apply);
  apply();
})();
