// 画面の部品を読み込んでいる間に、PC につながるかを先に聞いておく（2026-12-29）。返事は js/api.js が最初の 1 回だけ使う。
// 部品（module）より先に動くよう、head で読むふつうのスクリプトにしている。
window.msgoMe = fetch('/api/me', { credentials: 'same-origin' });
window.msgoMe.catch(() => { /* つながらなければ、api.js が受け取ったときに扱う */ });
