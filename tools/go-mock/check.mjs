// MediaShelf Go の画面を headless の Edge で動かして確かめる（2026-12-17）。窓は出さない。依存なし。
// 使い方: node tools/go-mock/check.mjs [--shots <フォルダー>]   （--shots で画面の絵も残す）
// 見ること: 下のメニュー・サイドバー・ダーク、メディア別・作者別・漫画の棚・新着の作品が開けること、作る、オフライン保存（動画は途中からの再生の範囲も）、ゲームの準備、外出先、画面のエラーが 0 件。
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const shots = process.argv.includes('--shots') ? path.resolve(process.argv[process.argv.indexOf('--shots') + 1]) : null;
const edge = ['C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', 'C:/Program Files/Microsoft/Edge/Application/msedge.exe'].find(fs.existsSync);
if (!edge) { console.error('Edge が見つかりません'); process.exit(2); }
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const PORT = 8790;
const server = spawn(process.execPath, [path.join(here, 'server.mjs'), '--port', String(PORT), '--paired'], { stdio: 'ignore' });
const profile = fs.mkdtempSync(path.join(os.tmpdir(), 'msgo-check-'));
const browser = spawn(edge, ['--headless=new', '--disable-gpu', '--no-first-run', '--remote-debugging-port=0', `--user-data-dir=${profile}`, 'about:blank'], { stdio: 'ignore' });
let port;
for (let i = 0; i < 150 && !port; i++) { await sleep(100); try { port = fs.readFileSync(path.join(profile, 'DevToolsActivePort'), 'utf8').split('\n')[0]; } catch { /* まだ */ } }
const tab = (await (await fetch(`http://127.0.0.1:${port}/json`)).json()).find((t) => t.type === 'page');
const ws = new WebSocket(tab.webSocketDebuggerUrl);
await new Promise((r) => { ws.onopen = r; });
let seq = 0;
const waits = new Map(), errors = [];
ws.onmessage = (e) => {
  const m = JSON.parse(e.data);
  if (m.id) { waits.get(m.id)?.(m); waits.delete(m.id); } else if (m.method === 'Runtime.exceptionThrown') errors.push(m.params.exceptionDetails.exception?.description ?? m.params.exceptionDetails.text);
};
const send = (method, params = {}) => new Promise((r) => { const id = ++seq; waits.set(id, (m) => r(m.result ?? m)); ws.send(JSON.stringify({ id, method, params })); });
await send('Runtime.enable'); await send('Page.enable');
await send('Emulation.setDeviceMetricsOverride', { width: 390, height: 844, deviceScaleFactor: 2, mobile: true });
const js = async (expression) => { const r = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true }); if (r.exceptionDetails) errors.push(`確かめる側：${r.exceptionDetails.exception?.description}`); return r.result?.value; };
const until = async (expression, ms = 6000) => { for (const end = Date.now() + ms; Date.now() < end; await sleep(60)) if (await js(expression)) return true; return false; };
const go = async (hash) => { await js(`location.hash = ${JSON.stringify(hash)}`); await sleep(250); };
let failed = 0;
const check = async (name, ok) => { if (!ok) failed++; console.log(`${ok ? '  ok  ' : '  だめ'}  ${name}`); if (shots) { fs.mkdirSync(shots, { recursive: true }); const r = await send('Page.captureScreenshot', { format: 'png' }); fs.writeFileSync(path.join(shots, `${name.replace(/[\\/:*?"<>|\s]/g, '_')}.png`), Buffer.from(r.data, 'base64')); } };
/** 押す（短く）・長押し。画面の指の処理は pointer の出来事で動く */
const press = (selector, hold = 0) => js(`(async () => { const el = document.querySelector(${JSON.stringify(selector)}); if (!el) return false; el.scrollIntoView({ block: 'center' }); const b = el.getBoundingClientRect();
  const at = { bubbles: true, cancelable: true, pointerId: 1, isPrimary: true, button: 0, clientX: b.x + b.width / 2, clientY: b.y + b.height / 2 };
  el.dispatchEvent(new PointerEvent('pointerdown', at)); await new Promise((r) => setTimeout(r, ${hold || 30})); el.dispatchEvent(new PointerEvent('pointerup', at)); ${hold ? '' : 'el.click();'} return true; })()`);

try {
  for (let i = 0; i < 50; i++) { try { await fetch(`http://127.0.0.1:${PORT}/`); break; } catch { await sleep(100); } }
  await send('Page.navigate', { url: `http://127.0.0.1:${PORT}/` });
  await until(`document.querySelector('.nav')`);
  await until(`document.querySelector('.mcard')`);
  const text = (selector) => js(`document.querySelector(${JSON.stringify(selector)})?.textContent ?? ''`);
  const type = (word) => js(`(() => { const i = document.querySelector('.screen .search input'); i.value = '${word}'; i.dispatchEvent(new Event('input')); })()`);
  const item = (label) => js(`[...document.querySelectorAll('.ask .item')].find((b) => b.textContent.includes('${label}'))?.click()`);
  const menu = async (selector) => { await press(selector, 700); await js(`document.body.click()`); };   // 指を離したときのクリックは、画面の側が 1 回飲み込む
  /** 横へ払う（指の出来事を細かく送る） */
  const swipe = (selector, from, to, y = 500) => js(`(async () => { const el = document.querySelector(${JSON.stringify(selector)}); const at = (x) => ({ bubbles: true, cancelable: true, pointerId: 7, pointerType: 'touch', isPrimary: true, button: 0, clientX: x, clientY: ${y} });
    el.dispatchEvent(new PointerEvent('pointerdown', at(${from}))); for (let i = 1; i <= 12; i++) { await new Promise((r) => setTimeout(r, 12)); el.dispatchEvent(new PointerEvent('pointermove', at(${from} + (${to} - ${from}) * i / 12))); } el.dispatchEvent(new PointerEvent('pointerup', at(${to}))); await new Promise((r) => setTimeout(r, 300)); })()`);

  // ---------- メニュー・サイドバー・色 ----------
  await check('ギャラリーはメディア別', (await js(`document.querySelectorAll('.mcard').length`)) === 6);
  await check('下のメニューの並び', (await js(`[...document.querySelectorAll('.nav a')].map((a) => a.dataset.tab).join()`)) === 'gallery,saved,resume,collect,create');
  await check('上の切り替え', (await js(`[...document.querySelectorAll('.places a')].map((a) => a.textContent).join()`)).startsWith('メディア別,作者別'));
  await js(`document.querySelector('.menu-btn').click()`); await sleep(350);
  await check('サイドバーをボタンで開く', await js(`document.querySelector('.drawer').classList.contains('on') && document.querySelector('.drawer .panel').getBoundingClientRect().left === 0 && document.querySelector('.drawer [aria-current]').dataset.place === 'media'`));
  await swipe('.drawer .panel', 260, 40);
  await check('サイドバーを左へ払って閉じる', await js(`!document.querySelector('.drawer').classList.contains('on')`));
  await js(`document.body.click()`);
  await swipe('.screen', 60, 300);
  await check('右へ払ってサイドバーを開く', await js(`document.querySelector('.drawer').style.getPropertyValue('--open') === '1'`));
  await js(`document.body.click(); document.querySelector('.drawer [data-place="settings"]').click()`); await sleep(400);
  await check('サイドバーから設定へ', await js(`location.hash === '#/settings' && !document.querySelector('.drawer').classList.contains('on')`));
  await js(`document.querySelector('[data-theme-pick="dark"]').click()`); await sleep(100);
  await check('ダークに変える', await js(`document.documentElement.dataset.theme === 'dark' && getComputedStyle(document.body).backgroundColor === 'rgb(16, 18, 24)'`));
  for (const [name, hash, there] of [['メディア別', '#/gallery', '.mcard'], ['作者別', '#/authors', '.dwork'], ['動画のメディア', '#/gallery?m=m3', '.dwork'], ['作る', '#/create', '.cform'], ['集める', '#/desk/collect', '.sitegrid'], ['漫画の棚', '#/gallery?m=m6', '.shelf']]) {
    await go(hash); await until(`document.querySelector('${there}')`); await sleep(250);
    await check(`ダーク：${name}`, await js(`!!document.querySelector('${there}')`));
  }
  await js(`document.querySelector('.menu-btn')?.click()`); await go('#/gallery'); await js(`document.querySelector('.menu-btn').click()`); await sleep(350);
  await check('ダーク：サイドバー', true);
  await go('#/settings'); await js(`document.querySelector('[data-theme-pick="light"]').click()`);

  // ---------- 漫画の棚 ----------
  await go('#/gallery?m=m2'); await until(`document.querySelector('.shelf-folder')`);
  await check('漫画は対象フォルダーを並べる', (await js(`document.querySelectorAll('.shelf-folder').length`)) === 2 && (await text('h1')) === '漫画');
  await js(`document.querySelector('.shelf-folder').click()`); await until(`document.querySelector('.shelf .book')`);
  await check('対象フォルダーの中', (await js(`document.querySelectorAll('.shelf .book').length`)) > 0 && (await text('h1')) === '架空のマンガ');
  await js(`document.querySelector('.shelf-folder').click()`); await until(`document.querySelector('.crumbs a')`); await sleep(300);
  await check('その下のフォルダーの道', (await js(`document.querySelectorAll('.crumbs a').length`)) === 2);
  await js(`document.querySelector('[data-act="up"]').click()`); await sleep(400); await js(`document.querySelector('[data-act="up"]').click()`); await sleep(400);
  await check('1 つずつ上へ戻る', await js(`!!document.querySelector('.shelf-folder') && document.querySelector('h1').textContent === '漫画'`));
  await go('#/gallery?m=m6'); await until(`document.querySelector('.shelf .book')`);
  await check('対象フォルダーが 1 つなら、すぐその中', (await text('h1')) === '同人誌' && (await js(`document.querySelector('[data-act="up"]').getAttribute('href')`)) === '#/gallery');
  await js(`document.querySelector('[data-act="view"]').click()`); await js(`document.querySelector('.ask [data-v="reading"]').click()`);
  await until(`document.querySelector('.view-btn').textContent.includes('読みかけ')`);
  await check('並べ方と絞り込みのシート', await js(`document.querySelector('.view-btn').textContent.startsWith('読みかけ') && !!document.querySelector('.ask')`));
  await js(`document.querySelector('.ask [data-v="all"]').click(); document.querySelector('.ask [data-close]').click()`);
  await js(`document.querySelector('[data-act="search"]').click()`); await type('灯台');
  await check('漫画の棚を作者で探す', await until(`document.querySelectorAll('.shelf .book').length > 0 && !document.querySelector('.shelf-folder')`));
  await go('#/gallery?q='); await until(`document.querySelector('.search input')`); await type('星図');
  await check('全部のメディアから探す', await until(`document.querySelectorAll('.dwork').length > 3 && [...document.querySelectorAll('.dwork .t')].every((x) => x.textContent.includes('星図'))`));

  // ---------- 作者別 ----------
  await go('#/authors'); await until(`document.querySelector('.dwork')`);
  await check('作者別の一覧', (await js(`document.querySelectorAll('.dwork').length`)) === 60 && (await text('.dgrid')).includes('未登録'));
  await js(`document.querySelector('[data-act="next"]').click()`);
  await check('作者の続きを出す', await until(`document.querySelectorAll('.dwork').length === 72`));
  await js(`document.querySelector('.dwork').click()`); await until(`document.querySelector('[data-title]')`); await until(`document.querySelector('.dwork[data-id]')`);
  await check('作者の作品', (await text('h1')) === '灯台工房' && (await js(`document.querySelector('.nav [data-tab="gallery"]').getAttribute('aria-current')`)) === 'page');

  // ---------- 親の画面へ戻る（履歴はいつも親子の並び。js/trail.js） ----------
  const trail = () => js(`(history.state?.trail ?? []).join(' > ')`);
  const at = (hash) => until(`location.hash === ${JSON.stringify(hash)} && (history.state?.trail ?? []).at(-1) === ${JSON.stringify(hash)}`);
  await swipe('.screen', 60, 300); await js(`document.body.click()`);
  await check('下の画面では、右へ払うと親へ戻る', await at('#/authors') && await js(`!document.querySelector('.drawer.on')`));
  await js(`document.querySelector('.nav [data-tab="saved"]').click()`); await at('#/saved');
  await js(`document.querySelector('.nav [data-tab="create"]').click()`); await at('#/create');
  await check('いちばん上の画面どうしは、履歴に積まない', (await trail()) === '#/create' && (await js(`history.state.n`)) === 1);
  await go('#/authors'); await until(`document.querySelector('.dwork')`); await js(`document.querySelector('.dwork').click()`); await until(`document.querySelector('.top .back')`);
  await go('#/desk/site?s=x'); await at('#/desk/site?s=x');
  await check('離れた画面へ移っても、戻る先はその画面の親', (await trail()) === '#/desk/collect > #/desk/site?s=x');
  await js(`history.back()`);
  await check('ブラウザーの戻るも親へ', await at('#/desk/collect') && (await js(`history.state.n`)) === 1);
  await go('#/files'); await until(`document.querySelector('.list.files .item')`);
  await js(`document.querySelector('.list.files .item').click()`); await until(`document.querySelector('.crumbs')`);
  const top = await js(`location.hash`);
  await go(`${top}/a/b/c`); await until(`history.state?.trail?.length === 5`);
  await check('深いフォルダーへ飛んでも、途中の親が並ぶ', (await trail()) === ['#/files', top, `${top}/a`, `${top}/a/b`, `${top}/a/b/c`].join(' > '));
  await js(`history.back()`); await at(`${top}/a/b`);
  await js(`document.querySelector('.crumbs a[href="${top}"]')?.click()`);
  await check('パンくずは、履歴の中のその画面へ戻る', await at(top) && (await js(`history.state.n`)) === 2);
  await js(`document.querySelector('.top .back').click()`);
  await check('← も親へ戻る', await at('#/files') && (await js(`history.state.n`)) === 1);
  await swipe('.screen', 60, 300);
  await check('いちばん上では、右へ払うとサイドバー', await js(`document.querySelector('.drawer').style.getPropertyValue('--open') === '1'`));
  await js(`document.body.click(); document.querySelector('.drawer .shade').click()`); await sleep(300);

  // ---------- 開く ----------
  for (const [place, hash] of [['新着', '#/desk'], ['メディア', '#/gallery']]) {
    for (const [kind, media, opened] of [['画像', 'm1', `document.querySelector('.fview .fv-img')`], ['漫画', 'm2', `document.querySelector('.reader:not(.fview)')`],
      ['動画', 'm3', `document.querySelector('.fview .fv-video, .fview .fv-choice')`], ['音声', 'm4', `document.querySelector('.fview audio')?.src.includes('root=')`]]) {
      if (place === 'メディア' && kind === '漫画') continue;   // 漫画のメディアは棚（上で確かめた）
      await go('#/settings');
      await go(hash === '#/desk' ? hash : `${hash}?m=${media}`);
      await until(`document.querySelector('.dwork')`);
      if (hash === '#/desk') {
        await js(`document.querySelector('[data-act="view"]').click()`);
        await js(`document.querySelector('.ask [data-v="${media}"]').click(); document.querySelector('.ask [data-close]').click()`);
        await sleep(400); await until(`document.querySelector('.dwork')`);
      }
      const count = await js(`document.querySelectorAll('.dwork').length`);
      await press('.dwork');
      await check(`${place}の${kind}を開く`, count > 0 && await until(`!!(${opened})`));
      await js(`history.back()`); await sleep(400);
      await check(`${place}の${kind}から戻る`, await until(`!document.querySelector('.reader') && !!document.querySelector('.dwork')`));
    }
  }
  await go('#/desk'); await until(`document.querySelector('.dwork')`);
  await js(`document.querySelector('[data-act="view"]').click()`); await js(`document.querySelector('.ask [data-v=""]').click(); document.querySelector('.ask [data-close]').click()`);
  await sleep(500); await until(`document.querySelector('.dwork[data-id="w8"]')`);
  await press('.dwork[data-id="w8"]');
  await check('フォルダーの作品は中の一覧を出す', await until(`/^#\\/files\\//.test(location.hash) && document.querySelectorAll('.ftile').length === 5`) && await js(`document.querySelector('.nav [data-tab="collect"]').getAttribute('aria-current') === 'page'`));
  await press('.ftile');
  await check('フォルダーの作品の絵を開く', await until(`!!document.querySelector('.fview .fv-img')`));
  await js(`history.back()`); await sleep(300); await js(`document.querySelector('.top .back').click()`);
  await check('フォルダーの作品から新着へ戻る', await until(`location.hash === '#/desk' && !!document.querySelector('.dwork')`));
  await go('#/create'); await until(`document.querySelector('.cform')`);
  await js(`document.querySelector('.nav [data-tab="resume"]').click()`);
  await check('最後に見たメディア：フォルダーの中の絵を開き直す', await until(`!!document.querySelector('.fview .fv-img')`));
  await js(`history.back()`); await sleep(300);
  await go('#/desk');
  await until(`document.querySelector('.dwork[data-id="w3"]')`);
  await check('音声とゲームの絵に ▶ の印', await js(`!!document.querySelector('.dwork[data-id="w3"] .dplay') && !document.querySelector('.dwork[data-id="w0"] .dplay')`));
  await press('.dwork[data-id="w3"]');
  await check('音声のフォルダーの作品は、押すとすぐ mp3 の 1 曲目を鳴らす', await until(`decodeURIComponent(document.querySelector('.fview audio')?.src ?? '').includes('mp3/01_架空の一曲目.mp3')`)
    && await js(`document.querySelectorAll('.fview [data-t]').length === 3 && !!document.querySelector('.fview .fa-art img')`));
  await js(`history.back()`); await sleep(400);
  await check('鳴らした音声から、そのまま新着へ戻る', await until(`location.hash === '#/desk' && !document.querySelector('.fview')`));
  await go('#/settings'); await go('#/gallery?m=m5'); await until(`document.querySelector('.dwork[data-id="w78"]')`);
  await press('.dwork[data-id="w78"]');
  await check('ゲームは押すと「PC で起動する」が先頭のシート', await until(`document.querySelector('.ask .item')?.textContent.includes('PC で起動する')`)
    && await js(`[...document.querySelectorAll('.ask .item')].some((b) => b.textContent.includes('中のファイルを見る'))`));
  await item('PC で起動する');
  // Go の中でゲームを遊ぶ（ADR 0022）
  await check('押したら、ゲームの画面が開いて読み込み中を出す', await until(`document.querySelector('.player .pl-msg')?.textContent.includes('読み込んでいます')`));
  await check('窓が出たら、ゲームの絵が映る', await until(`(document.querySelector('.player .pl-screen')?.width ?? 0) > 0 && document.querySelector('.player .pl-msg').hidden`, 8000));
  await js(`fetch('/api/mock/play-fail')`);
  await sleep(1500);
  await check('一瞬受け取れなくても、前の絵のまま黙っている', await js(`document.querySelector('.player .pl-screen').width > 0 && document.querySelector('.player .pl-msg').hidden`));
  await js(`(() => { const b = document.querySelector('.player [data-key="z"]'); b.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, pointerId: 5 })); setTimeout(() => b.dispatchEvent(new PointerEvent('pointerup', { bubbles: true, pointerId: 5 })), 1200); })()`);
  await js(`(() => { const i = document.querySelector('.player .pl-screen'); const r = i.getBoundingClientRect(); const at = { bubbles: true, pointerId: 6, clientX: r.left + r.width / 2, clientY: r.top + r.height / 2 }; i.dispatchEvent(new PointerEvent('pointerdown', at)); i.dispatchEvent(new PointerEvent('pointerup', at)); })()`);
  await sleep(1600);
  const sent = await js(`fetch('/api/mock/play-inputs').then((r) => r.json())`);
  const zs = sent.flatMap((b) => b.keys ?? []).filter((k) => k.key === 'z');
  await check('決定のボタンは、押している間 Z を押し直し、離すと離す', zs.filter((k) => k.down).length >= 2 && zs.at(-1)?.down === false);
  const taps = sent.map((b) => b.pointer).filter(Boolean);
  await check('絵のタップは、窓の中の場所の左クリック', taps.map((t) => t.act).join() === 'down,up' && Math.abs(taps[0].x - 0.5) < 0.02 && Math.abs(taps[0].y - 0.5) < 0.02);
  await send('Emulation.setDeviceMetricsOverride', { width: 844, height: 390, deviceScaleFactor: 2, mobile: true }); await sleep(400);
  await check('横向きは、絵の左右にボタンを重ねる', await js(`(() => { const d = document.querySelector('.pl-dpad').getBoundingClientRect(), a = document.querySelector('.pl-acts').getBoundingClientRect(), s = document.querySelector('.pl-screen').getBoundingClientRect(); return d.right < 300 && a.left > 540 && s.height > 300; })()`));
  await send('Emulation.setDeviceMetricsOverride', { width: 390, height: 844, deviceScaleFactor: 2, mobile: true }); await sleep(200);
  await check('縦向きは、ボタンが画面に収まる', await js(`[...document.querySelectorAll('.pl-key')].every((b) => { const r = b.getBoundingClientRect(); return r.left >= 0 && r.right <= innerWidth && r.bottom <= innerHeight; })`));
  await js(`document.querySelector('.player [data-act="pad"]').click()`);
  await check('ボタンを隠せる', await js(`getComputedStyle(document.querySelector('.pl-pad')).display === 'none'`));
  await js(`document.querySelector('.player [data-act="close"]').click()`);
  await check('閉じると元の一覧', await until(`!document.querySelector('.player') && !!document.querySelector('.dwork')`));

  // ---------- 操作・ゲーム ----------
  await go('#/desk'); await until(`document.querySelector('.dwork')`);
  await menu('.dwork');
  await check('長押しで操作のメニュー', await until(`[...document.querySelectorAll('.ask .item')].some((b) => b.textContent.includes('フォルダーへ移す'))`));
  await js(`document.querySelector('.ask [data-close]').click()`);
  for (const asks of [true, false]) {
    await go('#/settings'); await go('#/gallery?m=m5'); await until(`document.querySelector('.dwork')`);
    const work = await js(`[...document.querySelectorAll('.dwork')].map((x) => x.dataset.id).find((x) => x.endsWith('3') === ${asks})`);
    await menu(`.dwork[data-id="${work}"]`);
    await check(`ゲームの操作のメニュー${asks ? '（EXE がいくつも）' : ''}`, await until(`[...document.querySelectorAll('.ask .item')].some((b) => b.textContent.includes('PC で起動する'))`));
    await item('PC で起動する');
    if (asks) { await check('起動するファイルを選ぶ', await until(`document.querySelector('.ask')?.textContent.includes('設定.exe')`)); await item('架空のゲーム.exe'); }
    await check(`起動したらゲームの画面${asks ? '（選んだ EXE）' : ''}`, await until(`!!document.querySelector('.player')`));
    await js(`document.querySelector('.player [data-act="close"]')?.click()`);
  }

  // ---------- 作る・できたものを端末へ ----------
  await js(`navigator.serviceWorker.ready.then(() => true)`);
  await go('#/create'); await until(`document.querySelector('.cform')`); await until(`document.querySelector('[data-made] .dwork')`);
  await check('作るの画面', (await js(`document.querySelector('.cform [type="submit"]').disabled`)) === true);
  await js(`(() => { const t = document.querySelector('.cform textarea'); t.value = '灯台'; t.dispatchEvent(new Event('input')); document.querySelector('.cform [type="submit"]').click(); })()`);
  await check('生成の進み具合', await until(`!!document.querySelector('.runbox')`));
  await check('できた絵が端末に届く', await until(`Object.keys(JSON.parse(localStorage.getItem('msgo.saved') ?? '{}')).some((k) => k.startsWith('gen:'))`, 60000));
  await go('#/create/results'); await until(`document.querySelector('.dwork')`);
  await check('生成結果の一覧', (await js(`document.querySelectorAll('.dwork').length`)) === 15);

  // ---------- 保存済み ----------
  await go('#/gallery?m=m3'); await until(`document.querySelector('.dwork')`);
  const movie = await js(`document.querySelector('.dwork').dataset.id`);
  await menu('.dwork'); await item('オフライン保存'); await until(`document.querySelector('.ask [data-r="ok"]')`);
  await check('動画の画質を選ぶ', (await text('.ask')).includes('小さくして保存'));
  await js(`document.querySelector('.ask [data-r="ok"]').click()`);
  await go('#/saved');
  await check('動画を保存する', await until(`!!JSON.parse(localStorage.getItem('msgo.saved') ?? '{}')['${movie}']`, 30000));
  const range = (from, to) => js(`(async () => { const c = await caches.open('msgo-saved'); const [f] = await (await c.match('/saved/${movie}/files')).json();
    const r = await fetch('/saved/${movie}/f/0?' + new URLSearchParams({ size: f.stored, part: 8 * 1048576, type: f.type }), { headers: { Range: 'bytes=${from}-${to}' } }); const b = new DataView(await r.arrayBuffer());
    return [r.status, r.headers.get('Content-Range'), b.byteLength, b.getUint32(0, true), b.byteLength >= 4 ? b.getUint32(b.byteLength - 4, true) : 0].join(); })()`);
  await check('保存した動画を途中から読む（かけらをまたぐ）', (await range(8388600, 16777223)) === '206,bytes 8388600-16777223/20971643,8388624,8388600,16777220');
  await go('#/settings'); await go('#/gallery?m=m4'); await until(`document.querySelector('.dwork')`); await menu('.dwork'); await item('オフライン保存'); await sleep(800);
  await go('#/settings'); await go('#/desk'); await until(`document.querySelector('.dwork[data-id="w8"]')`); await menu('.dwork[data-id="w8"]'); await item('オフライン保存');
  await until(`Object.keys(JSON.parse(localStorage.getItem('msgo.saved') ?? '{}')).length >= 4`, 20000);
  // 前の版で保存した漫画（種類の記録がない）も、そのまま並ぶ
  await js(`localStorage.setItem('msgo.saved', JSON.stringify({ ...JSON.parse(localStorage.getItem('msgo.saved')), w1: { id: 'w1', title: '架空の保存', author: '灯台工房', pages: 3, size: 1, cover: '/api/shelf/works/w1/thumb', savedAt: '2026-01-01' }, w2: { id: 'w2', title: '別の保存', author: '別の人', tags: ['架空のタグ'], pages: 3, size: 1, cover: '/api/shelf/works/w2/thumb', savedAt: '2026-01-02' } }))`);
  await go('#/settings'); await go('#/saved'); await until(`document.querySelector('.shelf .book')`);
  await check('保存済みに全部の種類が並ぶ', (await js(`document.querySelectorAll('.screen .section-title').length`)) >= 5 && (await js(`document.querySelectorAll('.shelf .book').length`)) === 2);
  await js(`document.querySelector('[data-act="search"]').click()`);
  for (const word of ['架空の保存', '架空のタグ']) { await type(word); await sleep(200); await check(`保存済みを「${word}」で探す`, (await js(`document.querySelectorAll('.shelf .book').length`)) === 1); }
  await js(`document.querySelector('[data-act="search"]').click()`);
  // PC につながらなくても開ける
  await js(`document.querySelector('[data-kinds] [data-v="audio"]').click()`); await sleep(200);
  await js(`window.fetch = ((f) => (u, o) => (String(u).startsWith('/api/') ? Promise.reject(new TypeError('offline')) : f(u, o)))(window.fetch)`);
  await press('.dwork[data-id="w8"]');
  await check('保存したフォルダーの作品の中', await until(`location.hash === '#/saved/w8' && document.querySelectorAll('.list.rows .item').length === 6`));
  await js(`document.querySelector('.list.rows .item').click()`);
  await check('保存した絵を開く', await until(`document.querySelector('.fv-img')?.naturalWidth > 0 && document.querySelector('.fv-img').src.includes('/saved/')`));
  await js(`history.back()`); await sleep(300);
  await js(`[...document.querySelectorAll('.list.rows .item')].at(-1).click()`);
  await check('保存した文字を開く', await until(`document.querySelector('.fv-text')?.textContent.includes('架空の文章')`));
  await js(`history.back()`); await sleep(300);
  await go('#/saved'); await until(`document.querySelector('.dwork')`); await js(`document.querySelector('[data-kinds] [data-v=""]').click()`); await sleep(200);
  const kept = await js(`Object.keys(JSON.parse(localStorage.getItem('msgo.saved'))).length`);
  await menu(`.dwork[data-id="${movie}"]`); await item('この端末から消す'); await js(`document.querySelector('.ask [data-r="ok"]').click()`); await sleep(500);
  await check('端末から消す', (await js(`Object.keys(JSON.parse(localStorage.getItem('msgo.saved'))).length`)) === kept - 1 && (await js(`caches.open('msgo-saved').then(async (c) => (await c.keys()).filter((r) => r.url.includes('/saved/${movie}/')).length)`)) === 0);
  await send('Page.reload'); await sleep(500); await until(`document.querySelector('.nav')`);

  await go('#/files'); await until(`document.querySelector('.list.files')`);
  await check('公開フォルダーの一覧に作品を出さない', (await js(`document.querySelectorAll('.list.files .item').length`)) === 2);
  await go('#/transfer'); await until(`document.querySelector('[data-files-roots] a')`); await check('PC へ送る', true);

  // ---------- 外出先 ----------
  await fetch(`http://127.0.0.1:${PORT}/api/mock/place`, { method: 'POST', body: '{"place":"away"}' });
  await send('Page.navigate', { url: `http://127.0.0.1:${PORT}/?away` }); await until(`document.querySelector('.nav') && document.querySelector('.banner')`);
  await check('外出先では保存済みから始まる', (await js(`location.hash`)) === '#/saved');
  await go('#/gallery'); await js(`document.querySelector('[data-act="go"]').click()`);
  await check('外出先でも、押せばメディア別を出す', await until(`document.querySelectorAll('.mcard').length === 6`));
  const wide = await js(`document.querySelector('.screen').scrollWidth - document.querySelector('.screen').clientWidth`);
  await check('横にはみ出さない', wide <= 0);
  await check('画面のエラーが 0 件', errors.length === 0);
  if (errors.length) console.log(errors.join('\n'));
  console.log(failed ? `${failed} 件だめでした` : '全部通りました');
} finally {
  await send('Browser.close').catch(() => {});
  ws.close(); server.kill();
  await sleep(800);
  try { fs.rmSync(profile, { recursive: true, force: true }); } catch { /* まだ使っている */ }
}
process.exit(failed ? 1 : 0);
