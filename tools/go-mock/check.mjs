// MediaShelf Go の画面を headless の Edge で動かして確かめる（2026-12-17）。窓は出さない。依存なし。
// 使い方: node tools/go-mock/check.mjs [--shots <フォルダー>]   （--shots で画面の絵も残す）
// 見ること: 下のメニュー・サイドバー・ダーク、メディア別・作者別・漫画の棚・新着の作品が開けること、作る、オフライン保存（動画は途中からの再生の範囲も）、ゲームの準備、外出先、画面のエラーが 0 件。
import { spawn, spawnSync } from 'node:child_process';
import fs from 'node:fs';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import vm from 'node:vm';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const shots = process.argv.includes('--shots') ? path.resolve(process.argv[process.argv.indexOf('--shots') + 1]) : null;
const edge = ['C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', 'C:/Program Files/Microsoft/Edge/Application/msedge.exe'].find(fs.existsSync);
if (!edge) { console.error('Edge が見つかりません'); process.exit(2); }
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
// 空いている番号を使う（決まった番号だと、ほかのアプリが使っているときに、そちらの画面を見てしまう）
const PORT = await new Promise((r) => { const s = net.createServer().listen(0, '127.0.0.1', () => { const { port } = s.address(); s.close(() => r(port)); }); });
// 字幕の一覧と続きからを確かめる 90 秒の本物の動画（ffmpeg があるときだけ）
const sample = path.join(os.tmpdir(), 'msgo-check-sample.mp4');
const ffmpeg = spawnSync('ffmpeg', ['-y', '-loglevel', 'error', '-f', 'lavfi', '-i', 'color=c=0x3B5BA9:s=320x240:d=90:r=2', '-c:v', 'libx264', '-pix_fmt', 'yuv420p', '-movflags', '+faststart', sample], { stdio: 'ignore' });
const hasSample = ffmpeg.status === 0 && fs.existsSync(sample);
const server = spawn(process.execPath, [path.join(here, 'server.mjs'), '--port', String(PORT), '--paired'], { stdio: 'ignore', env: { ...process.env, MSGO_SAMPLE_MP4: hasSample ? sample : '' } });
const profile = fs.mkdtempSync(path.join(os.tmpdir(), 'msgo-check-'));
const browser = spawn(edge, ['--headless=new', '--disable-gpu', '--mute-audio', '--no-first-run', '--remote-debugging-port=0', `--user-data-dir=${profile}`, 'about:blank'], { stdio: 'ignore' });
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
const js = async (expression) => { const r = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true }); if (r.exceptionDetails) errors.push(`確かめる側：${r.exceptionDetails.exception?.description}　${expression.slice(0, 160)}`); return r.result?.value; };
const until = async (expression, ms = 6000) => { for (const end = Date.now() + ms; Date.now() < end; await sleep(60)) if (await js(expression)) return true; return false; };
const go = async (hash) => { await js(`location.hash = ${JSON.stringify(hash)}`); await sleep(250); };
let failed = 0;
const check = async (name, ok, seen = null) => { if (!ok) failed++; console.log(`${ok ? '  ok  ' : '  だめ'}  ${name}${ok || !seen ? '' : `\n          見えたもの：${await seen()}`}`); if (shots) { fs.mkdirSync(shots, { recursive: true }); const r = await send('Page.captureScreenshot', { format: 'png' }); fs.writeFileSync(path.join(shots, `${name.replace(/[\\/:*?"<>|\s]/g, '_')}.png`), Buffer.from(r.data, 'base64')); } };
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

  await js(`window.realFetch = fetch; window.fetch = (u, o) => realFetch(String(u).replace('limit=1000', 'limit=3'), o)`);
  await go('#/gallery?m=m2'); await until(`document.querySelector('.shelf-folder')`); await js(`document.querySelector('[data-act="search"]').click()`); await type('の');
  await until(`document.querySelectorAll('.shelf .book').length === 3`);
  await js(`document.querySelector('.body p .btn')?.click()`);
  await check('棚の本が一度に届く数より多ければ、続きを出せる', await until(`document.querySelectorAll('.shelf .book').length === 6`) && await js(`new Set([...document.querySelectorAll('.shelf .book')].map((b) => b.dataset.key)).size === 6`));
  await js(`window.fetch = realFetch; document.querySelector('[data-act="search"]').click()`);

  // ---------- 続きから：この端末の古い記録より、PC の新しい記録 ----------
  const mine = (id, day) => js(`localStorage.setItem('msgo.p.${id}', JSON.stringify({ page: 2, finished: false, pages: 28, updatedAt: '2026-${day}T00:00:00Z' }))`);   // 仮の PC の記録は 11 月の終わり
  const action = async (id) => { await go('#/settings'); await go(`#/work/${id}`); await until(`document.querySelector('.actions .btn')`); return text('.actions .btn'); };
  await mine('w7', '11-01'); await mine('w20', '11-01');
  await check('PC で読み終えた・先まで読んだ漫画は、PC の記録で出す', (await action('w7')).includes('もう一度読む') && (await action('w20')).includes('21 ページ'));
  await mine('w20', '12-10');
  await check('この端末のほうが新しければ、この端末の記録で出す', (await action('w20')).includes('3 ページ'));
  await js(`localStorage.removeItem('msgo.p.w7'); localStorage.removeItem('msgo.p.w20')`);

  // ---------- 新着の整理：絞っていたメディアの、最後の作品を片づけた ----------
  await go('#/desk'); await until(`document.querySelector('.dwork')`);
  await js(`document.querySelector('[data-act="view"]').click()`); await js(`document.querySelector('.ask [data-v="m4"]').click()`); await js(`document.querySelector('.ask [data-close]').click()`);
  await until(`document.querySelector('.view-btn')?.textContent.startsWith('音声')`);
  const askDesk = (op, args) => js(`fetch('/api/desk/${op}', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(${args}) }).then((r) => r.json())`);
  const moved = await askDesk('move', `{ ids: [...document.querySelectorAll('.dwork')].map((x) => x.dataset.id), path: '架空' }`);
  await go('#/settings'); await go('#/desk');
  await check('ほかのメディアの新着が残っていれば、「すべて」に戻して出す', await until(`document.querySelectorAll('.dwork').length > 3 && document.querySelector('.view-btn').textContent.startsWith('すべて')`));
  await askDesk('undo', JSON.stringify({ label: moved.undo }));

  // ---------- 新着の整理：押したその場で外れる・戻る（2026-12-31 ユーザー指摘。PC へは裏で頼む） ----------
  {
    await go('#/settings'); await go('#/desk'); await until(`document.querySelectorAll('.dgrid .dwork').length === 60`);
    const cards = () => js(`[...document.querySelectorAll('.dgrid .dwork')].map((x) => x.dataset.id)`), notice = () => js(`document.querySelector('.note-toast')?.textContent ?? ''`);
    const mock = (q = '') => js(`fetch('/api/mock/desk?${q}').then((r) => r.json())`), onPc = async (id, there, ms = 8000) => { for (const end = Date.now() + ms; Date.now() < end; await sleep(80)) if ((await mock()).inbox.includes(id) === there) return true; return false; };
    const trash = async (id) => { await menu(`.dwork[data-id="${id}"]`); await until(`!!document.querySelector('.ask .item')`); await item('PC のごみ箱へ'); };
    const takeBack = () => js(`document.querySelector('.note-toast button').click()`);
    await js(`window.blank = 0; new MutationObserver(() => { if (location.hash === '#/desk' && document.querySelector('[data-body]') && !document.querySelector('.dgrid .dwork')) window.blank++; }).observe(document.body, { childList: true, subtree: true })`);
    const fresh = await cards(), total = await js(`parseInt(document.querySelector('.files-head .note').textContent)`);
    await mock('slow=2200&clear=1');
    await trash(fresh[0]);
    await check('ごみ箱へ移すと、PC が終える前に一覧から外れる', (await cards())[0] === fresh[1] && (await js(`parseInt(document.querySelector('.files-head .note').textContent)`)) === total - 1 && (await notice()).includes('ごみ箱へ移しています'), notice);
    await check('そのとき PC は、まだ終えていない', (await mock()).inbox.includes(fresh[0]));
    await trash(fresh[1]);
    await check('続けて次を消せる', (await cards())[0] === fresh[2]);
    await takeBack();
    await check('「元に戻す」で、すぐ元の位置に出る', (await cards())[0] === fresh[1]);
    await check('PC が終えたら、消したものだけなくなる（途中でやめた分は、頼まない）', await onPc(fresh[0], false) && (await sleep(500), (await mock()).asked.join() === 'delete') && (await cards())[0] === fresh[1], async () => (await mock()).asked.join());
    await until(`!document.querySelector('[data-act="undo"]').hidden`);
    await js(`document.querySelector('.top [data-act="undo"]').click()`); await until(`!!document.querySelector('.ask')`);
    await check('上の「元に戻す」は、消したものの名前を出す', (await text('.ask')).includes('をごみ箱へ移した'), () => text('.ask'));
    await js(`[...document.querySelectorAll('.ask button')].find((b) => b.textContent === '元に戻す').click()`); await sleep(50);
    await check('上の「元に戻す」でも、すぐ元の位置に出る', (await cards())[0] === fresh[0]);
    await check('PC でも戻る', await onPc(fresh[0], true));
    await trash(fresh[0]); await sleep(1800); await takeBack();   // PC が動かしている途中で戻す
    let flicker = 0;
    for (const end = Date.now() + 5200; Date.now() < end; await sleep(100)) if ((await cards())[0] !== fresh[0]) flicker++;
    await check('PC が動かしている途中で戻しても、出たまま（ちらつかない）。PC でも戻る', flicker === 0 && (await mock()).inbox.includes(fresh[0]) && (await mock()).asked.slice(-2).join() === 'delete,undo', async () => `${flicker} 回・${(await mock()).asked}`);
    await mock('slow=700&refuse=1&clear=1');
    await menu(`.dwork[data-id="${fresh[1]}"]`); await until(`!!document.querySelector('.ask .item')`); await item('フォルダーへ移す'); await until(`!!document.querySelector('.places-box .item')`); await sleep(450); await js(`document.querySelector('.places-box .item').click()`);
    await check('フォルダーへ移しても、すぐ外れる', (await cards())[1] === fresh[2] && (await notice()).includes('へ移しています'), notice);
    await check('PC で移せなければ、元の位置に戻して理由を出す', await until(`document.querySelector('.ask')?.textContent.includes('同じ名前のファイル')`) && (await cards())[1] === fresh[1], () => text('.ask'));
    await js(`[...document.querySelectorAll('.ask button')].at(-1).click()`);
    await mock('slow=700&clear=1');
    await menu(`.dwork[data-id="${fresh[1]}"]`); await until(`!!document.querySelector('.ask .item')`);
    await check('長押しのメニューは、「しまう」「タグ」「PC のごみ箱へ」を続けて並べる', await js(`/しまう（[^）]*）タグ.*?PC のごみ箱へ.*フォルダーへ移す/s.test([...document.querySelectorAll('.ask .item')].map((b) => b.textContent.trim()).join(''))`), () => text('.ask'));
    await item('しまう');
    await check('「しまう」は、場所を聞かずにすぐ外れる', (await cards())[1] === fresh[2] && (await notice()).includes('をしまっています') && !(await js(`!!document.querySelector('.ask')`)), notice);
    await check('PC が終えたら、しまった所を知らせる', await onPc(fresh[1], false) && await until(`document.querySelector('.note-toast')?.textContent.includes('「漫画」にしまいました')`), notice);
    await takeBack(); await check('「しまう」も元に戻せる', await onPc(fresh[1], true) && (await cards())[1] === fresh[1]); await until(`document.querySelector('.note-toast')?.textContent.includes('元に戻しました')`);
    await menu(`.dwork[data-id="${fresh[1]}"]`); await until(`!!document.querySelector('.ask .item')`); await item('フォルダーへ移す');
    await check('移す先のいちばん上にも「しまう」', await until(`document.querySelector('.places-box button')?.textContent === 'しまう → 漫画'`));
    await sleep(450); await js(`document.querySelector('.places-box [data-shelf]').click()`);
    await check('そこから押しても、すぐ外れて、しまわれる', (await cards())[1] === fresh[2] && await onPc(fresh[1], false)); await takeBack(); await onPc(fresh[1], true); await until(`document.querySelector('.note-toast')?.textContent.includes('元に戻しました')`);
    await mock('slow=0&drop=1&clear=1');
    await trash(fresh[2]);
    await check('返事が届かなくても、頼み直して 1 回だけ消す', await onPc(fresh[2], false) && await until(`document.querySelector('.note-toast')?.textContent.includes('ごみ箱へ移しました')`, 8000) && (await mock()).asked.join() === 'delete' && !(await js(`!!document.querySelector('.ask')`)), notice);
    await takeBack(); await onPc(fresh[2], true); await until(`document.querySelector('.note-toast')?.textContent.includes('元に戻しました')`);
    await js(`document.querySelector('.top [data-act="select"]').click()`);
    await check('「選ぶ」を押しても、一覧を読み直さない', (await cards()).slice(0, 60).join() === fresh.join() && await js(`!!document.querySelector('.selbar')`), async () => `${(await cards()).length} 件`);
    for (const id of fresh.slice(3, 5)) await press(`.dwork[data-id="${id}"]`);
    await check('選ぶと数が出る', (await text('[data-count]')) === '2 件');
    await check('新着の整理の「選ぶ」の帯は、ほか・タグ・削除・しまう（幅に収まる）', await js(`(() => { const bar = document.querySelector('.selbar'), b = [...bar.querySelectorAll('.btn')]; return b.map((x) => x.textContent).join() === 'ほか,タグ,削除,しまう' && bar.scrollWidth <= bar.clientWidth && b.every((x) => x.offsetHeight === b[0].offsetHeight && x.scrollWidth <= x.clientWidth + 1 && x.getBoundingClientRect().right <= innerWidth); })()`), () => js(`[...document.querySelectorAll('.selbar .btn')].map((x) => x.textContent + Math.round(x.getBoundingClientRect().left) + '-' + Math.round(x.getBoundingClientRect().right)).join()`));
    await js(`document.querySelector('.selbar [data-act="tags"]').click()`); await check('帯の「タグ」で、選んだものにまとめて付ける窓が出る', await until(`document.querySelector('.ask')?.textContent.includes('タグ')`)); await js(`document.querySelector('.ask [data-close]').click()`); await until(`!document.querySelector('.ask')`); await sleep(300);
    await mock('slow=300'); await js(`document.querySelector('.selbar [data-act="shelve"]').click()`); await sleep(50);
    await check('帯の「しまう」で、すぐ外れて、選ぶのも終わる', !(await cards()).some((id) => fresh.slice(3, 5).includes(id)) && await js(`!document.querySelector('.selbar')`) && await onPc(fresh[4], false), async () => (await cards()).slice(0, 8).join());
    await until(`document.querySelector('.note-toast')?.textContent.includes('しまいました')`); await takeBack(); await onPc(fresh[4], true); await until(`document.querySelector('.note-toast')?.textContent.includes('元に戻しました')`);
    await js(`document.querySelector('.top [data-act="select"]').click()`); for (const id of fresh.slice(3, 5)) await press(`.dwork[data-id="${id}"]`);
    await mock('slow=300'); await js(`document.querySelector('.selbar [data-act="trash"]').click()`); await until(`document.querySelector('.ask')?.textContent.includes('移しますか')`);
    await js(`[...document.querySelectorAll('.ask button')].find((b) => b.textContent === 'ごみ箱へ').click()`); await sleep(50);
    await check('帯の「削除」で、まとめて PC のごみ箱へ移す', !(await cards()).some((id) => fresh.slice(3, 5).includes(id)) && await onPc(fresh[4], false), async () => (await cards()).slice(0, 8).join());
    await until(`document.querySelector('.note-toast')?.textContent.includes('2 件をごみ箱へ移しました')`); await takeBack(); await onPc(fresh[4], true); await until(`document.querySelector('.note-toast')?.textContent.includes('元に戻しました')`);
    await js(`document.querySelector('.top [data-act="select"]').click()`); for (const id of fresh.slice(3, 5)) await press(`.dwork[data-id="${id}"]`);
    await mock('slow=600'); await js(`document.querySelector('.selbar [data-act="more"]').click()`); await until(`!!document.querySelector('.ask .item')`); await item('PC のごみ箱へ'); await until(`document.querySelector('.ask')?.textContent.includes('移しますか')`);
    await js(`[...document.querySelectorAll('.ask button')].find((b) => b.textContent === 'ごみ箱へ').click()`); await sleep(50);
    await check('まとめて消すと、すぐ外れて、選ぶのも終わる', !(await cards()).some((id) => fresh.slice(3, 5).includes(id)) && await js(`!document.querySelector('.selbar')`), async () => (await cards()).slice(0, 8).join());
    await check('PC が終えたら、知らせも変わる', await until(`document.querySelector('.note-toast')?.textContent.includes('2 件をごみ箱へ移しました')`), notice);
    await takeBack(); await sleep(50);
    await check('まとめて戻すと、それぞれ元の位置に出る', (await cards()).slice(0, 6).join() === fresh.slice(0, 6).join(), async () => (await cards()).slice(0, 8).join());
    await onPc(fresh[4], true); await sleep(700);
    await check('ここまで、一覧を消して読み直したことがない', (await js(`window.blank`)) === 0 && (await cards()).slice(0, 60).join() === fresh.join() && (await cards()).length < 70, async () => `${await js('window.blank')} 回・${(await cards()).length} 件`);
    await mock('slow=1500'); await go('#/gallery?m=m6'); await until(`!!document.querySelector('.shelf .book, .shelf-folder')`);
    for (let i = 0; i < 4 && !(await js(`!!document.querySelector('.book[data-key^="work:"]')`)); i++) { await js(`document.querySelector('.shelf-folder')?.click()`); await sleep(400); }
    const bookKey = await js(`document.querySelector('.book[data-key^="work:"]')?.dataset.key`), seenBook = `!!document.querySelector('.book[data-key="${bookKey}"]')?.checkVisibility()`;
    await menu(`.book[data-key="${bookKey}"]`); await until(`!!document.querySelector('.ask .item')`); await item('整理する'); await until(`[...document.querySelectorAll('.ask .item')].some((b) => b.textContent.includes('PC のごみ箱へ'))`); await item('PC のごみ箱へ'); await sleep(50);
    await check('漫画の棚でも、消すとすぐ外れる', !!bookKey && !(await js(seenBook)), () => bookKey);
    await sleep(2300);
    await check('漫画の棚：PC が終えて読み直しても、出てこない', !(await js(seenBook)));
    await takeBack(); await sleep(50);
    await check('漫画の棚：元に戻すと、PC でも戻って、また並ぶ', await until(seenBook, 5000));
    await mock('slow=0');
  }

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
  if (hasSample) {
    await go(`${top}/2026-08 海辺の旅`); await until(`document.querySelector('.ftile[aria-label="IMG_2117.MOV"]')`);
    await press('.ftile[aria-label="IMG_2117.MOV"]');
    await check('文字に起こした動画は、起こした文の一覧を出す', await until(`document.querySelectorAll('.fview .fv-lines [data-line]').length === 2 && !!document.querySelector('.fview video track')`));
    await js(`document.querySelector('.fview .fv-lines').open = true`); await sleep(300);
    await check('起こした文を開いても、動画に下の帯を重ねない', await js(`document.querySelector('.fview video').getBoundingClientRect().bottom <= document.querySelector('.fview .bottombar').getBoundingClientRect().top + 1`));
    await js(`document.querySelector('.fview .fv-lines [data-line="1"]').click()`);
    await check('起こした文を押すと、その所から再生する', await until(`document.querySelector('.fview video').currentTime >= 1`));
    // 続きから：PC で見た所のほうが新しければ、そこから始める。止めたら、見た所を PC に残す
    await js(`document.querySelector('.fview video').pause()`);
    const place = `(() => { const u = new URL(document.querySelector('.ftile[aria-label="IMG_2117.MOV"] img').src).searchParams; return new URLSearchParams({ root: u.get('root'), path: u.get('path') }); })()`;
    const onPc = (ok) => `(async () => { const r = await (await fetch('/api/playback?' + ${place})).json(); return ${ok}; })()`;
    await js(`history.back()`); await until(`!document.querySelector('.fview')`);
    await js(`(async () => { const q = ${place}, now = Date.now() + 1; await fetch('/api/playback', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ root: Number(q.get('root')), path: q.get('path'), position: 40000, clientTime: now, sentAt: now }) }); localStorage.setItem('msgo.pos', JSON.stringify([[q.get('root') + '|' + q.get('path'), [20, 90, Date.now() - 60000]]])); })()`);
    await press('.ftile[aria-label="IMG_2117.MOV"]');
    await check('PC で見た所のほうが新しければ、そこから再生する', await until(`document.querySelector('.fview video')?.currentTime >= 40`), () => js(`document.querySelector('.fview video')?.currentTime + ' ' + localStorage.getItem('msgo.pos')`));
    await js(`(async () => { const v = document.querySelector('.fview video'); v.muted = true; v.currentTime = 60; await v.play(); await new Promise((r) => setTimeout(r, 600)); v.pause(); })()`);
    await check('止めると、見た所が PC に残る', await until(onPc(`r.position >= 60000 && r.position < 65000`)), () => js(onPc(`JSON.stringify(r) + localStorage.getItem('msgo.posPending')`)));
    await js(`history.back()`); await until(`!document.querySelector('.fview')`);
    await js(`(async () => { const v = JSON.parse(localStorage.getItem('msgo.pos')); v[0][1] = [50, 90, Date.now() + 5000]; localStorage.setItem('msgo.pos', JSON.stringify(v)); })()`);
    await press('.ftile[aria-label="IMG_2117.MOV"]');
    await check('この端末で見た所のほうが新しければ、そこから', await until(`document.querySelector('.fview video')?.currentTime >= 50`) && (await sleep(500), await js(`document.querySelector('.fview video').currentTime < 58`)));
    await js(`history.back()`); await sleep(300);
  } else console.log('  （ffmpeg がないので、動画の起こした文の一覧と続きからは確かめない）');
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
  await check('文字に起こした曲は、今の所の文を出す', await until(`document.querySelector('.fview .fa-line')?.textContent === '今日は架空の島に来ています'`));
  await js(`document.querySelector('.fview .fv-lines').open = true`); await sleep(200);
  await check('曲の下にも起こした文の一覧を出す', await js(`document.querySelectorAll('.fview .fv-lines [data-line]').length === 3`));
  // 自前の再生の帯と字幕（2026-12-24）
  const audio = (expression) => js(`(() => { const a = document.querySelector('.fview audio'); return ${expression}; })()`);
  await check('再生の帯：画面の下に 7 つの操作が収まり、どれも 40px 以上', await js(`(() => { const all = [...document.querySelectorAll('.fview .pb-row button')], r = all.map((b) => b.getBoundingClientRect()); return !document.querySelector('.fview audio').controls && all.length === 7 && r.every((b) => b.width >= 40 && b.height >= 40 && b.left >= 0 && b.right <= innerWidth && b.bottom <= innerHeight); })()`));
  await until(`document.querySelector('.fview audio').readyState > 0`);
  const seek = await js(`(() => { const b = document.querySelector('.fview .pb-seek').getBoundingClientRect(); return [b.x, b.y + b.height / 2, b.width]; })()`), was = await audio('a.currentTime');
  const finger = (type, part) => send('Input.dispatchTouchEvent', { type, touchPoints: part == null ? [] : [{ x: seek[0] + seek[2] * part, y: seek[1] }] });
  await finger('touchStart', 0.2); await finger('touchMove', 0.4); await finger('touchMove', 0.7); await sleep(80);
  await check('位置をなぞる間は時刻だけを出し、曲は動かさない', await js(`document.querySelector('.fview .pb-tip').textContent === '0:42' && !document.querySelector('.fview .pb-tip').hidden`) && Math.abs(await audio('a.currentTime') - was) < 3);
  await finger('touchEnd');
  await check('離した所へ移る', await until(`Math.abs(document.querySelector('.fview audio').currentTime - 42) < 2 && document.querySelector('.fview .pb-tip').hidden`));
  await js(`document.querySelector('.fview audio').currentTime = 31`);
  await check('字幕の「<」「&」が消えない', await until(`document.querySelector('.fview .fa-line').textContent === '<波の音> 朝 & 夕方'`));
  await js(`document.querySelector('.fview [data-p="back"]').click()`);
  await check('10 秒戻る', await until(`Math.abs(document.querySelector('.fview audio').currentTime - 21.5) < 2`));
  await js(`document.querySelector('.fview [data-p="cc"]').click()`);
  await check('「字幕」を消す', await js(`document.querySelector('.fview .fa-line').hidden && document.querySelector('.fview [data-p="cc"]').getAttribute('aria-pressed') === 'false'`));
  await js(`document.querySelector('.fview [data-p="cc"]').click()`);
  await check('「字幕」をまた出す', await js(`!document.querySelector('.fview .fa-line').hidden && document.querySelector('.fview .fa-line').textContent.startsWith('今日は')`));
  await js(`document.querySelector('.fview [data-p="speed"]').click()`); await item('1.5'); await sleep(50);
  await check('速さを変える', await audio('a.playbackRate') === 1.5);
  await js(`document.querySelector('.fview [data-p="speed"]').click()`); await sleep(50); await js(`[...document.querySelectorAll('.ask .item')][1].click()`);
  await check('速さを戻す', await audio('a.playbackRate') === 1);
  // 台本・探す・音の大きさ・片側だけの音（2026-12-23）
  const tap = (selector) => send('Runtime.evaluate', { expression: `document.querySelector(${JSON.stringify(selector)}).click()`, userGesture: true });   // 音の部品は、押した操作の中でないと起きない
  await check('片側だけの音を知らせる', await until(`document.querySelector('.fview .fa-side:not([hidden])')?.textContent.includes('左からしか音が出ていません')`));
  await tap('.fview .fa-open');
  await check('台本を開く（曲の一覧はしまう）', await until(`document.querySelectorAll('.fview .fs-box p').length === 33 && document.querySelectorAll('.fview .fs-box p.at').length === 28`)
    && await js(`getComputedStyle(document.querySelector('.fview .fa-more')).display === 'none' && document.querySelector('.fview .fs-name').textContent === '架空の台本.txt'`));
  await js(`document.documentElement.dataset.theme = 'dark'`);
  await check('台本は暗い色でも読める', await js(`(() => { const lum = (c) => { const [r, g, b] = c.match(/[\\d.]+/g).map(Number); return (r * 299 + g * 587 + b * 114) / 1000; }; const p = document.querySelector('.fs-box p.at'), ground = getComputedStyle(document.querySelector('.fview')).backgroundColor; return lum(getComputedStyle(p).color) - lum(ground) > 150; })()`));
  await js(`document.documentElement.dataset.theme = 'light'`);
  await until(`document.querySelector('.fview audio').readyState > 0`);
  await js(`document.querySelector('.fview audio').currentTime = 40.5`);
  await check('台本を、再生に合わせて送る', await until(`document.querySelector('.fview .fs-box p.now')?.textContent.startsWith('21 行目')`)
    && await js(`(() => { const b = document.querySelector('.fs-box').getBoundingClientRect(), p = document.querySelector('.fs-box p.now').getBoundingClientRect(); return b.height > 200 && p.top >= b.top && p.bottom <= b.bottom; })()`));
  await js(`(() => { const b = document.querySelector('.fs-box'); b.dispatchEvent(new WheelEvent('wheel')); b.scrollTop = 0; document.querySelector('.fview audio').currentTime = 44.5; })()`); await sleep(400);
  await check('自分で送っている間は、動かさずに「今の行へ」を出す', await js(`document.querySelector('.fs-box').scrollTop === 0 && !document.querySelector('.fs-back').hidden && document.querySelector('.fs-box p.now').textContent.startsWith('23 行目')`));
  await tap('.fview .fs-back');
  await check('「今の行へ」で戻る', await until(`document.querySelector('.fs-box').scrollTop > 100 && document.querySelector('.fs-back').hidden`));
  await tap('.fs-box p[data-l="5"]');
  await check('行を押すと、そこから鳴らす', await until(`(() => { const a = document.querySelector('.fview audio'); return a.currentTime >= 4 && a.currentTime < 6; })()`));
  await js(`document.querySelector('.fview [data-s="find"]').click()`);
  await js(`(() => { const i = document.querySelector('.fview .findbar input'); i.value = '１0 行目。カ空'; i.dispatchEvent(new Event('input')); })()`);
  await check('台本の中を探す（全角・カタカナの違いは見ない）', await until(`document.querySelector('.fview .fd-count').textContent === '見つかりません'`)
    && (await js(`(() => { const i = document.querySelector('.fview .findbar input'); i.value = 'ノ夜ノ'; i.dispatchEvent(new Event('input')); })()`), await until(`document.querySelector('.fview .fd-count').textContent === '1 / 7'`)));
  await js(`document.querySelector('.fview [data-f="1"]').click()`);
  await check('次の見つかった所へ', await js(`document.querySelector('.fview .fd-count').textContent === '2 / 7' && [...CSS.highlights.get('msgo-find-now')][0].toString() === 'の夜の'`));
  await js(`document.querySelector('.fview [data-f="close"]').click()`);
  await tap('.fview .fa-side button');
  await check('「両方から出す」', await until(`document.querySelector('.fview .fa-side').textContent.includes('左だけの音を、両方から出しています') && document.querySelector('.fview .fa-hint').textContent.includes('画面を消すと')`));
  await tap('.fview [data-level="200"]');
  await check('音を大きくする', await until(`document.querySelector('.fview [data-level="200"]').getAttribute('aria-pressed') === 'true' && localStorage.length > 0`));
  await check('音の加工：左だけの音が両方から同じ大きさで出て、「最大」は約 4 倍で割れない', await js(`(async () => {
    const { chain } = await import('/js/listen.js');
    const peak = async (o, v = 0.1) => { const c = new OfflineAudioContext(2, 48000, 48000), b = c.createBuffer(2, 48000, 48000), s = c.createBufferSource(), d = b.getChannelData(0);
      for (let i = 0; i < d.length; i++) d[i] = v * Math.sin(i * 2 * Math.PI * 440 / 48000);
      s.buffer = b; chain(c, s, c.destination, o); s.start(); const r = await c.startRendering(); return [0, 1].map((i) => Math.max(...r.getChannelData(i).subarray(24000))); };
    const near = (a, b) => Math.abs(a - b) < 0.03;
    const plain = await peak({}), both = await peak({ both: true }), loud = await peak({ level: 200 }), most = await peak({ level: 200, both: true }, 0.95);
    return near(plain[0], 0.1) && plain[1] === 0 && near(both[0], 0.1) && near(both[1], 0.1) && near(loud[0], 0.39) && most[0] > 0.8 && most[0] <= 1 && most[1] <= 1;
  })()`));
  await js(`document.querySelector('.fview audio').currentTime = 20; window.setAt = performance.now()`); await sleep(200);
  await tap('.fview [data-level="100"]'); await tap('.fview .fa-side button');
  await check('どちらもやめると、続きからふつうの再生に戻る', await until(`document.querySelector('.fview .fa-hint').textContent === '' && (() => { const past = document.querySelector('.fview audio').currentTime - 20; return past > -1 && past < 3 + (performance.now() - window.setAt) / 1000; })() && !!document.querySelector('.fview .fv-lines')`));
  await tap('.fview [data-s="close"]');
  await check('台本を閉じると、ジャケットと曲の一覧に戻る', await js(`getComputedStyle(document.querySelector('.fview .fa-more')).display !== 'none' && !document.querySelector('.fview').classList.contains('reading')`));
  await js(`document.querySelector('.fview [data-act="next"]').click()`);
  await check('起こしていない曲へ移ると、一覧を外す', await until(`!document.querySelector('.fview .fv-lines') && !document.querySelector('.fview .fa-line')?.textContent.startsWith('今日は')`));
  await check('字幕のない曲は PC に聞き取りを頼み、進みを出す', await until(`document.querySelector('.fview .fa-line').textContent === 'PC が聞き取っています… 45%'`, 12000));
  await check('聞き取り終わると、そのまま字幕を出す', await until(`document.querySelector('.fview .fa-line').textContent === '聞き取ったばかりの、架空の文です' && document.querySelectorAll('.fview .fv-lines [data-line]').length === 1`, 9000));
  await js(`document.querySelector('.fview [data-act="next"]').click()`);
  await check('言葉のない曲は、そのことを出す', await until(`document.querySelector('.fview .fa-line').textContent === 'この曲には、聞き取れる言葉がありませんでした'`));
  // 台本と曲またぎ（2026-12-26）：3 曲目から、何曲分も入った台本のほかの曲の行を押す・自分で送ったら戻さない・曲ごとの台本は替わる
  const pickScript = async (name) => { await js(`document.querySelector('.fview [data-s="pick"]').click()`); await sleep(400); await item(name); };
  const playing = (track, from, to) => until(`(() => { const a = document.querySelector('.fview audio'); return decodeURIComponent(a.src).includes('${track}') && a.currentTime >= ${from} && a.currentTime < ${to}; })()`);
  await tap('.fview .fa-open'); await until(`document.querySelectorAll('.fview .fs-box p').length === 33`); await pickScript('架空の通し');
  await check('1 つの台本に何曲分も入っていれば、ほかの曲の行も押せる', await until(`document.querySelectorAll('.fview .fs-box p.at').length === 48`));
  await tap('.fs-box p[data-l="30"]');
  await check('ほかの曲の行を押すと、その曲のその所へ移る', await playing('02_', 9, 12) && await until(`document.querySelector('.fs-box p.now')?.dataset.l === '30'`));
  await tap('.fs-box p[data-l="25"]');
  await check('時刻のない行は、すぐ前の行の曲から鳴らす', await playing('01_', 46.9, 50));
  await js(`(() => { const b = document.querySelector('.fs-box'); b.dispatchEvent(new WheelEvent('wheel')); b.scrollTop = 0; document.querySelector('.fview [data-t="1"]').click(); })()`); await playing('02_', 0, 60); await js(`document.querySelector('.fview audio').currentTime = 20`); await sleep(500);
  await check('自分で送ったら、曲が変わっても勝手に戻さない', await js(`document.querySelector('.fs-box').scrollTop === 0 && !document.querySelector('.fs-back').hidden && document.querySelector('.fs-box p.now')?.textContent.startsWith('2 曲目')`));
  await tap('.fview .fs-back');
  await check('「今の行へ」で、次の曲の行へ移る', await until(`document.querySelector('.fs-box').scrollTop > 300 && document.querySelector('.fs-back').hidden`));
  await pickScript('語り 二'); await until(`document.querySelectorAll('.fview .fs-box p').length === 24`); await js(`document.querySelector('.fview [data-t="0"]').click()`);
  await check('曲ごとの台本は、曲が変わるとその曲のものに替わる', await until(`document.querySelector('.fview .fs-name').textContent === '架空の語り 一.txt' && document.querySelectorAll('.fview .fs-box p.at').length === 24`));
  await js(`history.back()`); await sleep(400);
  await check('鳴らした音声から、そのまま新着へ戻る', await until(`location.hash === '#/desk' && !document.querySelector('.fview')`));
  await go('#/settings'); await go('#/gallery?m=m5'); await until(`document.querySelector('.dwork[data-id="w78"]')`);
  await press('.dwork[data-id="w78"]');
  await check('ゲームは押すと「PC で起動する」が先頭のシート', await until(`document.querySelector('.ask .item')?.textContent.includes('PC で起動する')`)
    && await js(`[...document.querySelectorAll('.ask .item')].some((b) => b.textContent.includes('中のファイルを見る'))`));
  await item('PC で起動する');
  // Go の中でゲームを遊ぶ（ADR 0022）。PC とは WebSocket 1 本
  const ptr = (sel, type, fx = 0.5, fy = 0.5, id = 7) => js(`(() => { const el = document.querySelector(${JSON.stringify(sel)}); const r = el.getBoundingClientRect(); el.dispatchEvent(new PointerEvent('${type}', { bubbles: true, pointerId: ${id}, clientX: r.left + r.width * ${fx}, clientY: r.top + r.height * ${fy} })); })()`);
  const inputs = () => js(`fetch('/api/mock/play-inputs').then((r) => r.json())`);
  const keysAfter = async (n) => (await inputs()).slice(n).flatMap((m) => m.keys ?? []).map((k) => `${k.key}${k.down ? '+' : '-'}`).filter((x, i, all) => !x.endsWith('+') || all[i - 1] !== x);
  await check('押したら、ゲームの画面が開いて読み込み中と前にかかった時間を出す', await until(`document.querySelector('.player .pl-say')?.textContent.includes('読み込んでいます') && document.querySelector('.pl-say').textContent.includes('前は 42 秒')`));
  await check('窓が出たら、ゲームの絵が映る', await until(`(document.querySelector('.player .pl-screen')?.width ?? 0) > 0 && document.querySelector('.player .pl-msg').hidden`, 8000));
  await check('作った道具に合わせたボタン（ツクール MV は Q・W）', await until(`!!document.querySelector('.pl-small [data-key="q"]') && !!document.querySelector('.pl-small [data-key="w"]')`));
  await check('ゲームの音が届く', await until(`Number(document.querySelector('.player').dataset.audio ?? 0) > 5`));
  await js(`fetch('/api/mock/play-fail')`);
  await sleep(1500);
  await check('一瞬切れても、前の絵のまま黙ってつなぎ直す', await js(`document.querySelector('.player .pl-screen').width > 0 && document.querySelector('.player .pl-msg').hidden`));
  let n = (await inputs()).length;
  await ptr('.player [data-key="z"]', 'pointerdown', 0.5, 0.5, 5); await sleep(1200); await ptr('.player [data-key="z"]', 'pointerup', 0.5, 0.5, 5); await sleep(300);
  const zs = (await inputs()).slice(n).flatMap((m) => m.keys ?? []).filter((k) => k.key === 'z');
  await check('決定は、つなぎ直したあとも押している間 Z を押し直し、離すと離す', zs.filter((k) => k.down).length >= 2 && zs.at(-1)?.down === false);
  n = (await inputs()).length;
  await ptr('.pl-dpad', 'pointerdown', 0.95, 0.5); await ptr('.pl-dpad', 'pointermove', 0.85, 0.85); await ptr('.pl-dpad', 'pointermove', 0.5, 0.95); await ptr('.pl-dpad', 'pointerup', 0.5, 0.95); await sleep(300);
  await check('十字は指を滑らせると向きが変わる（右 → 右下 → 下）', (await keysAfter(n)).join() === 'right+,down+,right-,down-');
  n = (await inputs()).length;
  await ptr('.player .pl-screen', 'pointerdown', 0.5, 0.5, 6); await ptr('.player .pl-screen', 'pointerup', 0.5, 0.5, 6); await sleep(300);
  const taps = (await inputs()).slice(n).map((m) => m.pointer).filter(Boolean);
  await check('絵のタップは、窓の中の場所の左クリック', taps.map((t) => t.act).join() === 'down,up' && Math.abs(taps[0].x - 0.5) < 0.05 && Math.abs(taps[0].y - 0.5) < 0.05);
  n = (await inputs()).length;
  await ptr('.player .pl-screen', 'pointerdown', 0.5, 0.5, 6); await ptr('.player .pl-screen', 'pointermove', 1.5, 0.5, 6); await ptr('.player .pl-screen', 'pointerup', 1.5, 0.5, 6); await sleep(300);
  await check('絵の外で指を離しても、真ん中ではなく端で離す', (await inputs()).slice(n).map((m) => m.pointer).filter(Boolean).map((t) => `${t.act}${t.x === 1 ? '端' : ''}`).join() === 'down,move端,up端');
  n = (await inputs()).length;
  await js(`document.querySelector('.player [data-act="latch"]').click()`);
  await ptr('.pl-small [data-key="shift"]', 'pointerdown'); await ptr('.pl-small [data-key="shift"]', 'pointerup'); await sleep(1200);
  await check('「固定」のあとに押したボタンは、離しても押したまま', (await keysAfter(n)).join() === 'shift+' && await js(`document.querySelector('.pl-small [data-key="shift"]').classList.contains('lock')`));
  await ptr('.pl-small [data-key="shift"]', 'pointerdown'); await ptr('.pl-small [data-key="shift"]', 'pointerup'); await sleep(200);
  await check('もう一度押すと離す', (await keysAfter(n)).join() === 'shift+,shift-');
  n = (await inputs()).length;
  await js(`document.querySelector('.player [data-act="text"]').click()`);
  await js(`(() => { const i = document.querySelector('.pl-type input'); i.value = 'アルス'; document.querySelector('.pl-type').requestSubmit(); })()`); await sleep(300);
  await check('文字を打てる', (await inputs()).slice(n).some((m) => m.text === 'アルス') && await js(`document.querySelector('.pl-type input').value === ''`));
  await js(`document.querySelector('.player [data-act="text"]').click()`);
  await js(`fetch('/api/mock/play-lock?on=1')`);
  await check('PC がロック中ならそう出す', await until(`document.querySelector('.pl-say').textContent.includes('ロック') && !document.querySelector('.pl-msg').hidden`));
  await js(`fetch('/api/mock/play-lock?on=0')`);
  await check('ロックを解けば消える', await until(`document.querySelector('.pl-msg').hidden`));
  await js(`fetch('/api/mock/play-front')`);
  await ptr('.player [data-key="x"]', 'pointerdown'); await ptr('.player [data-key="x"]', 'pointerup');
  await check('ゲームの窓を前に出せなければ知らせる', await until(`document.querySelector('.pl-say').textContent.includes('前に出せません')`));
  await until(`document.querySelector('.pl-msg').hidden`, 6000);
  await js(`document.querySelector('.player [data-act="menu"]').click()`);
  await check('ほかの操作に、ボタンを変える・起動し直す・ゲームを終わる', await until(`['ボタンを変える', '起動し直す', 'ゲームを終わる'].every((t) => [...document.querySelectorAll('.ask .item')].some((b) => b.textContent.includes(t)))`));
  await item('ボタンを変える');
  await check('ボタンを変える画面', await until(`!!document.querySelector('.pl-edit select[name="a"]') && document.querySelectorAll('.pl-edit .pl-chip input:checked').length === 4`));
  await js(`(() => { const f = document.querySelector('.pl-edit form'); f.a.value = 'enter'; f.querySelector('.pl-chip input[value="c"]').click(); f.requestSubmit(); })()`);
  await check('変えたボタンが並ぶ', await until(`document.querySelector('.pl-acts .pl-a')?.dataset.key === 'enter' && !!document.querySelector('.pl-small [data-key="c"]') && !document.querySelector('.pl-edit')`));
  await send('Emulation.setDeviceMetricsOverride', { width: 844, height: 390, deviceScaleFactor: 2, mobile: true }); await sleep(400);
  await check('横向きは、絵の左右にボタンを重ねる', await js(`(() => { const d = document.querySelector('.pl-dpad').getBoundingClientRect(), a = document.querySelector('.pl-acts').getBoundingClientRect(), s = document.querySelector('.pl-screen').getBoundingClientRect(); return d.right < 300 && a.left > 540 && s.height > 300; })()`));
  await check('横向きでもボタンが重ならない', await js(`(() => { const r = [...document.querySelectorAll('.pl-key, .pl-dpad, .pl-btn')].map((b) => b.getBoundingClientRect()); return r.every((a, i) => r.every((b, j) => i >= j || a.right <= b.left + 1 || b.right <= a.left + 1 || a.bottom <= b.top + 1 || b.bottom <= a.top + 1 || (a.left >= b.left && a.right <= b.right && a.top >= b.top && a.bottom <= b.bottom) || (b.left >= a.left && b.right <= a.right && b.top >= a.top && b.bottom <= a.bottom))); })()`));
  await send('Emulation.setDeviceMetricsOverride', { width: 390, height: 844, deviceScaleFactor: 2, mobile: true }); await sleep(300);
  await check('縦向きは、ボタンが画面に収まる', await js(`[...document.querySelectorAll('.pl-key, .pl-dpad')].every((b) => { const r = b.getBoundingClientRect(); return r.left >= 0 && r.right <= innerWidth && r.bottom <= innerHeight; })`));
  await js(`document.querySelector('.player [data-act="pad"]').click()`);
  await check('ボタンを隠せる', await js(`getComputedStyle(document.querySelector('.pl-pad')).display === 'none'`));
  await js(`document.querySelector('.player [data-act="pad"]').click()`);
  await js(`document.querySelector('.player [data-act="menu"]').click()`); await until(`document.querySelector('.ask .item')`);
  await item('起動し直す');
  await check('起動し直す前に確かめる', await until(`document.querySelector('.ask [data-r="cancel"]')`)); await js(`document.querySelector('.ask [data-r="cancel"]').click()`); await sleep(300);
  await check('「やめる」なら、ゲームはそのまま', await js(`!document.querySelector('.ask') && document.querySelector('.pl-msg').hidden`));
  await js(`document.querySelector('.player [data-act="menu"]').click()`); await until(`document.querySelector('.ask .item')`); await item('起動し直す');
  await until(`document.querySelector('.ask [data-r="ok"]')`);
  // 次の絵が来るとすぐ消える文なので、出たことを覚えておく（PC が混むと、60 ミリ秒おきの見に行きでは間に合わない）
  await js(`(() => { window.said = []; const say = document.querySelector('.pl-say'); new MutationObserver(() => window.said.push(say.textContent)).observe(say, { childList: true, characterData: true, subtree: true }); document.querySelector('.ask [data-r="ok"]').click(); })()`);
  await check('起動し直すと、もう一度読み込みから', await until(`window.said.some((t) => t.includes('読み込んでいます'))`));
  await check('起動し直したゲームの絵が映る', await until(`document.querySelector('.pl-screen').width > 0 && document.querySelector('.pl-msg').hidden`, 8000));
  await js(`document.querySelector('.player [data-act="menu"]').click()`); await until(`document.querySelector('.ask .item')`);
  await item('ゲームを終わる');
  await until(`document.querySelector('.ask [data-r="cancel"]')`); await js(`document.querySelector('.ask [data-r="cancel"]').click()`); await sleep(700);
  await check('「やめる」を押したら、ゲームは終わらない', await js(`!!document.querySelector('.player') && !document.querySelector('.ask')`));
  await js(`document.querySelector('.player [data-act="menu"]').click()`); await until(`document.querySelector('.ask .item')`); await item('ゲームを終わる');
  await until(`document.querySelector('.ask [data-r="ok"]')`); await js(`document.querySelector('.ask [data-r="ok"]').click()`);
  await check('ゲームを終わると、遊ぶ画面も閉じる', await until(`!document.querySelector('.player') && !!document.querySelector('.dwork')`, 8000));

  // ---------- 操作・ゲーム ----------
  await go('#/desk'); await until(`document.querySelector('.dwork')`);
  await menu('.dwork');
  await check('長押しで操作のメニュー', await until(`[...document.querySelectorAll('.ask .item')].some((b) => b.textContent.includes('フォルダーへ移す'))`));
  // 作品の★・色ラベル・しおりは、PC の設定で入れたときだけ（2026-12-19）
  const items = `[...document.querySelectorAll('.ask .item')].map((b) => b.textContent).join()`;
  await check('★と色ラベルは、ふだんは出さない', await js(`!/評価|色ラベル/.test(${items}) && ${items}.includes('タグ') && !document.querySelector('.dcolor') && !document.body.textContent.includes('★')`));
  await js(`document.querySelector('.ask [data-close]').click()`);
  const book = await js(`fetch('/api/shelf/works?group=work').then((r) => r.json()).then((r) => r.items.find((x) => x.pages && !x.bundle)?.id)`);
  await go('#/read/' + encodeURIComponent(book)); await until(`document.querySelector('.reader .topbar')`);
  await check('しおりは、ふだんは出さない', await js(`!!document.querySelector('.reader .topbar') && !document.querySelector('[data-act="mark"]')`));
  await js(`localStorage.setItem('msgo.ratings', 'true'); localStorage.setItem('msgo.bookmarks', 'true')`);
  await go('#/gallery'); await go('#/read/' + encodeURIComponent(book));
  await check('設定で入れると、しおりを出す', await until(`!!document.querySelector('[data-act="mark"]')`));
  await go('#/desk'); await until(`document.querySelector('.dwork')`); await menu('.dwork');
  await check('設定で入れると、★と色ラベルを出す', await until(`/しまう.*タグ.*評価.*色ラベル/.test(${items}) && !!document.querySelector('.dcolor')`));
  await js(`document.querySelector('.ask [data-close]').click(); localStorage.setItem('msgo.ratings', 'false'); localStorage.setItem('msgo.bookmarks', 'false')`);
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

  // ---------- コレクション（2026-12-20） ----------
  const ids = `[...document.querySelectorAll('.dwork[data-id]')].map((x) => x.dataset.id).join()`;
  await go('#/collections');
  await check('コレクションの一覧', await until(`document.querySelectorAll('.dwork').length === 2 && document.querySelector('.dwork').textContent.includes('3 件')`));
  await js(`document.querySelector('.dwork').click()`);
  await check('中は並べた順', await until(`${ids} === 'w3,w1,w2'`));
  await menu('.dwork[data-id="w1"]'); await until(`document.querySelector('.ask')`); await item('このコレクションから外す');
  await check('外す', await until(`${ids} === 'w3,w2'`));
  await until(`document.querySelector('.note-toast button')`); await js(`document.querySelector('.note-toast button').click()`);
  await check('外したのを元に戻す', await until(`${ids} === 'w3,w1,w2'`));
  await go('#/collections?c=c2&n=x&r=1'); await until(`${ids} === 'w5,w6' || ${ids} === 'w6,w5'`); await menu('.dwork'); await until(`document.querySelector('.ask')`);
  await check('条件で作ったものからは外せない', await js(`!document.querySelector('.ask').textContent.includes('このコレクションから外す')`));
  await js(`document.querySelector('.ask [data-close]').click()`);
  await go('#/desk'); await until(`document.querySelector('.dwork')`); await menu('.dwork'); await until(`document.querySelector('.ask')`); await item('コレクションに入れる');
  await check('入れる先を選ぶ（条件で作ったものは出さない）', await until(`document.querySelectorAll('.ask [data-i]').length === 1`));
  await js(`(() => { document.querySelector('.ask form input').value = '架空の新しいもの'; document.querySelector('.ask form button').click(); })()`);
  await check('新しく作って入れる', await until(`document.querySelector('.note-toast')?.textContent.includes('「架空の新しいもの」に入れました')`));

  // ---------- 作る・できたものを端末へ ----------
  await js(`navigator.serviceWorker.ready.then(() => true)`);
  await go('#/create'); await until(`document.querySelector('.cform')`); await until(`document.querySelector('[data-made] .dwork')`);
  await check('作るの画面：プロンプトを書くまで、生成できない', (await js(`document.querySelector('[data-go]').disabled && document.querySelector('[data-node="prompt"]').classList.contains('care')`)) === true);
  await check('点は重ならず、幅からはみ出さない', await js(`(() => { const box = document.querySelector('.flow').getBoundingClientRect(), all = [...document.querySelectorAll('.fnode')].map((b) => b.getBoundingClientRect());
    return all.length === 9 && all.every((r, i) => r.left >= box.left - 4 && r.right <= box.right + 4 && all.every((q, j) => i === j || r.right <= q.left + 8 || q.right <= r.left + 8 || r.bottom <= q.top + 9 || q.bottom <= r.top + 9)); })()`));
  /** 点の窓を開く（開いているものは閉じる） */
  const openNode = async (id) => { await shutNode(); await js(`document.querySelector('[data-node="${id}"]').click()`); await until(`document.querySelector('.ask [data-part="${id}"]:not([hidden])')`); };
  const shutNode = async () => { await js(`document.querySelector('.ask [data-close]')?.click()`); await until(`!document.querySelector('.ask')`); };
  await openNode('finish');
  const setText = () => text('.ask [data-part]:not([hidden])');
  const put = (k, v) => js(`(() => { const x = document.querySelector('.cform [data-k="${k}"]'); x.value = '${v}'; x.dispatchEvent(new Event('input', { bubbles: true })); x.dispatchEvent(new Event('change', { bubbles: true })); })()`);
  const fits = () => js(`['.screen', '.ask .sheet'].every((x) => { const b = document.querySelector(x); return !b || b.scrollWidth <= b.clientWidth; })`);
  await check('点を押すと窓が開き、値と説明が出る', (await setText()).includes('時間は長くなります') && await fits());
  await js(`document.querySelector('[data-sw="hires"]').click()`);
  await check('高解像度化をオンにすると、倍率などが出る', (await setText()).includes('1.5 が目安') && await fits());
  await openNode('values');
  await check('ステップ数・CFG・サンプラーの説明', await (async () => { const now = await setText(); return ['描き込む回数', '肌がてかります', 'euler_ancestral：'].every((w) => now.includes(w)); })() && await fits());
  await put('cfg', '99'); await put('seed', '1001'); await put('sampler', 'er_sde');
  await check('範囲の外は直す・選んだサンプラーの説明に替わる', (await js(`document.querySelector('.cform [data-k="cfg"]').value`)) === '30' && (await setText()).includes('er_sde：'));
  await js(`(() => { const x = document.querySelector('[data-model]'); x.value = 'b.safetensors'; x.dispatchEvent(new Event('change', { bubbles: true })); })()`);
  await check('モデルを選ぶと、値が合う', await until(`document.querySelector('.cform [data-k="steps"]').value === '8' && document.querySelector('.cform [data-k="base"]').value === 'z_image'`));
  await openNode('negative');
  await check('効かないネガティブは、理由を出して押せなくする', (await setText()).includes('このモデルでは効きません') && (await js(`document.querySelector('.cform [data-k="negative"]').disabled`)) === true && await fits());
  await shutNode();
  await check('変えた値が、点の下に出る', (await text('[data-node="finish"]')).includes('高解像度化 ×1.5') && (await text('[data-node="values"]')).includes('8 回') && (await js(`document.querySelector('[data-node="negative"]').classList.contains('off')`)) === true);
  await openNode('prompt');
  const keepShown = await js(`getComputedStyle(document.querySelector('.cform [data-act="keep"]')).display`);
  await js(`document.querySelector('.cform [data-act="recipes"]').click()`); await until(`document.querySelector('.ask [data-i]')`);
  await js(`document.querySelector('.ask [data-i]').click()`);
  await check('文で書いている間は「保存」を出さず、プロンプトを入れると出す', keepShown === 'none' && (await js(`getComputedStyle(document.querySelector('.cform [data-act="keep"]')).display`)) !== 'none');
  await check('保存したプロンプトを入れる', (await js(`document.querySelector('.cform textarea').value`)) === 'lighthouse, night sky, beach');
  await check('選んだあとは、プロンプトの窓へ戻る', await until(`document.querySelector('.ask [data-part="prompt"]:not([hidden])')`));
  await js(`document.querySelector('.cform [data-act="keep"]').click()`); await until(`document.querySelector('.ask form input')`);
  await js(`(() => { document.querySelector('.ask form input').value = '架空の保存'; document.querySelector('.ask form button').click(); })()`);
  await check('プロンプトを保存する', await until(`document.querySelector('.note-toast')?.textContent.includes('「架空の保存」を PC に保存しました')`));
  await js(`(() => { const f = window.fetch; window.fetch = (u, o) => { if (String(u).includes('create-start')) window.sentStart = JSON.parse(o.body); return f(u, o); }; })()`);
  await js(`(() => { const t = document.querySelector('.cform textarea'); t.value = '灯台'; t.dispatchEvent(new Event('input', { bubbles: true })); document.querySelector('[data-go]').click(); })()`);
  await check('生成の進み具合', await until(`!!document.querySelector('.runbox') && document.querySelector('[data-node="goal"]').textContent.includes('生成しています')`));
  await check('決めた値が PC に届く', await js(`(({ set, checkpoint }) => set.for === checkpoint && set.steps === 8 && set.hires === true && set.seed === '1001')(window.sentStart)`));
  await check('できた絵が端末に届く', await until(`Object.keys(JSON.parse(localStorage.getItem('msgo.saved') ?? '{}')).some((k) => k.startsWith('gen:'))`, 60000));
  await go('#/create/results'); await until(`document.querySelector('.dwork')`);
  await check('生成結果の一覧', (await js(`document.querySelectorAll('.dwork').length`)) === 15);
  // 仕分け（2027-01-02）：左右に払う・ボタンで付けて、次の絵へ。1 つ戻せる。右へ払っても、前の画面に戻らない
  {
    await js(`(() => { const f = window.fetch; window.judged = []; window.fetch = (u, o) => { if (String(u).includes('create-judge')) window.judged.push(JSON.parse(o.body).level); return f(u, o); }; })()`);
    await js(`document.querySelector('.jgo').click()`); await at('#/create/judge'); await until(`document.querySelector('.top-card img')?.naturalWidth > 0`);
    const box = await js(`(({ left, right, top, bottom }) => ({ left, right, top, bottom, w: innerWidth, nav: document.querySelector('.nav').getBoundingClientRect().top, btn: document.querySelector('.jbtns').getBoundingClientRect().bottom }))(document.querySelector('.top-card img').getBoundingClientRect())`);
    await check('仕分けの絵とボタンが、画面に収まる', box.left >= 0 && box.right <= box.w && box.btn <= box.nav && box.bottom < box.btn);
    const left = () => js(`Number(document.querySelector('[data-left]').textContent.replace(/\\D/g, ''))`), all = await left();
    const topId = () => js(`document.querySelector('.top-card:not(.leaving)')?.dataset.id`);
    const fling = async (dx) => { const from = await topId(); await js(`(async () => { const x = document.querySelector('.top-card:not(.leaving)'), r = x.getBoundingClientRect(), y = r.top + r.height / 2, at = innerWidth / 2;
      const fire = (type, cx) => x.dispatchEvent(new PointerEvent(type, { bubbles: true, cancelable: true, pointerId: 7, isPrimary: true, pointerType: 'touch', clientX: cx, clientY: y, button: type === 'pointermove' ? -1 : 0 }));
      fire('pointerdown', at); for (let i = 1; i <= 6; i++) { fire('pointermove', at + ${dx} * i / 6); await new Promise((r) => setTimeout(r, 30)); } fire('pointerup', at + ${dx}); })()`); return from; };
    const first = await fling(-40);
    await check('少し動かしただけでは、付けない', (await topId()) === first && (await js(`window.judged.length`)) === 0);
    await fling(-180); await until(`window.judged.length === 1`); const second = await topId();
    await fling(180); await until(`window.judged.length === 2`);
    await check('左へ払うと「いまいち」、右へ払うと「いいね」', (await js(`window.judged.join()`)) === 'soso,good' && second !== first && (await js(`location.hash`)) === '#/create/judge');
    await press('.jbtns [data-level="great"]'); await press('.jbtns [data-level="out"]'); await until(`window.judged.length === 4`);
    const fifth = await topId();
    await press('[data-undo]'); await until(`window.judged.length === 5`);
    await check('ボタンで「よい！」「除外」、1 つ戻す', (await js(`window.judged.slice(2).join()`)) === 'great,out,undo' && (await topId()) !== fifth && (await left()) === all - 3);
  }

  // ---------- 保存済み ----------
  await go('#/gallery?m=m3'); await until(`document.querySelector('.dwork')`);
  const movie = await js(`document.querySelector('.dwork').dataset.id`);
  await menu('.dwork'); await item('オフライン保存'); await until(`document.querySelector('.ask [data-r="ok"]')`);
  await check('動画の画質を選ぶ', (await text('.ask')).includes('小さくして保存'));
  await js(`document.querySelector('.ask [data-r="ok"]').click()`);
  await go('#/saved');
  await check('動画を保存する', await until(`!!JSON.parse(localStorage.getItem('msgo.saved') ?? '{}')['${movie}']`, 30000));
  const range = (from, to) => js(`(async () => { const [f] = await (await import('/js/offline.js')).savedFiles('${movie}');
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
  // 保存したあとに PC で文字に起こし直した曲：つながったときに、端末の字幕も新しくする
  await check('保存した曲の字幕を新しくする', await js(`(async () => {
    const { enqueueMedia, removeSaved, renewCaption, saved, savedFiles } = await import('/js/offline.js'), { findWorks } = await import('/js/desk.js'), { find, putIn } = await import('/js/kept.js');
    await enqueueMedia((await findWorks(['w3']))[0]);
    for (let i = 0; i < 100 && !saved.has('w3'); i++) await new Promise((r) => setTimeout(r, 100));
    const f = (await savedFiles('w3')).find((x) => x.path.endsWith('01_架空の一曲目.mp3')), place = '/saved/w3/s/' + f.i;
    await putIn('msgo-saved', place, 'WEBVTT\\n\\n古い字幕');
    const first = await renewCaption('w3', f), text = await (await find('msgo-saved', place)).text(), again = await renewCaption('w3', f);
    await removeSaved('w3');
    return first?.changed && text.includes('架空の島') && again === null && !(await find('msgo-saved', place));
  })()`) === true);
  // 音声の軽い版（2026-12-24）：同じ曲の mp3 があれば wav は運ばず、wav だけの曲は PC が小さくしたものを、いくつか並べて受け取る
  await check('同じ曲の mp3 と wav を見分ける', await js(`(async () => {
    const { lightFiles } = await import('/js/lightaudio.js'), left = (...paths) => lightFiles(paths.map((path) => ({ path, name: path.split('/').at(-1) }))).map((f) => f.path).join();
    return left('1_mp3/01.mp3', '2_WAV版/01.wav') === '1_mp3/01.mp3' && left('01_波-wav-SEあり.wav', '01_波-mp3-SEあり.mp3') === '01_波-mp3-SEあり.mp3'
      && left('mp3/SEあり/01.mp3', 'wav/SEあり/01.wav', 'wav/SEなし/01.wav') === 'mp3/SEあり/01.mp3,wav/SEなし/01.wav' && left('mp3/01.mp3', 'wav/02.wav') === 'mp3/01.mp3,wav/02.wav' && left('01.wav', '絵.png') === '01.wav,絵.png';
  })()`));
  await js(`(async () => {
    const { keepOffline } = await import('/js/saved.js'), { findWorks } = await import('/js/desk.js'), plain = window.fetch; let now = 0;
    window.parts = { peak: 0, asked: [], fail: true, plain };
    window.fetch = async (u, o) => {
      if (!o?.headers?.['X-MediaShelf-Save']) return plain(u, o);
      const at = new URL(u, location.href).pathname + ' ' + o.headers.Range; parts.asked.push(decodeURIComponent(new URL(u, location.href).searchParams.get('path')) + ' ' + at);
      parts.peak = Math.max(parts.peak, ++now); try { await new Promise((r) => setTimeout(r, 80)); return parts.fail && at.includes('bytes=16777216') ? new Response('', { status: 404 }) : await plain(u, o); } finally { now--; }
    };
    keepOffline(await findWorks(['w3']));
  })()`);
  await until(`!!document.querySelector('.ask [data-r="ok"]')`);
  await check('音声は、軽い版か全部かを選ぶ', /軽い版を保存（約 [\d.]+ MB）/.test(await text('.ask')) && (await text('.ask')).includes('元のまま全部保存'));
  await js(`document.querySelector('.ask [data-r="ok"]').click()`);
  await check('1 つが届かなければ、ほかも止めて理由を出す', await until(`(async () => { const q = (await import('/js/offline.js')).queue.get('w3'); return q?.state === 'error' && q.error.includes('404'); })()`, 15000));
  await js(`parts.fail = false; parts.first = parts.asked.length; import('/js/offline.js').then((m) => m.resumeWifi())`);
  await check('軽い版だけを、並べて受け取る', await until(`(async () => (await import('/js/offline.js')).saved.has('w3'))()`, 15000) && await js(`(async () => {
    const { savedFiles } = await import('/js/offline.js'), files = await savedFiles('w3'), extra = files.find((f) => f.path.endsWith('おまけ.wav')), again = parts.asked.slice(parts.first);
    const r = await fetch('/saved/w3/f/' + extra.i + '?' + new URLSearchParams({ size: extra.stored, part: 8 * 1048576, type: extra.type }), { headers: { Range: 'bytes=8388600-16777223' } }), b = new DataView(await r.arrayBuffer());
    return files.filter((f) => f.open === 'audio').length === 4 && !files.some((f) => f.path.startsWith('wav/')) && extra.type === 'audio/mp4' && extra.stored === 20971643 && r.status === 206 && b.getUint32(0, true) === 8388600 && b.getUint32(b.byteLength - 4, true) === 16777220
      && parts.peak >= 2 && parts.peak <= 4 && again.length === 1 && again[0].endsWith('bytes=16777216-25165823');
  })()`));
  await js(`(async () => { window.fetch = parts.plain; await (await import('/js/offline.js')).removeSaved('w3'); })()`);
  // 止まった保存（2026-12-26 ユーザー指摘「DL が一度できなかったら消せないし、再開できない」）
  const isIn = (id) => `import('/js/offline.js').then((m) => m.saved.has('${id}'))`, rowOf = `document.querySelector('.qbox [data-q="w3"]')`;
  const stuck = (answer) => js(`(async () => { window.fetch = async (u, o) => (o?.headers?.['X-MediaShelf-Save'] ? ${answer} : parts.plain(u, o)); await (await import('/js/offline.js')).enqueueMedia((await (await import('/js/desk.js')).findWorks(['w3']))[0]); })()`);
  await stuck(`new Response('', { status: 404 })`);
  await check('止まった保存は、題名と理由と「再開」が出る', await until(`${rowOf}?.textContent.includes('404') && !!${rowOf}.querySelector('[data-again]') && ${rowOf}.querySelector('.ellipsis').getBoundingClientRect().width > 150`));
  await sleep(600); await js(`IDBDatabase.prototype.plain = IDBDatabase.prototype.transaction; IDBDatabase.prototype.transaction = () => { throw new DOMException('架空の故障', 'UnknownError'); }; ${rowOf}.querySelector('[data-cancel]').click()`);
  await check('端末の保存場所が故障していても、一覧からすぐ消える', await until(`!${rowOf}`) && await js(`JSON.parse(localStorage.getItem('msgo.wipes')).join() === 'w3'`));
  await js(`(async () => { IDBDatabase.prototype.transaction = IDBDatabase.prototype.plain; await (await import('/js/offline.js')).finishWipes(); })()`);
  await check('消し残した中身は、あとで消す', await js(`(async () => localStorage.getItem('msgo.wipes') === '[]' && !(await msgoBox.keys('msgo-saved', 'w3')).length && !(await msgoBox.keys('msgo-saved')).some((k) => k.startsWith('/saved/w3/')))()`));
  await stuck(`new Promise(() => {})`); await until(`!!${rowOf}`); await sleep(700);
  await js(`window.fetch = parts.plain; document.querySelector('[data-act="pause"]')?.click()`); await until(`!!${rowOf}?.querySelector('[data-again]')`); await sleep(600);
  await js(`${rowOf}.querySelector('[data-again]').click()`);
  await check('PC の返事が来ないまま止まっても、「再開」で続きから取れる', await until(isIn('w3'), 15000));
  await js(`import('/js/offline.js').then((m) => m.removeSaved('w3'))`);
  // 止まっている間に PC のファイルが変わった：前のかけらと混ぜない
  await check('変わったファイルのかけらを混ぜない', await js(`(async () => {
    const all = [];
    for (const id of Object.keys(JSON.parse(localStorage.getItem('msgo.saved')))) all.push(...(await msgoBox.keys('msgo-saved', encodeURIComponent(id))).filter((k) => k.startsWith('f/')).map((k) => '/saved/' + encodeURIComponent(id) + '/' + k));
    return all.length > 0 && (await Promise.all(all.map((k) => msgoBox.headOf('msgo-saved', k)))).every((head) => !!head['X-Stamp']);
  })()`));
  // 2026-12-31 ユーザー指摘「保存してるはずなのに、保存してる漫画を読めないときがある」
  const bookOf = (id) => `.book[data-key="work:${id}"]`, reading = `document.querySelector('.reader .spread img')?.naturalWidth > 0`;
  await js(`(async () => { const { enqueue, enqueueMedia } = await import('/js/offline.js'); await enqueueMedia((await (await import('/js/desk.js')).findWorks(['w56']))[0]); await enqueue({ id: 'w5', title: '架空の本' }); })()`);
  await until(isIn('w56'), 15000); await until(isIn('w5'), 15000);
  await until(`document.querySelector('${bookOf('w56')}')`); await press(bookOf('w56'));
  await check('PC の棚にない漫画（新着で保存したもの）も、保存済みから漫画として読む', await until(`location.hash === '#/read/w56' && ${reading} && document.querySelector('.reader [data-k="pos"]').textContent === '1 / 5'`));
  await js(`document.querySelector('.reader [data-act="pages"]').click()`);
  await check('その漫画の、ページの一覧も端末の絵で出る', await until(`document.querySelectorAll('.thumbs img').length === 5 && [...document.querySelectorAll('.thumbs img')].every((i) => i.naturalWidth > 0 && i.getAttribute('src').startsWith('/saved/w56/'))`));
  await js(`history.back()`); await until(`location.hash === '#/saved' && !document.querySelector('.reader')`);
  await js(`fetch('/api/mock/gone?ids=w5')`); await press(bookOf('w5'));
  await check('PC で移した・消した漫画も、保存した分で読める', await until(`location.hash === '#/read/w5' && ${reading}`));
  await js(`history.back()`); await until(`location.hash === '#/saved' && !document.querySelector('.reader')`);
  await js(`fetch('/api/mock/gone?ids=w5&locked=1')`); await press(bookOf('w5'));
  await check('鍵付きのコレクションに入れた漫画は、保存してあっても出さない', await until(`document.querySelector('.reader .loading')?.textContent.includes('読めませんでした')`));
  await until(`!document.querySelector('.reader')`); await js(`fetch('/api/mock/gone')`);
  await js(`import('/js/offline.js').then((m) => m.removeSaved('w5'))`);
  // iPhone は、離れて戻ると、保存場所のつながりが切れていることがある
  await check('保存場所のつながりが切れていても、開き直して読む。20 枚読んでも、開くのは 1 回', await js(`(async () => {
    const { find } = await import('/js/kept.js'), real = IDBDatabase.prototype.transaction, open = IDBFactory.prototype.open, page = '/saved/w56/f/0/0'; let cut = 1, opens = 0;
    IDBFactory.prototype.open = function (...a) { opens++; return open.apply(this, a); };
    await find('msgo-saved', page); const before = opens;
    for (let i = 0; i < 20; i++) if (!(await find('msgo-saved', page))) return false;
    const steady = opens === before;
    IDBDatabase.prototype.transaction = function (...a) { if (cut-- > 0) throw new DOMException('架空の切断', 'InvalidStateError'); return real.apply(this, a); };
    try { return steady && (await find('msgo-saved', page))?.status === 200 && cut < 0; } finally { IDBDatabase.prototype.transaction = real; IDBFactory.prototype.open = open; }
  })()`) === true);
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
  await js(`document.querySelector('.fview .topbar [aria-label="文の中を探す"]').click()`);
  await js(`(() => { const i = document.querySelector('.fview .findbar input'); i.value = '文章'; i.dispatchEvent(new Event('input')); })()`);
  await check('文字の画面で、文の中を探す', await until(`document.querySelector('.fview .fd-count').textContent === '1 / 1'`)
    && await js(`[...CSS.highlights.get('msgo-find-now')][0].getBoundingClientRect().top >= document.querySelector('.fview > .findbar').getBoundingClientRect().bottom`));
  await js(`document.querySelector('.fview .findbar input').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))`);
  await check('Esc は探す帯だけを閉じる', await js(`!!document.querySelector('.fview') && document.querySelector('.fview > .findbar').hidden`));
  await js(`history.back()`); await sleep(300);
  await go('#/saved'); await until(`document.querySelector('.dwork')`); await js(`document.querySelector('[data-kinds] [data-v=""]').click()`); await sleep(200);
  const kept = await js(`Object.keys(JSON.parse(localStorage.getItem('msgo.saved'))).length`);
  await menu(`.dwork[data-id="${movie}"]`); await item('この端末から消す'); await js(`document.querySelector('.ask [data-r="ok"]').click()`); await sleep(500);
  await check('端末から消す', (await js(`Object.keys(JSON.parse(localStorage.getItem('msgo.saved'))).length`)) === kept - 1 && (await js(`msgoBox.keys('msgo-saved', '${movie}').then((k) => k.length)`)) === 0);
  await send('Page.reload'); await sleep(500); await until(`document.querySelector('.nav')`);
  await go('#/saved/w8'); await until(`document.querySelector('.list.rows .item')`); await js(`document.querySelector('.list.rows .item').click()`);
  await check('起動してすぐ（フォルダーの画面を開く前）、保存した絵を開く', await until(`document.querySelector('.fv-img')?.naturalWidth > 0`));
  await js(`history.back()`); await sleep(300);

  await go('#/files'); await until(`document.querySelector('.list.files')`);
  await check('公開フォルダーの一覧に作品を出さない', (await js(`document.querySelectorAll('.list.files .item').length`)) === 2);
  await go('#/transfer'); await until(`document.querySelector('[data-files-roots] a')`); await check('PC へ送る', true);

  // ---------- つながりが途切れたとき（2026-12-23） ----------
  const torn = await js(`fetch('/api/shelf/works?group=work').then((r) => r.json()).then((r) => r.items.filter((x) => x.pages > 6 && !x.bundle).at(-1)?.id)`);
  await js(`fetch('/api/mock/page-down?n=2&times=2')`); await js(`fetch('/api/mock/page-down?n=4&times=99')`);
  await go('#/read/' + encodeURIComponent(torn)); await until(`document.querySelector('.reader .spread img')?.naturalWidth > 0`);
  const page = (n) => js(`(() => { const s = document.querySelector('.reader .slider'); s.value = '${n}'; s.dispatchEvent(new Event('input')); s.dispatchEvent(new Event('change')); })()`);
  await page(3);
  await check('ページが一度届かなくても、読み直して出す', await until(`document.querySelector('.reader .spread:not(.leaving) img')?.alt === '3 ページ' && document.querySelector('.reader .spread:not(.leaving) img').naturalWidth > 0`, 8000));
  await page(5);
  await check('ページが届かないままなら、白いままにせず知らせる', await until(`document.querySelector('.reader .page-fail')?.textContent.includes('5 ページを読めませんでした')`, 10000));
  await js(`fetch('/api/mock/page-down?n=4&times=0')`); await js(`document.querySelector('.page-fail button').click()`);
  await check('「もう一度読む」で出る', await until(`!document.querySelector('.page-fail') && document.querySelector('.reader .spread:not(.leaving) img')?.naturalWidth > 0`));
  await go('#/files/1'); await until(`document.querySelector('[data-act="upload"]')`); await js(`fetch('/api/mock/upload-down')`);
  await js(`document.querySelector('[data-act="upload"]').click()`);
  await js(`(() => { const i = document.querySelector('body > input[type="file"]'); const d = new DataTransfer(); d.items.add(new File([new Uint8Array(600000)], '架空の送り物.jpg', { type: 'image/jpeg' })); i.files = d.files; i.dispatchEvent(new Event('change')); })()`);
  await check('送る途中で PC が 503 を返しても、つなぎ直して送り終える', await until(`document.querySelector('[data-uploads]')?.textContent.includes('PC に保存しました') || document.body.textContent.includes('PC へ送り終わりました')`, 12000) && !(await js(`document.body.textContent.includes('送れませんでした')`)));
  // 60 件より多いときの続き・届け方
  await js(`fetch('/api/mock/made?add=70')`);
  await go('#/create/results'); await until(`document.querySelectorAll('.dwork').length === 60`); await js(`fetch('/api/mock/made?add=5')`);
  const all = await js(`document.querySelector('.note').textContent`);
  await js(`document.querySelector('[data-act="next"]').click()`); await until(`document.querySelectorAll('.dwork').length > 60`);
  const shown = await js(`[...document.querySelectorAll('.dwork')].map((x) => x.dataset.id)`);
  await check(`続きを出す間に増えても、同じ絵を 2 回並べない（${all.trim()}）`, shown.length > 60 && new Set(shown).size === shown.length);
  await js(`localStorage.setItem('msgo.wanted', JSON.stringify([{ type: 'create', at: Math.floor(Date.now() / 1000) - 300, asked: Date.now() - 20000 }])); document.dispatchEvent(new Event('visibilitychange'))`);
  await check('一度に 60 枚より多くできても、全部端末に届く', await until(`Object.keys(JSON.parse(localStorage.getItem('msgo.saved') ?? '{}')).filter((k) => k.startsWith('gen:')).length >= 75`, 40000));
  // 保存できない間（空きがない・一瞬つながらない）は、受け取り終わりにしない
  const askMade = `(localStorage.setItem('msgo.wanted', JSON.stringify([{ type: 'create', at: Math.floor(Date.now() / 1000) - 300, asked: Date.now() - 20000 }])), document.dispatchEvent(new Event('visibilitychange')))`;
  await until(`JSON.parse(localStorage.getItem('msgo.queue') ?? '[]').length === 0 && JSON.parse(localStorage.getItem('msgo.wanted') ?? '[]').length === 0`, 20000);   // 75 件目のあとも届いている途中のことがある
  const deliveredBefore = await js(`Object.keys(JSON.parse(localStorage.getItem('msgo.saved'))).length`);
  await js(`(async () => { await fetch('/api/mock/made?add=2'); window.realRoom = navigator.storage.estimate; Object.defineProperty(navigator.storage, 'estimate', { configurable: true, value: async () => { window.askedRoom = true; return { quota: 1, usage: 1 }; } }); ${askMade}; })()`);
  await until(`window.askedRoom`, 10000); await sleep(600);
  await check('保存できなかった分は、あとで受け取るために残す', (await js(`JSON.parse(localStorage.getItem('msgo.wanted')).length`)) === 1);
  await js(`(Object.defineProperty(navigator.storage, 'estimate', { configurable: true, value: () => window.realRoom.call(navigator.storage) }), document.dispatchEvent(new Event('visibilitychange')))`);
  await check('保存できるようになったら、残りが届く', await until(`Object.keys(JSON.parse(localStorage.getItem('msgo.saved'))).length === ${deliveredBefore + 2}`, 30000));
  // 家と外を行き来する
  const moveTo = async (place) => { await fetch(`http://127.0.0.1:${PORT}/api/mock/place`, { method: 'POST', body: JSON.stringify({ place }) }); await js(`window.dispatchEvent(new Event('online'))`); };
  await go('#/gallery'); await until(`document.querySelector('.mcard')`); await moveTo('away');
  await check('家を出てつながり直すと、外出先の決まりになる', await until(`document.querySelector('.screen').textContent.includes('外出先です')`));
  await moveTo('home');
  await check('家に戻ると、元の画面に戻る', await until(`document.querySelectorAll('.mcard').length === 6 && !document.querySelector('.screen').textContent.includes('外出先です')`));

  // ---------- 整理でよく消す作者なので、止めたもの ----------
  await go('#/desk/collect'); await until(`document.querySelector('.job')`);
  const sections = () => js(`[...document.querySelectorAll('[data-jobs] .section-title')].map((h) => h.textContent).join()`);
  await check('止めたものは、取れなかったものと分けて出す', (await sections()) === '保存しています（2）,取れなかったもの（1）,整理でよく消す作者なので、止めたもの（1）');
  await press('.job[data-id="j4"]'); await until(`document.querySelector('.ask .item')`); await item('それでも保存する');
  await check('「それでも保存する」で、保存に回る', await until(`document.querySelectorAll('[data-jobs] .section-title').length === 2`) && (await sections()) === '保存しています（3）,取れなかったもの（1）');
  const tileOf = (id) => js(`document.querySelector('.dwork[data-id="${id}"]')?.getAttribute('aria-label') ?? ''`);
  await go('#/desk/site?s=pawchive'); await until(`document.querySelector('.dwork[data-id="s3"]')`);
  await check('題名の下に、投稿日と作者を出す（作者が分からなければ、投稿日だけ）', (await js(`['s0', 's4'].map((id) => document.querySelector('.dwork[data-id="' + id + '"] .a').textContent).join()`)) === '12/30・架空の星屑,12/30');
  await press('.dwork[data-id="s3"]');
  await check('サイトの一覧でも、止めたと分かる', await until(`document.querySelector('.dwork[data-id="s3"]').getAttribute('aria-label').includes('止めました')`) && await js(`document.body.textContent.includes('もう一度押すと保存します')`));
  await sleep(700); await press('.dwork[data-id="s3"]'); await sleep(300);
  await check('もう一度押すと保存する', (await tileOf('s3')).includes('保存します') && !(await tileOf('s3')).includes('止めました'));

  // ---------- PC で切った機能 ----------
  const features = async (keys) => { await js(`fetch('/api/mock/off?keys=${keys}')`); await send('Page.reload'); await sleep(500); await until(`document.querySelector('.nav') && (document.querySelector('.nav [aria-disabled]') !== null) === ${keys !== ''}`); };
  await features('collect,create');
  await go('#/gallery');
  await check('切った機能は、下のメニューに淡色で残る', (await js(`[...document.querySelectorAll('.nav a')].map((a) => a.dataset.tab + (a.getAttribute('aria-disabled') ? '-' : '')).join()`)) === 'gallery,saved,resume,collect-,create-');
  await js(`document.querySelector('.nav [data-tab="create"]').click()`); await sleep(200);
  await check('押すと、移らずに理由を出す', (await js(`location.hash`)) === '#/gallery' && (await js(`document.body.textContent.includes('PC の設定で切っています')`)));
  await js(`document.querySelector('.menu-btn').click()`); await sleep(350);
  await check('サイドバーには出さない（新着の整理は残る）', (await js(`[...document.querySelectorAll('.drawer a')].map((a) => a.dataset.place).filter((k) => ['collect', 'create', 'results', 'inbox'].includes(k)).join()`)) === 'inbox');
  await features('');
  await check('入れ直すと元に戻る', (await js(`document.querySelectorAll('.nav [aria-disabled]').length`)) === 0);

  // ---------- 本の画面：2 本指で拡大している間に、3 本目の指が触れた ----------
  await go('#/read/w3'); await until(`document.querySelector('.reader .spread img')?.naturalWidth > 0`);
  const touch = (type, ...at) => send('Input.dispatchTouchEvent', { type, touchPoints: at.map(([x, y], id) => ({ x, y, id })) });
  const placed = () => js(`document.querySelector('.reader .spread:not(.leaving)').style.transform`);
  await touch('touchStart', [150, 400]); await touch('touchStart', [150, 400], [250, 400]); await touch('touchMove', [100, 400], [300, 400]); await sleep(80);
  const zoomed = await placed();
  await touch('touchStart', [100, 400], [300, 400], [200, 650]); await touch('touchMove', [100, 400], [300, 400], [215, 670]); await sleep(80);
  await check('拡大中に 3 本目の指が触れても、絵が飛ばない', /scale\(2/.test(zoomed) && (await placed()) === zoomed);
  await touch('touchEnd'); await go('#/settings');

  // ---------- 即売会（仮の PC にはないので、返事だけを作る） ----------
  await js(`(() => { window.realFetch = fetch; window.board = { event: 'c1', title: '架空の即売会', dataVersion: null, allCount: 0, events: [{ id: 'c1', title: '架空の即売会', days: '' }], days: [{ day: 1, date: '2026-12-30' }], halls: [{ id: 'e1', name: '東1ホール' }], plan: {},
    circles: [{ id: 1, day: 1, hall: 'e1', place: '東ア01a', name: '架空サークル', author: '灯台工房', genre: '創作', mark: 'want', cut: 'v1', creator: '灯台工房', face: '5-v1' },
      { id: 2, day: 1, hall: 'e1', place: '東ア02a', name: '架空の絵のある人', author: '架空', genre: '創作', mark: 'want', shots: ['1-a'], news: ['1-a'], samples: ['1-a', '2-a'] },
      { id: 3, day: 1, hall: 'e1', place: '東ア03a', name: '架空の通販の人', author: '架空', genre: '創作', mark: 'must', shots: ['1-a'], works: [{ key: 'ab', site: 'melonbooks', name: '架空の通販', url: 'https://example.com/w', saved: true, shop: true }] }] };
    window.fetch = (u, o) => { const p = String(u); return p === '/api/comike' || p.startsWith('/api/comike?') ? Promise.resolve(new Response(JSON.stringify(board), { headers: { 'Content-Type': 'application/json' } })) : p.startsWith('/api/comike/') ? Promise.resolve(new Response('', { status: 500 })) : realFetch(u, o); }; })()`);
  await js(`import('/js/comike-data.js').then((x) => { window.m0 = x; })`);
  await go('#/comike'); await until(`document.querySelector('.crow')`);
  await check('即売会：保存できなかった絵があれば、そう知らせる', await until(`/(絵を|あと) 13 (枚|件)/.test(document.querySelector('.saverow')?.textContent ?? '')`));
  const slots = (n) => js(`[...document.querySelectorAll('.crow')[${n}].querySelectorAll('.cslot')].map((s) => s.dataset.kind ? s.dataset.kind + (s.querySelector('b')?.textContent ?? '') : '-').join(' ')`);
  await check('即売会：お品書き・新刊・カットを、種類の札を付けて並べる。前に「サンプル」として入れた絵は新刊に続け、新刊がなければ通販の絵を出す', (await slots(1)) === 'menuお品書き new新刊 3 -' && (await slots(2)) === 'menuお品書き new通販 -', async () => `${await slots(1)} / ${await slots(2)}`);
  await check('即売会：行の頭に作者のアイコンを出し、なければ名前の頭文字を出す', await until(`document.querySelector('.crow .cface img')?.naturalWidth > 0`) && (await js(`[...document.querySelectorAll('.crow .cface')].map((f) => f.textContent + (f.querySelector('img') ? '+' : '')).join()`)) === '灯+,架,架');
  const seen = () => js(`[...document.querySelectorAll('.cview .title, .cview .cv-kinds [aria-pressed="true"]')].map((x) => x.textContent).join('|')`);
  await js(`document.querySelectorAll('.crow')[1].querySelector('[data-kind="menu"]').click()`);
  await check('即売会：絵を押すと、行を開かずに大きく見る', await until(`document.querySelector('.cview .fv-img')?.naturalWidth > 0`) && (await seen()).includes('02a') && (await js(`location.hash`)) === '#/comike');
  await js(`document.querySelector('.cview [data-go="1"]').click()`);
  await check('即売会：次へは、次のサークルの同じ種類の絵', (await seen()).includes('03a') && (await seen()).endsWith('お品書き'));
  await js(`document.querySelector('.cview [data-kind="new"]').click()`);
  await check('即売会：代わりに出した通販の絵は、そうだと分かる', await js(`document.querySelector('.cv-from').textContent.includes('架空の通販')`));
  await js(`document.querySelector('.cview .cv-res').click()`);
  await js(`document.querySelector('.ask [data-yen="1000"]').click()`);
  await check('即売会：絵を見たまま、買えたかと金額を付けられる', (await js(`document.querySelector('.cv-res').textContent`)) === '買えた　1,000 円' && await js(`!document.querySelector('.ask') && !!document.querySelector('.cview .fv-img') && !!m0.comike.byId.get(3).visited`));
  await js(`import('/js/comike-data.js').then((m) => { m.changeCircle(m.comike.byId.get(3), { buys: '', visited: false }); })`);
  await js(`history.back()`);
  await check('即売会：戻ると、一覧に戻る', await until(`!document.querySelector('.cview')`) && (await js(`location.hash`)) === '#/comike');
  await js(`document.querySelector('[data-act="pics"]').click()`);
  await check('即売会：小さい行に切り替えられる', await until(`!document.querySelector('.cslot') && document.querySelectorAll('.crow').length === 3`));
  await js(`document.querySelector('[data-act="pics"]').click()`);
  // 結果の書き方・読み方は PC（tests/MediaShelf.Collecting.Tests/ComikeResultTests.cs）と同じ
  const results = await js(`(() => { const r = (outcome, paid = null, consigned = null, got = false, skip = false) => ({ outcome, paid, consigned, got, skip });
    return [r('bought', 1500), r('bought', 0), r('bought'), r('missed'), r('missed', null, true), r('missed', null, false), r('missed', null, null, true), r('missed', null, true, true), r('missed', null, false, true), r('missed', null, null, false, true)].map((x) => { const line = m0.withResult('', x);
      return line + '=' + m0.resultText(x) + (JSON.stringify(m0.resultOf(line)) === JSON.stringify(x) && m0.withResult('✓ 買えた 99円', x) === line && m0.withResult(line, m0.NO_RESULT) === '' && m0.isMissing({ buys: line }) === (x.outcome === 'missed' && !x.got && !x.skip) ? '' : ' 違う'); }).join('/'); })()`);
  await check('即売会：買えた・買えなかった・委託・入手できた・買わないを、PC と同じ 1 行で覚える', results === '✓ 買えた 1500円=買えた　1,500 円/✓ 買えた 0円=買えた　0 円/✓ 買えた=買えた　金額はまだ/✕ 買えなかった=買えなかった/〒 委託あり=買えなかった　委託あり/✕ 委託なし=買えなかった　委託なし/✓✕ 買えなかった=買えなかった　入手できた/✓✕〒 委託あり=買えなかった　入手できた/✓✕ 委託なし=買えなかった　入手できた/✕ 買わない=買えなかった　買わない');
  // 数え方と見出しは PC（ComikeReviewTests.cs）と同じ：買うつもりだったのは ◎ だけ
  await check('即売会：使った額と、◎ のうち買えた数を、PC と同じに数える', (await js(`(() => { const list = [['must', '✓ 買えた 1500円'], ['must', '✓ 買えた'], ['must', '✕ 買えなかった'], ['must', '✕ 買わない'], ['must', '✓✕ 買えなかった'], ['must', ''], ['want', '✓ 買えた 500円'], ['extra', '✓ 買えた 800円'], ['want', '✕ 買えなかった'], ['maybe', '']].map(([mark, buys]) => ({ mark, buys }));
    const t = m0.tallyOf(list); return [t.must, t.bought, t.missed, t.settled, t.left, t.extra, t.spent, t.noPrice].join() + '|' + m0.noteOf(t).join('／') + '|' + list.map(m0.groupOf).join(); })()`)) === '6,2,1,2,1,2,2800,1|◎ 6 のうち 買えた 2・買えなかった 1・まだ 1／追加で買った 2／金額を入れていない 1|bought,bought,unknown,skip,got,left,extra,extra,other,');
  await check('即売会：前の版で書いた品物の印（✓・✕・〒・✓✕）からも、PC と同じに読む', (await js(`['', '新刊 500\\n既刊 300', '✓ 新刊 500\\n✕ 既刊 300', '✔無料配布', '✕ 新刊 500', '〒 新刊 500', '✓〒 新刊 500', '✓✕ 新刊 500', '✓✕〒 新刊 500', '✓✕ 新刊 500\\n✕ 既刊 300', '買えた 500円'].map((t) => { const r = m0.resultOf(t); return [r.outcome, r.paid ?? '-', r.consigned ?? '-', r.got].join(); }).join('/')`))
    === ',-,-,false/,-,-,false/bought,500,-,false/bought,-,-,false/missed,-,-,false/missed,-,true,false/missed,-,true,false/missed,-,-,true/missed,-,true,true/missed,-,-,false/,-,-,false');
  await check('即売会：前の版で書いた品物は残し、結果を外すと、その印も外す', (await js(`(() => { const old = '✓ 新刊 500\\r\\n既刊 300', bought = m0.withResult(old, { ...m0.NO_RESULT, outcome: 'bought', paid: 800 }); return [bought, m0.oldItems(bought), m0.withResult(bought, m0.NO_RESULT)].join('|'); })()`)) === '✓ 新刊 500\n既刊 300\n✓ 買えた 800円|新刊 500 円・既刊 300 円|新刊 500\n既刊 300');
  // 品物の読み方は PC（ComikeBuysTests.cs）と同じ
  await check('即売会：前の版で書いた品物の値段と数を、PC と同じに読む', (await js(`['新刊セット 1500', '新刊セット　１，５００円', '既刊 ¥500×2', '既刊 500 x 3冊', 'ポストカード 50円', '新刊1000', '既刊3冊 1500', 'vol.2 500円', '800', '新刊 C109', '既刊 vol 3', '既刊 2冊', '番号 123456789', '✓✕ 新刊セット 1500 https://example.com/item/200', '〒 https://example.com/9'].map(m0.oldItems).join('/')`))
    === '新刊セット 1,500 円/新刊セット 1,500 円/既刊 ×2 1,000 円/既刊 ×3 1,500 円/ポストカード 50 円/新刊 1,000 円/既刊3冊 1,500 円/vol.2 500 円/800 円/新刊 C109/既刊 vol 3/既刊 2冊/番号 123456789/新刊セット 1,500 円/example.com');
  await check('即売会：開催の途中は、今日か次の開催日を出し、終わった日を淡くする', (await js(`Promise.all([import('/js/comike.js'), import('/js/comike-data.js')]).then(([m, d]) => { const kept = d.comike.board, on = (n) => { const t = new Date(Date.now() + n * 864e5); return t.getFullYear() + '-' + String(t.getMonth() + 1).padStart(2, '0') + '-' + String(t.getDate()).padStart(2, '0'); };
    const at = (...days) => { d.comike.board = { days: days.map((n, i) => ({ day: i + 1, date: on(n) })) }; return (m.dayNow() ?? '-') + ':' + days.map((_, i) => (m.isPast(i + 1) ? 'x' : 'o')).join(''); };
    const r = [at(-1, 0, 1), at(-1, 1), at(1, 2), at(-2, -1)].join(' '); d.comike.board = kept; return r; })`)) === '2:xoo 2:xo -:oo -:oo');
  // 回る順は PC（tests/MediaShelf.Collecting.Tests/ComikeRouteTests.cs）と同じ図・同じ答え
  await js(`(() => { const desks = []; for (let b = 0; b < 4; b++) for (let n = 0; n < 16; n++) { const row = n % 8; desks.push([150 + b * 200 + (n > 7 ? 20 : 0), 100 + row * 56 + (row > 3 ? 30 : 0), 20, 56, 'ABCD'[b], n + 1, 1, 0, 0, '']); }
    window.plan = { view: [0, 0, 1000, 700], desk: 20, desks, buildings: [[[[500, 0], [530, 0], [530, 420], [500, 420]]]], structures: [], lines: [], labels: [], toilets: [] }; })()`);
  const route = (o) => js(`import('/js/comike-route.js').then((m) => { const at = (b, n) => plan.desks[b * 16 + n - 1].slice(0, 4);
    const stops = [[1, 0, 2, 2], [2, 3, 10, 3], [3, 1, 12, 1], [4, 0, 15, 3], [5, 2, 5, 2], [6, 1, 3, 1], [7, 3, 1, 2]].map(([id, b, n, rank]) => ({ id, rect: at(b, n), rank }));
    const r = m.planRoute(plan, plan.desks, stops, ${o}); return r.legs.map((l) => l.id + ':' + (l.meters ?? '-') + ':' + l.path.length).join(' ') + ' > ' + (r.goal?.meters ?? '-') + ' = ' + r.meters + ' ' + r.mustMeters; })`);
  const same = async (name, pairs) => { const bad = []; for (const [o, want] of pairs) { const got = await route(o); if (got !== want) bad.push(`${o} → ${got}`); } await check(name, !bad.length, async () => bad.join(' / ')); };
  await same('即売会：回る順を、PC と同じに並べる', [["{ order: 'near' }", '2:-:0 7:5:4 5:17:4 3:10:5 6:13:4 4:13:3 1:17:4 > - = 75 58'], ['{}', '2:-:0 4:35:5 1:17:4 6:14:5 3:13:4 5:10:4 7:17:5 > - = 106 35'],
    ["{ from: at(2, 16), order: 'near' }", '5:9:4 3:10:5 6:13:4 4:13:3 1:17:4 7:30:5 2:5:4 > - = 97 97'], ["{ from: at(2, 16), first: 1, order: 'near' }", '1:29:4 4:17:4 6:13:3 3:13:4 5:10:4 7:17:5 2:5:4 > - = 104 104']]);
  await same('即売会：始める所・終わる所・◎→○→△・広い通路・自分で直した順も、PC と同じ', [["{ from: [60, 650, 0, 0], goal: [960, 60, 0, 0], order: 'near' }", '4:9:3 1:17:4 6:14:5 3:13:4 5:10:4 7:17:5 2:5:4 > 9 = 94 85'], ["{ order: 'mark' }", '2:-:0 4:35:5 1:17:4 5:28:6 7:17:5 6:25:4 3:13:4 > - = 135 35'],
    ["{ from: [60, 650, 0, 0], order: 'near', wide: true }", '4:9:3 1:17:4 6:14:5 3:13:4 5:10:4 7:17:5 2:5:4 > - = 85 85'], ['{ manual: [7, 1, 99, 4] }', '2:-:0 7:5:4 5:17:4 3:10:5 6:13:4 1:14:4 4:17:4 > - = 76 76'],
    ['{ manual: [7, 1, 4], from: at(2, 16), goal: [60, 650, 0, 0] }', '2:21:4 7:5:4 5:17:4 3:10:5 6:13:4 1:14:4 4:17:4 > 9 = 106 97']]);
  const res = () => js(`document.querySelector('.cres').innerText.replace(/\\s+/g, ' ').trim() + '|' + [...document.querySelectorAll('.cres [aria-pressed="true"]')].map((b) => b.textContent).join() + '|' + (m0.comike.byId.get(2).buys ?? '')`), hit = (selector) => js(`document.querySelector('${selector}').click()`);
  await go('#/comike/2'); await until(`document.querySelector('.cres-top')`);
  await hit('.cres [data-act="bought"]');
  await check('即売会：「買えた」を押すと、その場で出した金額を聞く', (await js(`document.querySelector('.ask .cres-head').innerText.includes('いくら出しましたか？') && !document.querySelector('.ask [data-lost]')`)) && (await res()) === '買えた 買えなかった 回った 出した金額 入れる|買えた,回った|✓ 買えた');
  const type2 = (text) => js(`(() => { document.querySelector('.ask .cres-in input').value = '${text}'; document.querySelector('.ask form').requestSubmit(); })()`);
  await type2('たくさん');
  await check('即売会：数字でない金額は、入れずに知らせる', await js(`!document.querySelector('.ask .err').hidden`) && (await res()).endsWith('|✓ 買えた'));
  await type2('１，８００円');
  await check('即売会：書いた金額が入る（回ったことにもなる）', (await res()) === '買えた 買えなかった 回った 出した金額 1,800 円|買えた,回った|✓ 買えた 1800円' && await js(`!document.querySelector('.ask')`));
  await hit('.cres [data-act="missed"]');
  await check('即売会：「買えなかった」にすると、委託があるかと、探す店を出す', (await res()) === '買えた 買えなかった 回った 委託は ある ない あとは 買わない 入手できた 一覧には、店の商品が載っていません。店で探せます。 BOOTH で探す メロンブックスで探す とらのあなで探す|買えなかった,回った|✕ 買えなかった');
  await hit('.cres [data-consigned="no"]');
  await check('即売会：委託が「ない」なら、店は出さない。もう一度押すと外れる', (await res()) === '買えた 買えなかった 回った 委託は ある ない あとは 買わない 入手できた|買えなかった,回った,ない|✕ 委託なし' && (await hit('.cres [data-consigned="no"]'), await res()).endsWith('|✕ 買えなかった'));
  await hit('.cres [data-consigned="yes"]'); await hit('.cres [data-act="got"]');
  await check('即売会：「入手できた」にすると、買えなかった数には入らない', (await res()) === '買えた 買えなかった 回った 委託は ある ない あとは 買わない 入手できた|買えなかった,回った,ある,入手できた|✓✕〒 委託あり' && await js(`!m0.isMissing(m0.comike.byId.get(2))`));
  await hit('.cres [data-act="skip"]');
  await check('即売会：「買わない」にすると、店は出さず、買えなかった数にも入らない。もう一度押すと外れる', (await res()) === '買えた 買えなかった 回った 委託は ある ない あとは 買わない 入手できた|買えなかった,回った,買わない|✕ 買わない' && await js(`!m0.isMissing(m0.comike.byId.get(2))`) && (await hit('.cres [data-act="skip"]'), await res()).endsWith('|✕ 買えなかった'));
  await check('即売会：詳しい画面の絵は、種類で分けずに続けて並べ、札で見分ける', (await js(`[...document.querySelectorAll('.cshots .cshot b')].map((b) => b.textContent).join()`)) === 'お品書き,新刊,新刊,新刊' && await js(`document.querySelectorAll('.cshots').length === 1`));
  // 振り返り：買えなかったもの → 追加で買ったもの → 買えたもの の順に、見出しごとに出す（◎ は 3 だけ）
  await js(`(m0.setResult(m0.comike.byId.get(3), { ...m0.NO_RESULT, outcome: 'missed', consigned: true }), m0.setResult(m0.comike.byId.get(1), { ...m0.NO_RESULT, outcome: 'bought', paid: 700 }), true)`);
  await go('#/comike'); await until(`document.querySelectorAll('.crow').length === 3`); await js(`document.querySelector('.cdays a:last-child').click()`); await until(`location.hash === '#/comike/review'`);
  const review = () => js(`[...document.querySelectorAll('.body section')].map((s) => s.querySelector('h2').textContent + ':' + [...s.querySelectorAll('.crow')].map((r) => r.dataset.id).join()).join('|')`);
  await check('即売会：振り返りで、使った額と、買えなかったものから順に出す', await until(`document.querySelectorAll('.crow').length === 3`) && (await review()) === '買えなかった　委託あり1:3|追加で買った1:1|◎ のほかで、買えなかった1:2'
    && (await js(`document.querySelector('.csums').innerText.replace(/\\s+/g, ' ').trim()`)) === '12/30（水） 700 円 ◎ 1 のうち 買えた 0・買えなかった 1 追加で買った 1' && (await js(`document.querySelector('.crow .cdone.lost').textContent`)) === '〒');
  await hit('.crow .cdone'); await js(`[...document.querySelectorAll('.ask [data-lost]')].at(-1).click()`);
  await until(`(() => { const s = [...document.querySelectorAll('.body section')]; return s.length === 3 && s[0].querySelector('h2').textContent.startsWith('追加で') && s.every((x) => x.querySelector('.crow')); })()`); const given = await review(); await sleep(420); await js(`document.querySelector('.note-toast button').click()`);
  await check('即売会：振り返りから「買わない」にすると、見出しが替わる。元に戻せる', given === '追加で買った1:1|買わないことにした1:3|◎ のほかで、買えなかった1:2' && await until(`document.querySelector('.body h2').textContent === '買えなかった　委託あり1'`) && await js(`m0.comike.byId.get(3).buys === '〒 委託あり'`),
    async () => `${given} / ${await review()} / ${await js(`m0.comike.byId.get(3).buys + ' / 知らせ：' + (document.querySelector('.note-toast')?.textContent ?? 'なし')`)}`);
  await js(`(m0.setResult(m0.comike.byId.get(3), m0.NO_RESULT), m0.setResult(m0.comike.byId.get(1), m0.NO_RESULT), true)`);
  await go('#/comike/2'); await until(`document.querySelector('.cres-top')`); await hit('.cres [data-act="missed"]');
  await check('即売会：もう一度押して外すと、「回った」も外れる', (await res()) === '買えた 買えなかった 回った||');
  await go('#/comike'); await until(`document.querySelectorAll('.crow').length === 3`);
  const choose = (what) => js(`document.querySelector('.ask ${what}').click()`), rowDone = (n) => js(`document.querySelectorAll('.crow')[${n}].querySelector('.cdone').click()`);
  await rowDone(1);
  await check('即売会：行の丸いボタンで、金額と、買えなかったときの委託を選べる', (await js(`[...document.querySelectorAll('.ask .btn')].map((b) => b.textContent).join()`)) === '500 円,1,000 円,1,500 円,2,000 円,3,000 円,5,000 円,決定,金額はあとで,委託あり,委託なし,分からない,買わない,回っただけ,閉じる' && (await js(`location.hash`)) === '#/comike');
  await choose('[data-yen="2000"]');
  await check('即売会：付けると、行が淡くなり、その日に使った額を出す（◎ のほかで買ったものは「追加」に数える）', await js(`document.querySelectorAll('.crow')[1].classList.contains('done') && location.hash === '#/comike' && document.querySelectorAll('.crow')[1].textContent.includes('買えた　2,000 円') && document.querySelector('.csum').textContent === '使った 2,000 円' && document.querySelector('.ctotal').textContent === '◎ 1 のうち 買えた 0・まだ 1　追加で買った 1　回った 1/3'`));
  const showing = (v) => js(`(() => { const s = document.querySelector('[data-show]'); s.value = '${v}'; s.dispatchEvent(new Event('change')); })()`);
  await showing('todo'); await check('即売会：まだ回っていない所だけを出せる', await until(`document.querySelectorAll('.crow').length === 2`));
  const undo = async () => { await sleep(420); await js(`document.querySelector('.note-toast button').click()`); await sleep(420); };   // 入れ替わってすぐのタップは、続けて届いたものとみなして受けない
  await rowDone(0); await choose('[data-act="visit"]'); await sleep(120); await hit('.crow .cdone'); await hit('.note-toast button');
  await check('即売会：付けて消えた行は、1 つだけ（続けて押しても、次の行のシートは開かない）。元に戻せる', await js(`!document.querySelector('.ask')`) && await until(`document.querySelectorAll('.crow').length === 1 && document.querySelector('.note-toast button')?.textContent === '元に戻す'`));
  await sleep(420);
  await check('即売会：出たばかりの「元に戻す」には、続けて届いたタップが当たらない', await js(`!!document.querySelector('.note-toast button') && document.querySelectorAll('.crow').length === 1`));
  await undo();
  await check('即売会：元に戻すと、行も戻る', await until(`document.querySelectorAll('.crow').length === 2 && !document.querySelector('.note-toast')`)); await showing('fav');
  await check('即売会：PC につながらない間の印と記録は、1 つにまとめて残す', await js(`(() => { const p = JSON.parse(localStorage.getItem(Object.keys(localStorage).find((k) => k.includes('comike.pending')))).filter((x) => x.id === 2); return p.length === 1 && p[0].visited === true && p[0].buys === '✓ 買えた 2000円' && p[0].memo === undefined; })()`));
  await js(`(m0.setResult(m0.comike.byId.get(2), { ...m0.NO_RESULT, outcome: 'bought', paid: 500 }), m0.setResult(m0.comike.byId.get(3), { ...m0.NO_RESULT, outcome: 'bought' }), true)`);
  await go('#/settings'); await go('#/comike/plan');   // なくした「準備」を開いたままの端末
  await check('即売会：一覧の上に、その日に使った額と、金額を入れていないものの数を出す。なくした「準備」の画面からは、一覧へ移る', await until(`location.hash === '#/comike' && document.querySelector('.csum')?.textContent === '使った 500 円'`) && (await js(`document.querySelector('.ctotal').textContent`)).includes('金額を入れていない 1') && await js(`!document.querySelector('.chead a')`), () => js(`location.hash + ' ' + document.querySelector('.csum')?.textContent + ' ' + document.querySelector('.ctotal')?.textContent`));
  await check('即売会：日の右に「振り返り」を置く（1 日だけの催しは、日付と振り返りの 2 つ）', (await js(`[...document.querySelectorAll('.cdays .chip')].map((c) => c.textContent).join('|')`)) === '12/30（水）3|振り返り', () => js(`[...document.querySelectorAll('.cdays .chip')].map((c) => c.textContent).join('|')`));
  await js(`(m0.setResult(m0.comike.byId.get(3), m0.NO_RESULT), true)`);
  await js(`import('/js/comike-data.js').then((m) => { m.changeCircle(m.comike.byId.get(2), { visited: false, buys: '' }); })`);
  await go('#/settings'); await js(`board.events.push({ id: 'c2', title: '架空の催し', days: '' })`); await go('#/comike');
  await check('即売会：PC で足した催しに、すぐ切り替えられる', await until(`!!document.querySelector('.cevent')`, 3000));
  // 地図の「回る順」
  await go('#/settings'); await js(`(() => { board.dataVersion = 'm1'; board.halls.push({ id: 'e4', name: '東4ホール' }, { id: 'company', name: '企業ブース', map: false });
    board.venue = [{ shot: '1-a', url: 'https://x.com/fic_guide/status/2200000000000000000', at: 1786752000000 }, { shot: '2-a', url: null, at: 1786752000000 }];
    board.circles = [['東A02a', 'want'], ['東D10a', 'must'], ['東B12a', 'want'], ['東C05b', 'maybe']].map(([place, mark], i) => ({ id: 11 + i, day: 1, hall: 'e1', place, name: '架空サークル' + place, author: '架空', genre: '創作', mark }));
    board.circles.push({ ...board.circles[0], id: 20, hall: 'e4' }, { ...board.circles[0], id: 21, hall: 'company', place: '企業1111', name: '架空の会社' });
    const before = window.fetch; window.fetch = (u, o) => (String(u).startsWith('/api/comike/map/') ? Promise.resolve(new Response(JSON.stringify(plan), { headers: { 'Content-Type': 'application/json' } })) : before(u, o)); })()`);
  await go('#/comike'); await until(`document.querySelectorAll('.crow').length === 6`);
  await go('#/comike/21');
  await check('即売会：企業ブースのページには、配置図を出さない', await until(`document.querySelector('.chero .cplace')?.textContent === '企業1111'`) && await js(`!document.querySelector('.cwhere') && document.querySelector('.chero').textContent.includes('企業ブース')`));
  await go('#/comike/13');
  const drawn = (selector) => js(`(() => { const c = document.querySelector('${selector}'); if (!c?.width) return 0; const d = c.getContext('2d').getImageData(0, 0, c.width, c.height).data, set = new Set(); for (let i = 0; i < d.length; i += 4) set.add(d[i] << 16 | d[i + 1] << 8 | d[i + 2]); return set.size; })()`);
  await check('即売会：詳しい画面に、その人の机のまわりの地図を出す。押すと配置図が開く', await until(`document.querySelector('.cwhere canvas')?.width > 300`) && (await sleep(150), await drawn('.cwhere canvas')) > 20 && (await js(`document.querySelector('.cwhere').getAttribute('href')`)) === '#/comike/map?c=13' && await js(`!document.querySelector('.cwhere').classList.contains('none')`));
  await go('#/comike/map?h=company');
  await check('即売会：配置図に、企業ブースのホールは出さない', await until(`document.querySelectorAll('.cmap-halls .chip').length === 2`) && await js(`!document.querySelector('.cmap-halls [data-hall="company"]')`));
  await go('#/comike/map?h=e1'); await until(`document.querySelector('.cmap-route:not([hidden])')`);
  await js(`document.querySelector('.cmap-route [data-act="route"]').click()`);
  const step = () => js(`(document.querySelector('.cstep b')?.textContent ?? '') + '|' + (document.querySelector('.cmap-card .cplace')?.textContent ?? '')`);
  await check('即売会：地図で、本命から順に次に行く所を出す', await until(`document.querySelector('.cstep .left')?.textContent.startsWith('あと 4 か所')`) && (await step()) === '次はここ|◎東D10a');
  await hit('.cmap-card .cdone'); await choose('[data-act="later"]'); await sleep(120); await hit('.cmap-card .cdone');
  await check('即売会：買えたかを付けると、次の所へ進む（続けて押しても、次の所のシートは開かない）', await js(`!document.querySelector('.ask')`) && await until(`document.querySelector('.cstep .left')?.textContent.startsWith('あと 3 か所')`) && (await step()).startsWith('次はここ|') && !(await step()).includes('D10a'));
  {
    // 並べ方・始める所（何もない所の長押し）・手直し。どれも PC と同じ名前で覚える
    const how = () => js(`document.querySelector('.cmap-route [data-act="must"]').textContent`), planned = (key) => js(`import('/js/comike-data.js').then((d) => d.planOf('${key}'))`);
    const names = [await how()]; for (let k = 0; k < 3; k++) { await hit('.cmap-route [data-act="must"]'); await sleep(120); names.push(await how()); }
    await check('即売会：並べ方を、◎を先に → ◎→○→△ → 近い順 と替えられる', names.join() === '◎を先に,◎→○→△,近い順,◎を先に', async () => names.join());
    const lined = () => js(`import('/js/comike-map.js').then((m) => m.openedMap().route.map((r) => r.id).join())`), queue = (await lined()).split(',');
    await js(`Promise.all([import('/js/comike-map.js'), import('/js/comike-data.js')]).then(([m, d]) => m.openedMap().select(d.comike.byId.get(${Number(queue[1])})))`); await sleep(60); await hit('.cmap-card [data-step="-1"]'); await sleep(150);
    await check('即売会：回る順を自分で直せる。「自動の順に戻す」で戻る', (await lined()) === [queue[1], queue[0], ...queue.slice(2)].join() && (await how()) === '自動の順に戻す' && (await planned('order:1:e1')) === [queue[1], queue[0], ...queue.slice(2)].join(' ')
      && (await hit('.cmap-route [data-act="must"]'), await sleep(150), await lined()) === queue.join() && (await planned('order:1:e1')) === '');
    await js(`(() => { const c = document.querySelector('.cmap canvas'), r = c.getBoundingClientRect(), p = window.empty = { clientX: r.left + 6, clientY: r.top + r.height * 0.3, pointerId: 7, button: 0, bubbles: true }; c.setPointerCapture = () => {}; c.dispatchEvent(new PointerEvent('pointerdown', p)); })()`);
    await check('即売会：地図の何もない所を長押しすると、始める所にできる', await until(`document.querySelector('.cmap-card [data-spot="start"]')`));
    await js(`document.querySelector('.cmap canvas').dispatchEvent(new PointerEvent('pointerup', empty)); document.querySelector('.cmap-card [data-spot="start"]').dispatchEvent(new PointerEvent('pointerdown', { bubbles: true }))`); await sleep(50); await hit('.cmap-card [data-spot="start"]'); await sleep(150);
    await check('即売会：始める所は図の座標で覚え、消せる', /^-?[0-9.]+,-?[0-9.]+$/.test(await planned('start:1:e1')) && (await js(`import('/js/comike-data.js').then((d) => { d.setPlan('start:1:e1', ''); return d.planOf('start:1:e1'); })`)) === '');
    await hit('.cmap-route [data-act="wide"]'); await sleep(120); await hit('.cmap-route [data-act="wide"]'); await sleep(200);
  }
  const second = await step();
  await undo();
  await check('即売会：地図でも、元に戻せる', await until(`document.querySelector('.cstep .left')?.textContent.startsWith('あと 4 か所')`) && (await step()) === '次はここ|◎東D10a');
  await js(`document.querySelector('.cmap-card a.crow').click()`); await until(`document.querySelector('.cres [data-act="visit"]')`);
  await hit('.cres [data-act="visit"]'); await js(`history.back()`);
  await check('即売会：サークルの画面で「回った」にして戻っても、次の所へ進む', await until(`document.querySelector('.cstep .left')?.textContent.startsWith('あと 3 か所')`) && (await step()) === second);
  for (let k = 0; k < 3; k++) { await sleep(420); await hit('.cmap-card .cdone'); await choose('[data-act="visit"]'); await until(k < 2 ? `document.querySelector('.cstep .left')?.textContent.startsWith('あと ${2 - k} か所')` : `document.querySelector('.cstep.over')`); }
  await check('即売会：ホールを回り終わったら、残っているホールを出す', await js(`document.querySelector('.cstep.over')?.textContent.includes('東4へ')`));
  await check('即売会：回り終わっても、地図・戻る・ホールのボタンは隠れない', await js(`['.cmap [data-act="close"]', '.cmap-halls .chip', '.cmap-route .chip'].every((q) => { const e = document.querySelector(q), r = e.getBoundingClientRect(); return e.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2)); })`));
  await js(`(() => { const i = document.querySelector('.cway input'); i.value = ' 架空の通路を通る '; i.dispatchEvent(new Event('change', { bubbles: true })); })()`);
  await check('即売会：回り終わったカードに、次のホールへの通り方のメモを書ける（PC の「1 日分」と同じ名前で覚える）', (await js(`document.querySelector('.cway span').textContent`)) === '東1 → 東4' && (await js(`import('/js/comike-data.js').then((d) => d.planOf('way:e1:e4'))`)) === '架空の通路を通る');
  await sleep(420); await hit('.cstep.over [data-act="venue"]');
  await check('即売会：会場の地図の絵を、配置図の上に開く', await until(`document.querySelector('.cview .fv-img')?.getAttribute('src') === '/api/comike/venue/1?v=1-a&event=c1' && document.querySelector('.cview .fv-img').naturalWidth > 0`) && (await js(`document.querySelector('.cview .title').textContent`)) === '会場の地図　1 / 2' && await js(`document.querySelector('.cv-when a').href === board.venue[0].url`));
  await hit('.cview [data-go="1"]');
  await check('即売会：次の絵へ進める。自分で入れた画像には、投稿のリンクがない', (await js(`document.querySelector('.cview .title').textContent`)) === '会場の地図　2 / 2' && await js(`!document.querySelector('.cv-when a') && document.querySelector('.cview [data-go="1"]').disabled`));
  await js(`document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))`);
  await check('即売会：会場の地図を閉じると、配置図に戻る', await until(`!document.querySelector('.cview')`) && await js(`!!document.querySelector('.cmap') && location.hash.startsWith('#/comike/map')`));
  await js(`document.querySelector('.cmap-route [data-act="route"]').click()`);
  await js(`document.querySelector('.cmap-halls [data-hall="e4"]').click()`); await go('#/comike'); await until(`document.querySelector('.crow')`); await go('#/comike/map?c=11'); await until(`document.querySelector('.cmap-card .crow')`); await go('#/comike/map');
  await check('即売会：配置図は、前に見ていたホールで開く（サークルの場所をのぞいただけなら、変えない）', await until(`document.querySelector('.cmap-halls [aria-pressed="true"]')?.dataset.hall === 'e4'`));
  const about = `document.querySelector('.cmap-about:not([hidden])')?.textContent.includes('本当の並びとは違います')`, real = await js(`!${about}`);
  await go('#/settings'); await js(`(() => { plan.area = true; board.dataVersion = 'm2'; })()`); await go('#/comike'); await until(`document.querySelector('.crow')`); await go('#/comike/map?h=e1');
  await check('即売会：場所の番号から描いた図には、本当の並びと違うことを書く（回る順は出さない）', await until(about) && real && await js(`document.querySelector('.cmap-route').hidden`));
  await js(`(() => { delete plan.area; board.dataVersion = 'm1'; })()`);
  await go('#/settings');
  // PC と両方で変えたとき・返事が遅れて届いたとき（2026-12-27）
  await js(`(async () => { const json = (x) => new Response(JSON.stringify(x), { headers: { 'Content-Type': 'application/json' } }), wait = (ms) => new Promise((ok) => setTimeout(ok, ms));
    const c = (id, more) => ({ id, day: 1, hall: 'e1', place: '東A0' + id + 'a', name: '架空サークル' + id, author: '架空', genre: '創作', mark: 'want', ...more });
    Object.assign(window, { puts: [], gates: [], hold: false, nine: {}, late: { event: 'c3', title: '架空の遅い催し', dataVersion: 'm1', allCount: 1, events: [{ id: 'c3', title: '架空の遅い催し', days: '' }], days: [{ day: 1, date: '2026-12-30' }], halls: [{ id: 'e1', name: '東1ホール' }], plan: {}, venue: [{ shot: '1-a', url: null, at: 1786752000000 }], circles: [c(1, { buys: '新刊 1000', shots: ['1-a'] }), c(2, { others: [[9, 2, '東B03a']] })] } });
    window.fetch = async (u, o) => { const p = String(u);
      if (p === '/api/comike' || p.startsWith('/api/comike?')) { const body = structuredClone(late); if (hold) await new Promise((ok) => gates.push(ok)); return json(body); }
      if (!p.startsWith('/api/comike/')) return realFetch(u, o);
      if (!p.includes('event=c3')) return new Response('', { status: 404 });
      if (o?.method === 'PUT') { const q = JSON.parse(o.body), now = late.circles.find((x) => p.includes('/circles/' + x.id + '?')); puts.push(q);
        if (!now) {   // お気に入りにいない人（下の all）
          if (q.mark === 'none') window.nine = {}; else for (const [k, v] of [['mark', q.mark], ['buys', q.buys], ['visited', q.visited && q.visitedAt]]) if (v !== undefined) nine[k] = v || undefined;
          return json({ ...c(9), place: '東B03a', name: '架空の選んでいない人', mark: undefined, ...nine });
        }
        if (q.visited !== undefined) now.visited = q.visited ? q.visitedAt : undefined;
        if (q.buys !== undefined) now.buys = q.buys.includes('しおり') ? q.buys : q.buys + '\\nしおり 50円';   // 前の版の PC でも 1 行足してあった
        return json(now); }
      if (p.includes('/menus/') || p.includes('/venue/')) { await wait(150); return new Response('絵'); }
      if (p.startsWith('/api/comike/map/')) return json(plan);
      if (p.startsWith('/api/comike/all')) return json({ halls: ['e1'], genres: ['創作'], originals: [], rows: [[9, 1, 0, '東B03a', '架空の選んでいない人', '架空', 0, 0, '', null]] });
      return new Response('', { status: 500 }); };
    window.m = await import('/js/comike-data.js'); m.chooseEvent('c3'); })()`);
  await js(`(() => { localStorage.setItem('msgo.comike.saved', JSON.stringify({ at: 1, event: 'c1', missed: 0, pictures: true })); return true; })()`);
  await check('即売会：ほかの催しを保存してあっても、「保存済み」とは出さない', await js(`m.loadBoard().then(() => m.savedInfo() === null)`));
  await js(`m.loadBoard().then(() => { m.saveForVenue(); return new Promise((ok) => setTimeout(ok, 50)); }).then(() => { late.circles[1].shots = ['1-a']; return m.loadBoard(); }).then(() => true)`);
  await check('即売会：保存している間に増えた絵も、続けて保存する', await until(`!m.comike.saving && m.comike.files.has('/api/comike/circles/2/menus/1?v=1-a&event=c3')`, 5000));
  await check('即売会：会場の地図の絵も、会場用の保存に入れる', await js(`m.comike.files.has('/api/comike/venue/1?v=1-a&event=c3')`));
  await go('#/comike'); await until(`document.querySelectorAll('.crow').length === 2`); await sleep(300);
  await js(`(() => { hold = true; document.querySelector('[data-act="reload"]').click(); })()`); await until(`gates.length > 0`);
  await rowDone(0); await choose('[data-act="visit"]'); await until(`puts.length === 1 && !m.unsent()`);
  await js(`(() => { hold = false; gates.splice(0).forEach((ok) => ok()); })()`); await sleep(300);
  await check('即売会：前に頼んだ一覧が遅れて届いても、付けた印は消えない', await js(`document.querySelector('.crow').classList.contains('done') && !!m.comike.byId.get(1).visited`));
  await js(`document.querySelector('[data-act="search"]').click()`);
  await js(`(() => { hold = true; window.box = document.querySelector('.search input'); box.focus(); document.querySelector('[data-act="reload"]').click(); })()`); await until(`gates.length > 0`);
  await js(`(() => { box.value = '架空'; hold = false; gates.splice(0).forEach((ok) => ok()); })()`); await sleep(300);
  await check('即売会：探す言葉を書いている間に一覧が新しくなっても、欄はそのまま', await js(`document.querySelector('.search input') === box && document.activeElement === box && box.value === '架空'`));
  await js(`document.querySelector('[data-act="search"]').click()`);
  await go('#/comike/1'); await until(`document.querySelector('.cres-top')`);
  await hit('.cres [data-act="missed"]');
  await check('即売会：付けた記録は、見ていた文も付けて送り、PC で足した行も出す', await until(`document.querySelector('.cres').textContent.includes('しおり')`) && await js(`puts.at(-1).seenBuys === '新刊 1000' && puts.at(-1).buys === '新刊 1000\\n✕ 買えなかった' && document.querySelector('.cres').textContent.includes('前に書いた買うもの：新刊 1,000 円・しおり 50 円')`));
  await hit('.cres [data-consigned="yes"]'); await until(`puts.at(-1).buys.endsWith('〒 委託あり') && !m.unsent()`);
  await check('即売会：次に送るときは、足された行も見ていたことにする', await js(`puts.at(-1).seenBuys === '新刊 1000\\n✕ 買えなかった\\nしおり 50円' && puts.at(-1).buys === '新刊 1000\\nしおり 50円\\n〒 委託あり'`));
  await go('#/comike/map?c=9');
  await check('即売会：お気に入りでないサークルの場所も、すぐ開ける', await until(`document.querySelector('.cmap-card')?.textContent.includes('架空の選んでいない人')`));
  await go('#/comike'); await until(`document.querySelectorAll('.crow').length === 2`);
  const viewing = (what) => until(`document.querySelector('[data-show]')?.value + ' ' + [...document.querySelectorAll('.crow')].map((x) => x.dataset.id).join() === '${what}'`, 2000);
  await js(`document.querySelector('[data-act="search"]').click()`); await type('選んでいない');
  await check('即売会：お気に入りにいなければ、すべてのサークルから探すボタンを出す', await until(`document.querySelector('.empty [data-act="everyone"]')?.textContent === 'すべてのサークルから探す（1）'`));
  await js(`document.querySelector('[data-act="everyone"]').click()`);
  await check('即売会：押すと、すべてのサークルから出す', await viewing('all 9') && await js(`!!document.querySelector('.crow .cadd')`));
  await rowDone(0);
  await check('即売会：お気に入りでない行の ＋ で、追加で買ったか、◎○△ で入れるかを選べる', (await js(`[...document.querySelectorAll('.ask .btn')].map((b) => b.textContent).join()`)) === '500 円,1,000 円,1,500 円,2,000 円,3,000 円,5,000 円,決定,金額はあとで,◎本命,○行きたい,△余裕があれば,閉じる');
  await choose('[data-mark="want"]'); await sleep(120); await hit('.crow .cdone');
  await check('即売会：一覧から ○ で入れられる（続けて押しても、買えたかのシートは開かない）', await until(`puts.at(-1).mark === 'want' && !m.unsent()`) && await js(`!document.querySelector('.ask')`) && await js(`document.querySelector('.crow .cmark').textContent === '○' && document.querySelector('.crow .cdone').getAttribute('aria-pressed') === 'false' && puts.at(-1).visited === undefined`));
  await js(`document.querySelector('.crow').click()`); await until(`document.querySelector('.cres-top')`);
  const pressed = () => js(`document.querySelector('.cmarks [aria-pressed="true"]')?.dataset.mark ?? ''`), added = await pressed();
  await undo();
  await check('即売会：入れたのを、サークルの画面に移ってからも元に戻せる', await until(`puts.at(-1).mark === 'none'`) && added === 'want' && (await pressed()) === '');
  await js(`history.back()`);
  await check('即売会：戻ると、一覧でも外れている', await until(`!!document.querySelector('.crow .cadd')`));
  await sleep(420); await rowDone(0); await choose('[data-yen="500"]');
  await check('即売会：追加で買ったサークルを、金額と一緒に入れられる', await until(`puts.at(-1).mark === 'extra' && !m.unsent()`) && await js(`(({ buys, visited, seenBuys }) => buys === '✓ 買えた 500円' && visited === true && seenBuys === '')(puts.at(-1)) && document.querySelector('.crow .cmark').textContent === '＋' && document.querySelector('.crow').textContent.includes('買えた　500 円') && document.querySelector('.csum').textContent === '使った 500 円' && document.querySelector('.ctotal').textContent === '追加で買った 1　回った 2/3'`));
  await undo();
  await check('即売会：追加で買ったのを元に戻すと、入れる前に戻る', await until(`puts.at(-1).mark === 'none' && !m.unsent()`) && await until(`!!document.querySelector('.crow .cadd') && document.querySelector('.csum').textContent === '使った 0 円'`));
  await js(`document.querySelector('.crow').click()`); await until(`document.querySelector('.cres-top.one')`); await hit('.cres [data-act="bought"]');
  const asked = await js(`document.querySelector('.ask .cres-head').innerText.includes('いくら出しましたか？') && document.querySelector('.cres').innerText.trim().startsWith('追加で買った')`); await choose('[data-act="later"]');
  await hit('.cres [data-act="bought"]'); await choose('[data-act="clear"]');
  await check('即売会：サークルの画面でも、追加で買ったのを付けて、消せる', asked && await until(`puts.at(-1).mark === 'none' && !m.unsent()`) && await js(`!m.comike.byId.get(9).mark && document.querySelector('.cres [data-act="bought"]').getAttribute('aria-pressed') === 'false'`));
  await js(`history.back()`); await until(`!!document.querySelector('.crow .cadd')`);
  await type('');
  await check('即売会：探す言葉を消すと、前の一覧に戻る', await viewing('fav 1,2'));
  await type('選んでいない'); await until(`document.querySelector('.empty [data-act="everyone"]')`); await js(`document.querySelector('[data-act="everyone"]').click()`); await viewing('all 9');
  await js(`document.querySelector('[data-act="search"]').click()`);
  await check('即売会：探すのをやめると、前の一覧に戻る', await viewing('fav 1,2'));
  await go('#/comike/review'); await until(`document.querySelector('[data-act="extra"]')`); await hit('[data-act="extra"]');
  await check('即売会：振り返りの「追加で買ったサークルを入れる」で、すべてのサークルから探せる', await viewing('all 9') && await js(`!!document.querySelector('.search input')`));
  await type('選んで'); await type('');
  await check('即売会：書き直している間も、すべてのサークルから探す', await viewing('all 9'));
  await js(`document.querySelector('[data-act="search"]').click()`); await viewing('fav 1,2');
  await go('#/comike/genres'); await until(`document.querySelector('.cg')`); await js(`document.querySelector('.cg').click()`);
  await check('即売会：ジャンルを選ぶと、すべてのサークルから出す', await until(`document.querySelector('.cgenre')`) && await viewing('all 9'));
  await js(`document.querySelector('.cgenre').click()`);
  await check('即売会：ジャンルの × を押すと、選ぶ前の一覧に戻る', await viewing('fav 1,2'));
  // 前の日から開いたままの端末を、朝に見る
  await js(`(() => { const Real = Date; window.today = '2026-12-30T09:00:00'; window.Date = class extends Real { constructor(...a) { super(...(a.length ? a : [today])); } }; window.realDate = Real;
    late.days.push({ day: 2, date: '2026-12-31' }); late.circles.push({ ...late.circles[1], id: 4, day: 2 }); })()`);
  await go('#/settings'); await go('#/comike'); await until(`document.querySelectorAll('.cdays .chip').length === 4`);   // すべて・1日目・2日目・振り返り
  await js(`document.dispatchEvent(new Event('visibilitychange'))`);
  const daySeen = () => js(`document.querySelector('.cdays [aria-pressed="true"]').dataset.day`), first = await daySeen();
  await js(`(() => { today = '2026-12-31T08:30:00'; document.dispatchEvent(new Event('visibilitychange')); })()`);
  await check('即売会：前の日から開いたままでも、朝に見ればその日を出す', first === '1' && (await daySeen()) === '2' && await viewing('fav 4'));
  await js(`document.querySelector('.cdays [data-day="1"]').click(); document.dispatchEvent(new Event('visibilitychange'))`);
  await check('即売会：同じ日に選び直した日は、そのまま', (await daySeen()) === '1');
  await js(`window.Date = realDate`);
  // 同じ人のほかの日
  await check('即売会：ほかの日にも出る人は、行でも分かる', await until(`[...document.querySelectorAll('.crow')].find((x) => x.dataset.id === '2')?.querySelector('.cday').textContent === '2日目も'`));
  await go('#/comike/2'); await until(`document.querySelector('.cother')`);
  const added2 = await js(`document.querySelector('.cother').textContent`);
  await hit('.cother [data-other="9"]');
  await check('即売会：同じ人のほかの日を出し、同じ印で入れられる', added2 === '2日目　12/31（木）　東B03a○ で入れる' && await until(`puts.at(-1).mark === 'want' && !m.unsent()`) && await js(`!document.querySelector('.cother [data-other]') && document.querySelector('.cother .cmark').textContent === '○'`));
  await undo();
  await check('即売会：入れたほかの日も、元に戻せる', await until(`puts.at(-1).mark === 'none' && !!document.querySelector('.cother [data-other="9"]')`));
  await go('#/settings');
  await js(`window.fetch = realFetch`);

  // ---------- 外出先 ----------
  await fetch(`http://127.0.0.1:${PORT}/api/mock/place`, { method: 'POST', body: '{"place":"away"}' });
  await send('Page.navigate', { url: `http://127.0.0.1:${PORT}/?away` }); await until(`document.querySelector('.nav') && document.querySelector('.banner')`);
  await check('外出先では保存済みから始まる', (await js(`location.hash`)) === '#/saved');
  await go('#/gallery'); await js(`document.querySelector('[data-act="go"]').click()`);
  await check('外出先でも、押せばメディア別を出す', await until(`document.querySelectorAll('.mcard').length === 6`));
  // ---------- PC が眠っているとき（返事が来ない。2026-12-26） ----------
  const sleepPc = (on) => fetch(`http://127.0.0.1:${PORT}/api/mock/sleep?on=${on ? 1 : 0}`); // 画面からは頼まない。返事を待つ要求で接続がふさがっていると、起こす合図が届かない
  const kept1 = torn, opens = `document.querySelector('.reader .spread img')?.naturalWidth > 0`;
  await moveTo('home'); await go('#/saved'); await js(`import('/js/offline.js').then((m) => m.enqueue({ id: '${kept1}', title: '架空の本' }))`);
  await until(`import('/js/offline.js').then((m) => m.saved.has('${kept1}'))`, 15000);
  await sleepPc(true); await go(`#/read/${kept1}`);
  await check('使っている途中で PC が眠っても、保存した本はすぐ開く', await until(opens, 2500));
  const start = async (hash) => { await send('Page.navigate', { url: 'about:blank' }); await sleep(200); await send('Page.navigate', { url: `http://127.0.0.1:${PORT}/${hash}` }); };
  const keep = (key, value) => js(`localStorage.setItem('msgo.${key}', '${JSON.stringify(value)}')`), cards = `document.querySelectorAll('.mcard').length === 6`;
  const list = await js(`localStorage.getItem('msgo.media')`);
  await keep('start', null); await js(`localStorage.removeItem('msgo.media')`); await start('');
  await check('PC の返事を待たずに画面を出す', await until(`!!document.querySelector('.nav') && document.querySelector('.screen').textContent.includes('PC につないでいます')`, 2500));
  await js(`localStorage.setItem('msgo.media', ${JSON.stringify(list)})`); await keep('start', 'gallery'); await start('');
  await check('前に出した一覧があれば、PC の返事を待たずに絵ごと出す', await until(`${cards} && [...document.querySelectorAll('.mcards.kept .mpic img')].filter((i) => i.naturalWidth > 0).length === 5`, 2500));
  await check('つながらなければ、保存済みに移る', await until(`location.hash === '#/saved' && document.querySelector('.screen .banner') && document.querySelectorAll('.book, .dwork').length > 0`, 9000));
  await start('#/saved');
  await check('保存済みは、PC の返事を待たずに出す', await until(`document.querySelectorAll('.book, .dwork').length > 0 && !document.querySelector('.banner')`, 2500));
  await press(`.book[data-key="work:${kept1}"]`); await check('そのまま保存した本を開く', await until(opens, 2500));
  await sleep(6500);
  await check('あきらめたあとも、読んでいる本はそのまま', await js(opens));
  await js(`history.back()`); await until(`location.hash === '#/saved' && document.querySelector('.banner')`);
  await sleepPc(false);
  await check('PC が起きたら、つながったことにする', await until(`!document.querySelector('.banner') && import('/js/api.js').then((m) => m.net.canReadPc)`));
  await sleepPc(true); await start('#/gallery'); await until(`document.querySelector('.screen .empty, .mcards.kept')`); await sleepPc(false);
  await check('待っている間に PC が答えたら、そのままギャラリーを出す', await until(`${cards} && !document.querySelector('.mcards.kept')`));
  await sleepPc(true); await keep('start', 'saved'); await start('');
  await check('前に外出先で開いていたら、保存済みから始まる', await until(`location.hash === '#/saved' && document.querySelectorAll('.book, .dwork').length > 0`, 2500));
  await sleepPc(false);
  await check('PC が答えたら、ギャラリーに移る', await until(`location.hash === '#/gallery' && ${cards}`));
  // 家でも、つなぎ始めは外出先に見えることがある（Tailscale の中継）
  const placeOnly = (place) => fetch(`http://127.0.0.1:${PORT}/api/mock/place`, { method: 'POST', body: JSON.stringify({ place }) });
  await placeOnly('away'); await start('');
  await until(`location.hash === '#/saved' && !!document.querySelector('.banner')`); await placeOnly('home');
  await check('はじめだけ外出先に見えても、聞き直してギャラリーに戻る', await until(`location.hash === '#/gallery' && ${cards} && !document.querySelector('.banner')`));
  await js(`location.hash = '#/settings'`);
  await check('設定に、起動にかかった時間を出す', await until(`/画面が出るまで \\d+\\.\\d\\d 秒.*PC の返事まで \\d+\\.\\d\\d 秒/.test(document.querySelector('.screen').textContent)`));
  await go('#/gallery');

  // ---------- 起動に、端末の保存場所も PC の返事も要らない（2026-12-31 ユーザー指摘「立ち上がりに 15 秒かかる」。わけは js/box.js） ----------
  {
    const web = path.join(here, '../../src/MediaShelf.Server/web'), files = { 'js/box.js': fs.readFileSync(path.join(web, 'js/box.js'), 'utf8'), 'shell.js': await (await fetch(`http://127.0.0.1:${PORT}/shell.js`)).text() };
    let onFetch, waited = 0;
    const stuck = new Proxy({}, { get: () => () => { waited++; return new Promise(() => {}); } });   // 聞いても答えない保存場所
    const self = { addEventListener: (type, f) => { if (type === 'fetch') onFetch = f; }, location: { origin: 'http://x' } };
    const world = vm.createContext({ self, URL, Response, Headers, ReadableStream, DOMException, setTimeout, clearTimeout, caches: stuck, indexedDB: stuck, fetch: stuck.fetch, importScripts: (...all) => all.forEach((n) => vm.runInContext(files[n.split('?')[0]], world)) });
    vm.runInContext(fs.readFileSync(path.join(web, 'sw.js'), 'utf8'), world);
    const get = (p, mode = 'cors') => new Promise((ok) => { onFetch({ request: { method: 'GET', mode, url: `http://x${p}`, headers: new Headers() }, waitUntil() {}, respondWith: async (r) => ok(await (await r).text()) }); });
    const html = await Promise.race([get('/', 'navigate'), sleep(500)]), names = fs.readdirSync(path.join(web, 'js'));
    let same = 0;
    for (const n of names) if (await Promise.race([get(`/js/${n}`), sleep(500)]) === fs.readFileSync(path.join(web, 'js', n), 'utf8')) same++;
    await check('画面と部品は、保存場所にも PC にも聞かずに、すぐ返す', html?.includes('<title>MediaShelf Go</title>') && same === names.length && !waited);
    await check('部品が全部、index.html に並んでいる（一度に取りに行ける）', names.every((n) => html.includes(`"js/${n}"`)));
  }

  // ---------- 前の版が Cache Storage に入れたものを引き継ぐ（2026-12-31） ----------
  await js(`import('/js/offline.js').then(async (m) => { if (!m.saved.has('w8')) await m.enqueueMedia((await (await import('/js/desk.js')).findWorks(['w8']))[0]); })`); await until(isIn('w8'), 15000);
  const oldWays = await js(`(async () => {
    const saves = await caches.open('msgo-saved'), fair = await caches.open('msgo-comike'); let n = 0;
    for (const id of ['${kept1}', 'w8']) {
      const lists = (await msgoBox.keys('msgo-saved')).filter((k) => k.startsWith('/saved/' + id + '/')), all = [...lists, ...(await msgoBox.keys('msgo-saved', id)).map((k) => '/saved/' + id + '/' + k)];
      for (const key of all) { const hit = await msgoBox.get('msgo-saved', key); if (key !== '/saved/${kept1}/page/1') { await saves.put(key, new Response(hit.data, { headers: hit.head })); n++; } }
      await msgoBox.dropWork(id);
    }
    await saves.put('/saved/途中の作品/page/0', new Response('途中'));
    await fair.put('/api/comike/circles/2/menus/1-a?mine=1', new Response('自分の絵', { headers: { 'Content-Type': 'image/jpeg' } }));
    await fair.put('/api/comike/faces/7', new Response('顔', { headers: { 'Content-Type': 'image/jpeg' } })); await fair.put('/comike/names', new Response(JSON.stringify(['/api/comike/faces/7'])));
    for (const name of ['msgo-media', 'msgo-shell-0123456789abcdef']) await (await caches.open(name)).put('/', new Response('前の版'));
    localStorage.setItem('msgo.saved', JSON.stringify({ ...JSON.parse(localStorage.getItem('msgo.saved')), 'w8': { ...JSON.parse(localStorage.getItem('msgo.saved'))['w8'], savedAt: '2026-01-05T00:00:00.000Z' } }));
    return n;
  })()`);
  await start(`#/read/${kept1}`);
  await check('引き継ぐ前でも、前の版で保存した本が開く', oldWays > 10 && await until(opens, 4000) && (await js(`caches.has('msgo-saved')`)));
  await check('前の保存場所は、移し終えたら消える', await until(`caches.keys().then((all) => !all.some((n) => n.startsWith('msgo-')))`, 20000));
  await check('漫画・音声の作品・自分で足した絵が、消えずに移っている', await js(`(async () => {
    const { saved, savedFiles, piecesOf } = await import('/js/offline.js'), files = await savedFiles('w8'), have = new Set(await msgoBox.keys('msgo-saved', 'w8'));
    const mine = await msgoBox.find('msgo-comike', '/api/comike/circles/2/menus/1-a?mine=1'), face = await msgoBox.find('msgo-comike', '/api/comike/faces/7');
    return files.length === 6 && piecesOf(files).every((k) => have.has(k)) && !!(await msgoBox.headOf('msgo-saved', '/saved/w8/f/0/0'))['X-Stamp'] && saved.get('w8').savedAt === '2026-01-05T00:00:00.000Z'
      && await mine.text() === '自分の絵' && await face.text() === '顔' && !(await msgoBox.keys('msgo-comike')).includes('/comike/names');
  })()`) === true);
  await check('前の版で欠けていたページは、PC から取り直す', await until(`(async () => { const { queue, saved } = await import('/js/offline.js'), n = saved.get('${kept1}').pages, have = await msgoBox.keys('msgo-saved', '${kept1}'); return !queue.get('${kept1}') && have.filter((k) => k.startsWith('page/')).length === n; })()`, 15000));

  // ---------- 本当につながらないとき（2026-12-27） ----------
  await start('#/settings'); await until(`document.querySelector('.nav')`);
  await js(`(() => { const real = window.fetch, board = { event: 'c9', title: '架空の催し', dataVersion: null, allCount: 0, events: [{ id: 'c9', title: '架空の催し', days: '' }, { id: 'c8', title: '架空の前の催し', days: '' }], days: [{ day: 1, date: '2026-12-30' }], halls: [{ id: 'e1', name: '東1ホール' }], plan: {},
      circles: [1, 2, 3].map((id) => ({ id, day: 1, hall: 'e1', place: '東ア0' + id + 'a', name: '架空サークル' + id, author: '架空', genre: '創作', mark: 'want', shots: ['1-a'], news: ['1-a'], samples: ['1-a', '2-a'] })) };
    localStorage.setItem('msgo.comike.event', '"c9"'); localStorage.setItem('msgo.comike.view', JSON.stringify({ day: 1, show: 'fav', hall: '', pics: true }));
    window.fetch = (u, o) => (String(u).startsWith('/api/comike?') ? Promise.resolve(new Response(JSON.stringify(board), { headers: { 'Content-Type': 'application/json' } })) : real(u, o)); location.hash = '#/comike'; })()`);
  const savedFair = `document.querySelector('.saverow')?.textContent.includes('スマホに保存済み')`, asking = `!!document.querySelector('.ask [data-r="ok"]')`, yes = () => js(`document.querySelector('.ask [data-r="ok"]').click()`);
  await check('即売会：絵を全部、端末に保存する', await until(savedFair, 15000));

  // ---------- 端末に保存した即売会を消す（2026-12-31 ユーザー希望「保存したコミケ情報をスマホから削除できるようにしたい」） ----------
  // 端末に入っているものの数を、回ごとに（送っていない絵は「回+」）
  const fairs = () => js(`msgoBox.keys('msgo-comike').then((all) => { const n = {}; for (const k of all) { const q = new URLSearchParams(k.split('?')[1] ?? ''), e = (q.get('event') ?? '-') + (q.get('mine') ? '+' : ''); n[e] = (n[e] ?? 0) + 1; } return JSON.stringify(n); })`);
  const recorded = `Object.keys(JSON.parse(localStorage.getItem('msgo.comike.saved') ?? '{}')).join()`;
  await js(`msgoBox.remove('msgo-comike', '/api/comike/circles/2/menus/1-a?mine=1').then(() => msgoBox.put('msgo-comike', '/api/comike/faces/7?v=7-a&event=c8', new ArrayBuffer(4), {}))`);   // 上の引き継ぎの確かめで置いた絵は、のける
  const fairBefore = await fairs();
  await js(`document.querySelector('.csave [data-act="drop"]').click()`); await until(asking);
  await check('即売会：端末から消す前に、PC の記録は残ることを書いて確かめる', (await text('.ask')).includes('PC の ◎○△・買えた・メモは残ります') && !(await text('.ask')).includes('見られなくなります'), () => text('.ask'));
  await yes();
  await check('即売会：消すと、その回の分だけがなくなり、一覧は PC から見られる', JSON.parse(fairBefore).c9 > 20 && await until(`!!document.querySelector('.csave [data-act="save"]') && document.querySelectorAll('.crow').length === 3`) && (await fairs()) === '{"c8":1}' && !(await js(recorded)).includes('c9'), async () => `${fairBefore} → ${await fairs()} ${await js(recorded)}`);
  await go('#/settings'); await go('#/comike'); await until(`document.querySelectorAll('.crow').length === 3`); await sleep(1200);
  await check('即売会：消した回は、家で開き直しても、自動では保存し直さない', (await fairs()) === '{"c8":1}' && await js(`!!document.querySelector('.csave [data-act="save"]')`), fairs);
  await js(`document.querySelector('.csave [data-act="save"]').click()`);
  await check('即売会：「スマホに保存」を押すと、また保存する', await until(savedFair, 15000) && (await fairs()) === fairBefore && (await js(recorded)).includes('c9'), async () => `${fairBefore} → ${await fairs()}`);
  // 前の版の端末に「サンプル」として残っていた絵（2026-12-31 に新刊へまとめた）
  const leftover = await js(`(async () => {
    const m = await import('/js/comike-data.js'), c = () => m.comike.byId.get(3), before = window.fetch, sent = [];
    window.fetch = (u, o) => { if (!String(u).includes('/pictures?')) return before(u, o); sent.push(new URL(u, location).searchParams.get('kind')); return Promise.resolve(new Response(JSON.stringify({ ...c(), samples: ['1-a', '2-a', '3-b'] }), { headers: { 'Content-Type': 'application/json' } })); };
    await m.addPhoto(c(), 'sample', new Blob(['絵'], { type: 'image/jpeg' }));
    const shown = m.photosOf(c(), 'new').length;
    await m.sendChanges(); window.fetch = before;
    const last = m.shotUrls(c(), 'new').at(-1);
    return JSON.stringify([shown, sent.join(), m.shotUrls(c(), 'new').map((u) => u.split('?')[0].split('/').slice(-2).join('/')).join(), (await msgoBox.keys('msgo-comike')).includes(last), m.photosOf(c(), 'new').length]);
  })()`);
  await check('即売会：前の版で「サンプル」に入れた絵は新刊に出し、PC へは前の置き場所のまま送る', leftover === '[1,"sample","new/1,samples/1,samples/2,samples/3",true,0]', () => leftover);
  server.kill(); await sleep(300);
  const slotsIn = (n) => `(() => { const all = [...document.querySelectorAll('.cslot img')]; return all.length === ${n} && all.every((i) => i.complete && i.naturalWidth > 0); })()`;
  await start('#/comike');
  await check('電波がなくても、即売会の絵が全部出る', await until(slotsIn(6), 4000) && (await js(`[...document.querySelectorAll('.cslot img')].every((i) => i.getAttribute('src').includes('size=400'))`)));
  await js(`document.querySelector('.cslot[data-kind="menu"]').click()`);
  await check('大きく見るときは、大きい絵', await until(`document.querySelector('.cview .fv-img')?.naturalWidth > 0 && !document.querySelector('.cview .fv-img').getAttribute('src').includes('size=')`));
  await js(`history.back()`); await until(`!document.querySelector('.cview')`);
  await send('Network.enable'); await send('Network.setBypassServiceWorker', { bypass: true }); await send('Network.setCacheDisabled', { cacheDisabled: true });
  await js(`(() => { const b = document.querySelector('[data-act="pics"]'); b.click(); b.click(); })()`);
  await check('Service Worker が答えなくても、保存場所から直接読んで出す', await until(slotsIn(6), 4000) && await js(`[...document.querySelectorAll('.cslot img')].every((i) => i.src.startsWith('blob:'))`));
  await js(`msgoBox.remove('msgo-comike', '/api/comike/circles/1/menus/1?v=1-a&event=c9&size=400')`);
  await js(`(() => { const b = document.querySelector('[data-act="pics"]'); b.click(); b.click(); })()`);
  await check('端末にない絵は枠の名前だけにして、取り直すことを知らせる', await until(`document.querySelector('.cstate').textContent.includes('読めない絵が 1 枚') && document.querySelectorAll('.cslot img').length === 5`, 4000));
  await send('Network.setBypassServiceWorker', { bypass: false }); await send('Network.setCacheDisabled', { cacheDisabled: false });
  await start('#/saved');
  await check('電波がなくても、保存済みの表紙が出る', await until(`document.querySelector('.book[data-key="work:${kept1}"] img')?.naturalWidth > 0`, 4000));
  await press(`.book[data-key="work:${kept1}"]`); await check('電波がなくても、保存した本が開く', await until(opens, 2500));
  await js(`history.back()`); await until(`location.hash === '#/saved' && !!document.querySelector('[data-drop-event]')`);
  await js(`import('/js/comike-data.js').then(async (m) => { if (!m.comike.board) await m.loadKept(); m.changeCircle(m.comike.byId.get(1), { memo: 'あとで送るメモ' }); await m.addPhoto(m.comike.byId.get(1), 'menu', new Blob(['絵'], { type: 'image/jpeg' })); })`); await sleep(900);
  await js(`document.querySelector('[data-drop-event="c9"]').click()`); await until(asking);
  await check('即売会：つながらないときは、消すと見られなくなることと、送っていない変更は残ることを書く', (await text('.ask')).includes('見られなくなります') && (await text('.ask')).includes('変更 2 件は消さず'), () => text('.ask'));
  await yes();
  await check('即売会：保存済みからも消せる。まだ送っていないメモと絵は残す', await until(`!document.querySelector('[data-event="c9"]')`) && (await fairs()) === '{"c9+":1,"c8":1}' && (await js(`localStorage.getItem('msgo.comike.pending')`)).includes('あとで送るメモ') && !(await js(recorded)).includes('c9'), async () => `${await fairs()} ${await js(recorded)}`);
  await go('#/comike');
  await check('即売会：消したあとは、端末に保存していないと出す', await until(`document.querySelector('.screen .empty')?.textContent.includes('まだ保存していません')`), () => text('.screen'));
  await go('#/saved'); await until(`!!document.querySelector('.book')`);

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
