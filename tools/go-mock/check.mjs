// MediaShelf Go の画面を headless の Edge で動かして確かめる（2026-12-17）。窓は出さない。依存なし。
// 使い方: node tools/go-mock/check.mjs [--shots <フォルダー>]   （--shots で画面の絵も残す）
// 見ること: 整理（新着・メディア）の画像・動画・音声・漫画・フォルダーが開けること、下のメニュー、並べ方・絞り込み、探す、画面のエラーが 0 件。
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
  await until(`document.querySelector('.shelf .book')`);
  await check('ギャラリー', (await js(`document.querySelectorAll('.screen .chips').length`)) === 0 && (await js(`document.querySelectorAll('.places a').length`)) <= 4);
  await check('下のメニューの並び', (await js(`[...document.querySelectorAll('.nav a')].map((a) => a.dataset.tab).join()`)) === 'gallery,transfer,resume,desk,settings');
  await js(`document.querySelector('[data-act="view"]').click()`);
  await js(`document.querySelector('.ask [data-v="reading"]').click()`);
  await until(`document.querySelector('.view-btn').textContent.includes('読みかけ')`);
  await check('並べ方と絞り込みのシート', await js(`document.querySelector('.view-btn').textContent.startsWith('読みかけ') && !!document.querySelector('.ask')`));
  await js(`document.querySelector('.ask [data-v="all"]').click(); document.querySelector('.ask [data-close]').click()`);
  await go('#/search');
  await until(`document.querySelector('.search input')`);
  await js(`(() => { const i = document.querySelector('.search input'); i.value = '灯台'; i.dispatchEvent(new Event('input')); })()`);
  await check('PC の棚を作者で探す', await until(`document.querySelectorAll('.shelf .book').length > 0 && document.querySelector('[data-count]').textContent !== ''`));
  await js(`document.querySelector('[data-act="search"]').click()`);
  // 保存済み：前の版で保存したもの（タグの記録がない）でも、作者で探せる
  await js(`localStorage.setItem(Object.keys(localStorage).find((k) => k.endsWith('view.filter'))?.replace('view.filter', 'saved') ?? 'msgo.saved', localStorage.getItem('msgo.saved') ?? '{}')`);
  await go('#/gallery?tab=saved');

  // 保存済み：端末の中だけで、作者とタグで探せる（外出先でも）
  await js(`localStorage.setItem('msgo.saved', JSON.stringify({ w1: { id: 'w1', title: '架空の保存', author: '灯台工房', pages: 3, size: 1, savedAt: '2026-01-01' }, w2: { id: 'w2', title: '別の保存', author: '別の人', tags: ['架空のタグ'], pages: 3, size: 1, savedAt: '2026-01-02' } }))`);
  await go('#/gallery?t=saved');
  await js(`document.querySelector('[data-act="search"]').click()`);
  for (const word of ['灯台工房', '架空のタグ']) {
    await js(`(() => { const i = document.querySelector('.search input'); i.value = '${word}'; i.dispatchEvent(new Event('input')); })()`);
    await sleep(500);
    await check(`保存済みを「${word}」で探す`, (await js(`document.querySelectorAll('.shelf .book').length`)) === 1);
  }
  await js(`localStorage.removeItem('msgo.saved'); document.querySelector('[data-act="search"]').click()`);

  for (const [place, hash] of [['新着', '#/desk'], ['メディア', '#/desk/media']]) {
    for (const [kind, media, opened] of [['画像', 'm1', `document.querySelector('.fview .fv-img')`], ['漫画', 'm2', `document.querySelector('.reader:not(.fview)')`],
      ['動画', 'm3', `document.querySelector('.fview .fv-video, .fview .fv-choice')`], ['音声', 'm4', `document.querySelector('.fview audio')?.src.includes('root=')`]]) {
      await go('#/gallery');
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
  await check('フォルダーの作品は中の一覧を出す', await until(`/^#\\/files\\//.test(location.hash) && document.querySelectorAll('.ftile').length === 5`) && await js(`document.querySelector('.nav [data-tab="desk"]').getAttribute('aria-current') === 'page'`));
  await press('.ftile');
  await check('フォルダーの作品の絵を開く', await until(`!!document.querySelector('.fview .fv-img')`));
  await js(`history.back()`); await sleep(300); await js(`document.querySelector('.top .back').click()`);
  await check('フォルダーの作品から整理へ戻る', await until(`location.hash === '#/desk' && !!document.querySelector('.dwork')`));
  await press('.dwork', 700);
  await check('長押しで操作のメニュー', await until(`[...document.querySelectorAll('.ask .item')].some((b) => b.textContent.includes('フォルダーへ移す'))`));
  await js(`document.querySelector('.ask [data-close]').click()`);
  const item = (label) => js(`[...document.querySelectorAll('.ask .item')].find((b) => b.textContent.includes('${label}'))?.click()`);
  for (const asks of [true, false]) {
    await go('#/desk/media?m=m5'); await until(`document.querySelector('.dwork')`);
    const work = await js(`[...document.querySelectorAll('.dwork')].map((x) => x.dataset.id).find((x) => x.endsWith('3') === ${asks})`);
    await press(`.dwork[data-id="${work}"]`, 700);
    await js(`document.body.click()`); // 指を離したときのクリック（画面の側が 1 回飲み込む）
    await check(`ゲームの操作のメニュー${asks ? '（EXE がいくつも）' : ''}`, await until(`[...document.querySelectorAll('.ask .item')].some((b) => b.textContent.includes('PC で起動する'))`));
    await item('PC で起動する');
    if (asks) { await check('起動するファイルを選ぶ', await until(`document.querySelector('.ask')?.textContent.includes('設定.exe')`)); await item('架空のゲーム.exe'); }
    await check('起動したら Moonlight を案内する', await until(`document.querySelector('.ask')?.textContent.includes('Moonlight')`));
    await js(`document.querySelector('.ask [data-r="cancel"]')?.click()`);
  }
  await go('#/files'); await until(`document.querySelector('.list.files')`);
  await check('公開フォルダーの一覧に作品を出さない', (await js(`document.querySelectorAll('.list.files .item').length`)) === 2);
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
