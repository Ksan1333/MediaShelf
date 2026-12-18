// ゲームを遊ぶ準備（2026-12-17 ユーザー希望「PC や iPhone にソフトアプリがなければインストールを促すかインストールさせて」）。
// 映像・音・タップは Sunshine（PC）と Moonlight（スマホ）が受け持つ（ADR 0019）。PC に入っているかは PC に聞ける。
// スマホにアプリが入っているかは Web からは分からないので、いつも入れる先を出す。
import { desk, isTurn, newTurn, problem, ready, STARTING } from './desk.js';
import { icon } from './icons.js';
import { ask, esc, setScreen } from './main.js';
import { store } from './api.js';

const STORES = { ios: ['App Store で開く', 'https://apps.apple.com/app/id1000551566'], android: ['Google Play で開く', 'https://play.google.com/store/apps/details?id=com.limelight'] };
const stores = () => (/Android/.test(navigator.userAgent) ? ['android'] : /iPhone|iPad|Macintosh/.test(navigator.userAgent) ? ['ios'] : ['ios', 'android']);

// ---------- Moonlight を開く ----------
// iPhone の Moonlight は、ほかのアプリから開く入口（URL スキーム）を持たない（moonlight-ios の Limelight-Info.plist に CFBundleURLTypes がない。2026-12-18 確認）。
// そこで、iPhone の「ショートカット」に「Moonlight を開く」を 1 回だけ作ってもらい、shortcuts:// でそれを呼ぶ。Android は intent で直接開く。
// ショートカットは名前が 1 文字でも違うと開けない（2026-12-18 ユーザー指摘「ショートカット"Moonlightを開く"が見つかりませんでした」：
// 前は「Moonlight を開く」と空白を入れていた）。空白のない名前にし、準備の画面で作った名前に合わせられるようにする
const shortcutName = () => store.get('moonlight.name', 'Moonlightを開く');
const shortcutHow = () => `iPhone の「ショートカット」App で、＋ →「アクションを追加」→「App を開く」を選び、App に Moonlight を選びます。名前を「${shortcutName()}」にして保存します（1 回だけ。名前は 1 文字でも違うと開けません）。`;
const isAndroid = () => /Android/.test(navigator.userAgent);

/** Moonlight を開く（押したときに呼ぶ。iPhone で、まだショートカットを作っていなければ作り方を出す） */
export async function openMoonlight() {
  if (isAndroid()) { location.href = 'intent:#Intent;action=android.intent.action.MAIN;category=android.intent.category.LAUNCHER;package=com.limelight;end'; return; }
  if (!store.get('moonlight.shortcut', false)) {
    if (await ask({ title: 'Moonlight をここから開く準備', body: shortcutHow(), ok: '作った。開く', cancel: 'あとで' }) !== 'ok') return;
    store.set('moonlight.shortcut', true);
  }
  location.href = `shortcuts://run-shortcut?name=${encodeURIComponent(shortcutName())}`;
}

/** PC に Sunshine があるか。聞けなければ null（案内は出さない） */
export async function hasSunshine() { try { return (await desk('game-ready')).sunshine; } catch { return null; } }

/** PC にゲームパッドの部品（ViGEmBus）があるか。聞けなければ null */
export async function hasPad() { try { return (await desk('game-ready')).pad; } catch { return null; } }

export async function showGame() {
  const head = '<div class="top"><h1>ゲームを遊ぶ準備</h1></div>';
  if (!ready(head, showGame)) return;
  const t = newTurn();
  const el = setScreen(`${head}<p class="sub" style="margin:0 4px 16px;font-size:14px">PC で動かしたゲームの映像と音を、スマホに送って遊びます。はじめに 1 回だけ、次の準備をします。どれも無料です。</p><div data-body><p class="note">PC に聞いています…</p></div>`);
  const body = el.querySelector('[data-body]');
  let html = null, watching = false;
  function draw(s) {
    const next = `<ol class="psteps">
      <li><h2>1. PC に Sunshine を入れる${s.sunshine ? `<span class="ok">${icon.check(16)}入っています</span>` : ''}</h2>
        ${s.sunshine ? '<p>PC の画面と音を送る用意ができています。</p>' : `<p>${s.installing ? '<b>PC に入れています。PC の画面に Windows の許可が出たら「はい」を押してください。</b>' : 'PC の画面と音を送るソフトです。途中で PC の画面に Windows の許可が出るので、PC の前で押してください。'}</p>
          ${s.problem ? `<p class="err" style="margin-top:8px">${esc(s.problem)}</p>` : ''}<button class="btn primary" data-act="install" ${s.installing ? 'disabled' : ''}>${s.installing ? '入れています…' : 'PC に Sunshine を入れる'}</button>`}</li>
      <li><h2>2. PC にゲームパッドの部品を入れる${s.pad ? `<span class="ok">${icon.check(16)}入っています</span>` : ''}</h2>
        ${s.pad ? '<p>Moonlight の画面のボタンやコントローラーが、PC のゲームに届きます。</p>' : `<p>${s.padInstalling ? '<b>PC に入れています。PC の画面に Windows の許可が出たら「はい」を押してください。</b>' : 'Moonlight の画面のボタンやコントローラーを、PC のゲームパッドとして伝える部品（ViGEmBus）です。これがないと、ボタンが効きません。途中で PC の画面に Windows の許可が出ます。'}</p>
          ${s.padProblem ? `<p class="err" style="margin-top:8px">${esc(s.padProblem)}</p>` : ''}<button class="btn primary" data-act="pad" ${s.padInstalling ? 'disabled' : ''}>${s.padInstalling ? '入れています…' : 'PC にゲームパッドの部品を入れる'}</button>`}</li>
      <li><h2>3. スマホに Moonlight を入れる</h2><p>PC の画面を受け取って、タップを PC に伝えるアプリです。</p>${stores().map((k) => `<a class="btn" href="${STORES[k][1]}" target="_blank" rel="noopener">${STORES[k][0]}</a>`).join(' ')}</li>
      <li><h2>4. 2 つをつなぐ（はじめの 1 回）</h2><p>PC の MediaShelf の「ツール › スマホから見る」の「スマホでゲームを遊ぶ」から Sunshine の設定を開き、名前とパスワードを決めます。Moonlight でこの PC を選ぶと 4 桁の数字が出るので、Sunshine の設定の「PIN」に入れます。PC の画面が 2 枚あるときは、Moonlight に映るのは主の画面です（Go から起動したゲームの窓は、主の画面へ移します）。</p></li>
      <li><h2>5. Go から Moonlight を開けるようにする${isAndroid() ? '' : '（iPhone）'}</h2><p>${isAndroid() ? 'Android では、そのまま開けます。' : esc(shortcutHow())}</p>
        ${isAndroid() ? '' : `<label class="sub" style="display:block;margin:8px 0 4px;font-size:13px">作ったショートカットの名前</label>
          <input class="plain-input" data-act="name" value="${esc(shortcutName())}" autocomplete="off" autocapitalize="off" spellcheck="false" style="display:block;width:100%;margin-bottom:8px">
          <button class="btn" data-act="shortcut">${store.get('moonlight.shortcut', false) ? 'ショートカットで Moonlight を開いてみる' : '作った。開いてみる'}</button>`}</li>
      <li><h2>6. 遊ぶ</h2><p>ギャラリーでゲームを押して「PC で起動する」を押します。PC で窓が出たら知らせるので、「Moonlight を開く」から「Desktop」を開きます。ボタンは Moonlight の設定の「On-Screen Controls」を「Full」にすると画面に出ます（キーボードは 3 本の指で画面を押すと出ます）。「Touch Mode」を「Touchscreen」にすると、タップした所がそのままクリックになります。</p></li></ol>`;
    if (next === html) return;
    body.innerHTML = html = next;
    body.querySelector('[data-act="name"]')?.addEventListener('change', (e) => { const v = e.target.value.trim(); if (v) store.set('moonlight.name', v); else e.target.value = shortcutName(); });
    body.querySelector('[data-act="shortcut"]')?.addEventListener('click', () => {
      const v = body.querySelector('[data-act="name"]')?.value.trim();
      if (v) store.set('moonlight.name', v);
      store.set('moonlight.shortcut', true);
      openMoonlight();
    });
    body.querySelector('[data-act="install"]')?.addEventListener('click', async () => {
      if (await ask({ title: 'PC に Sunshine を入れますか？', body: 'LizardByte のオープンソースのソフト（GPL-3.0）を、Windows の winget で入れます。PC の画面で Windows の許可を押すまで、入りません。入れたあとは Windows と一緒に動き、PIN でつないだ機器だけが PC の画面を見られます。', ok: 'PC に入れる' }) !== 'ok') return;
      try { const r = await desk('game-install'); if (isTurn(t)) draw(r); } catch (e) { await ask({ title: '頼めませんでした', body: e.message, cancel: '閉じる' }); }
      watch();
    });
    body.querySelector('[data-act="pad"]')?.addEventListener('click', async () => {
      if (await ask({ title: 'PC にゲームパッドの部品を入れますか？', body: 'ViGEmBus（オープンソースのドライバー。BSD-3-Clause）を、Windows の winget で入れます。PC の画面で Windows の許可を押すまで、入りません。入れたあと、ボタンが効かなければ PC を再起動してください。', ok: 'PC に入れる' }) !== 'ok') return;
      try { const r = await desk('game-pad-install'); if (isTurn(t)) draw(r); } catch (e) { await ask({ title: '頼めませんでした', body: e.message, cancel: '閉じる' }); }
      watch();
    });
  }
  /** 入れ終わるまで、3 秒おきに聞く */
  async function watch() {
    if (watching) return;
    watching = true;
    for (let s = { installing: true }; s.installing || s.padInstalling;) {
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
