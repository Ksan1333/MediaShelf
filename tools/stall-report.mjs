// crash.log の「画面の停止」の行（UiStallMonitor）を、画面ごと・直前の操作ごと・止まっていた場所ごとに数える（2026-12-17。refactoring-plan.md の 3-3）。
// 使い方: node tools/stall-report.mjs [--since 2026-12-01] [--top 10] [--log <crash.log>]…
//   --log を書かなければ、この PC の MediaShelf の crash.log と crash.log.old を読む。読むだけで、何も書かない。
// 出すのは印の名前（UiActivity.Mark）とメソッドの名前だけ。例外の行など、作品やパスの名前が入りうる行は読み飛ばす。
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

const args = process.argv.slice(2);
const value = (name, def) => (args.includes(name) ? args[args.indexOf(name) + 1] : def);
const since = value('--since', '').replaceAll('-', '/');
const top = Number(value('--top', 10));
const logs = args.flatMap((a, i) => (a === '--log' ? [args[i + 1]] : []));
if (!logs.length) {
  const folder = path.join(process.env.KSANHUB_HOME || path.join(os.homedir(), '.ksanhub'), 'MediaShelf', 'collect');
  logs.push(...['crash.log.old', 'crash.log'].map((n) => path.join(folder, n)).filter(fs.existsSync));
}
if (!logs.length) { console.error('crash.log が見つかりません'); process.exit(2); }

// 印の名前 → 画面
const screens = [
  [/^起動$/, '起動'], [/^終了処理$/, '終了'], [/^(CreatorDesk|CreatorShelf)/, '集める：作者'], [/^ArrivalWall/, '集める：届いたもの'], [/^Download(sPage)?\./, '集める：ダウンロード'],
  [/^HoverPreview/, '一覧：マウスを乗せたプレビュー'], [/^(AuthorIndex|TmpAuthors|BuildAuthors)/, '作者別・新着の整理（作者の索引）'], [/^(Apply|ApplyFilter|ApplyWorkChanges|MergeAsync(\.Apply)?)$/, '一覧（読み直し・入れ替え）'],
  [/^(ApplyDisk|ReadDrives|RefreshFolderListRows|UpdateBreadcrumbs|BuildDiskTree)$/, 'フォルダー・サイドバー'], [/^Mirror/, '控え（ミラー）'], [/^Player/, 'ビューア（動画）'], [/^AdoptLibrary/, '分けた窓'],
];
const screenOf = (mark) => screens.find(([r]) => r.test(mark))?.[1] ?? '（印なし）';

// 印は、止まっている間に付いたものか、止まる 1 秒前までのものだけを「直前の操作」と数える（何分も前の印は関係がない）
const markOf = (text) => {
  const marks = [...text.matchAll(/([^\s、（]+)（止ま(って|る) ([\d.]+) 秒(前|後)）/g)].map((m) => ({ name: m[1], during: m[4] === '後', sec: Number(m[3]) }));
  return (marks.filter((m) => m.during).at(-1) ?? marks.find((m) => m.sec <= 1))?.name ?? '（印なし）';
};

const stalls = [];
let started = 0;
for (const file of logs) {
  let place = null, ongoing = null;
  const close = () => { if (ongoing) stalls.push(ongoing); ongoing = null; };   // 止まったまま終わった
  for (const line of fs.readFileSync(file, 'utf8').split(/\r?\n/)) {
    const m = /^(\d{4}\/\d\d\/\d\d) (\S+) \[\d+\] (.*)$/.exec(line);
    if (!m || (since && m[1] < since)) continue;
    const text = m[3];
    if (text.startsWith('起動 版')) { close(); place = null; started++; continue; }
    if (text.startsWith('画面の停止の場所')) { place = /アプリの中では (.+?)・スタック (.*)$/.exec(text)?.slice(1) ?? null; continue; }
    const s = /^画面の停止 (続いている )?([\d.]+) 秒・直前の操作 (.*?)・GC の停止 (\d+) ms・gen2 (\d+) 回(.*)$/.exec(text);
    if (!s) continue;
    const top1 = place?.[1].split(' ← ')[0];
    const stall = { at: `${m[1]} ${m[2]}`, sec: Number(s[2]), mark: markOf(s[3]), gc: Number(s[4]) / 1000, backup: s[6].includes('バックアップ中'), downloads: Number(/ダウンロード中 (\d+)/.exec(s[6])?.[1] ?? 0),
      place: !place ? '（場所の記録なし）' : place[0] !== 'なし' ? place[0] : `（アプリの外）${top1}` };
    if (s[1]) { ongoing = stall; continue; }
    ongoing = null; place = null;
    stalls.push(stall);
  }
  close();
}

const width = (s) => [...s].reduce((n, c) => n + (c.charCodeAt(0) > 0xff ? 2 : 1), 0);
const pad = (s, n, left) => { const gap = ' '.repeat(Math.max(0, n - width(s))); return left ? gap + s : s + gap; };
function table(title, key, limit = Infinity) {
  const groups = new Map();
  for (const s of stalls) { const k = key(s), g = groups.get(k) ?? { k, n: 0, sum: 0, max: 0, gc: 0, over2: 0 }; g.n++; g.sum += s.sec; g.max = Math.max(g.max, s.sec); g.gc += s.gc; if (s.sec >= 2) g.over2++; groups.set(k, g); }
  const rows = [...groups.values()].sort((a, b) => b.sum - a.sum).slice(0, limit).map((g) => [g.k, String(g.n), g.sum.toFixed(1), g.max.toFixed(1), String(g.over2), g.gc.toFixed(1)]);
  const head = ['', '回数', '合計(秒)', '最長(秒)', '2秒以上', 'うちGC(秒)'];
  const w = head.map((h, i) => Math.max(width(h), ...rows.map((r) => width(r[i]))));
  console.log(`\n${title}`);
  for (const r of [head, ...rows]) console.log(r.map((c, i) => pad(c, w[i], i > 0)).join('  '));
}
const sum = stalls.reduce((n, s) => n + s.sec, 0);
console.log(`${stalls[0]?.at.slice(0, 10) ?? '-'} から ${stalls.at(-1)?.at.slice(0, 10) ?? '-'}・起動 ${started} 回・停止 ${stalls.length} 回・合計 ${sum.toFixed(1)} 秒（0.5 秒以上のものだけが記録される）`);
table('画面ごと', (s) => screenOf(s.mark));
table('直前の操作ごと', (s) => s.mark, top);
table('止まっていた場所ごと（0.8 秒以上止まったとき。アプリの中のメソッド）', (s) => s.place, top);
