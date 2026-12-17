// ゲームを遊ぶ準備（2026-12-17 ユーザー希望「PC や iPhone にソフトアプリがなければインストールを促すかインストールさせて」）。
// 映像・音・タップは Sunshine（PC）と Moonlight（スマホ）が受け持つ（ADR 0019）。PC に入っているかは PC に聞ける。
// スマホにアプリが入っているかは Web からは分からないので、いつも入れる先を出す。
import { desk, isTurn, newTurn, problem, ready, STARTING } from './desk.js';
import { icon } from './icons.js';
import { ask, esc, setScreen } from './main.js';

const STORES = { ios: ['App Store で開く', 'https://apps.apple.com/app/id1000551566'], android: ['Google Play で開く', 'https://play.google.com/store/apps/details?id=com.limelight'] };
const stores = () => (/Android/.test(navigator.userAgent) ? ['android'] : /iPhone|iPad|Macintosh/.test(navigator.userAgent) ? ['ios'] : ['ios', 'android']);

/** PC に Sunshine があるか。聞けなければ null（案内は出さない） */
export async function hasSunshine() { try { return (await desk('game-ready')).sunshine; } catch { return null; } }

export async function showGame() {
  const head = '<div class="top"><h1>ゲームを遊ぶ準備</h1></div>';
  if (!ready(head, showGame)) return;
  const t = newTurn();
  const el = setScreen(`${head}<p class="sub" style="margin:0 4px 16px;font-size:14px">PC で動かしたゲームの映像と音を、スマホに送って遊びます。はじめに 1 回だけ、次の準備をします。どちらも無料です。</p><div data-body><p class="note">PC に聞いています…</p></div>`);
  const body = el.querySelector('[data-body]');
  let html = null, watching = false;
  function draw(s) {
    const next = `<ol class="psteps">
      <li><h2>1. PC に Sunshine を入れる${s.sunshine ? `<span class="ok">${icon.check(16)}入っています</span>` : ''}</h2>
        ${s.sunshine ? '<p>PC の画面と音を送る用意ができています。</p>' : `<p>${s.installing ? '<b>PC に入れています。PC の画面に Windows の許可が出たら「はい」を押してください。</b>' : 'PC の画面と音を送るソフトです。途中で PC の画面に Windows の許可が出るので、PC の前で押してください。'}</p>
          ${s.problem ? `<p class="err" style="margin-top:8px">${esc(s.problem)}</p>` : ''}<button class="btn primary" data-act="install" ${s.installing ? 'disabled' : ''}>${s.installing ? '入れています…' : 'PC に Sunshine を入れる'}</button>`}</li>
      <li><h2>2. スマホに Moonlight を入れる</h2><p>PC の画面を受け取って、タップを PC に伝えるアプリです。</p>${stores().map((k) => `<a class="btn" href="${STORES[k][1]}" target="_blank" rel="noopener">${STORES[k][0]}</a>`).join(' ')}</li>
      <li><h2>3. 2 つをつなぐ（はじめの 1 回）</h2><p>PC の MediaShelf の「ツール › スマホから見る」の「スマホでゲームを遊ぶ」から Sunshine の設定を開き、名前とパスワードを決めます。Moonlight でこの PC を選ぶと 4 桁の数字が出るので、Sunshine の設定の「PIN」に入れます。</p></li>
      <li><h2>4. 遊ぶ</h2><p>ギャラリーでゲームを長押しして「PC で起動する」を押し、Moonlight で「Desktop」を開きます。Moonlight の設定の「Touch Mode」を「Touchscreen」にすると、タップした所がそのままクリックになります。</p></li></ol>`;
    if (next === html) return;
    body.innerHTML = html = next;
    body.querySelector('[data-act="install"]')?.addEventListener('click', async () => {
      if (await ask({ title: 'PC に Sunshine を入れますか？', body: 'LizardByte のオープンソースのソフト（GPL-3.0）を、Windows の winget で入れます。PC の画面で Windows の許可を押すまで、入りません。入れたあとは Windows と一緒に動き、PIN でつないだ機器だけが PC の画面を見られます。', ok: 'PC に入れる' }) !== 'ok') return;
      try { const r = await desk('game-install'); if (isTurn(t)) draw(r); } catch (e) { await ask({ title: '頼めませんでした', body: e.message, cancel: '閉じる' }); }
      watch();
    });
  }
  /** 入れ終わるまで、3 秒おきに聞く */
  async function watch() {
    if (watching) return;
    watching = true;
    for (let s = { installing: true }; s.installing;) {
      await new Promise((r) => setTimeout(r, 3000));
      if (!isTurn(t)) return;
      s = await desk('game-ready').catch(() => s);
      if (!isTurn(t)) return;
      if ('sunshine' in s) draw(s);
    }
    watching = false;
  }
  try {
    const s = await desk('game-ready', {}, { waiting: () => { if (isTurn(t)) body.innerHTML = STARTING; }, alive: () => isTurn(t) });
    if (!isTurn(t)) return;
    draw(s);
    if (s.installing) watch();
  } catch (e) {
    if (!isTurn(t)) return;
    body.innerHTML = problem(e.message);
    body.querySelector('[data-act="again"]').addEventListener('click', showGame);
  }
}
