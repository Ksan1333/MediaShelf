// 端末の保存場所（IndexedDB）。画面（kept.js）と Service Worker（sw.js）の両方で使うので、ふつうのスクリプトにして self.msgoBox に置く。
//
// Cache Storage は使わない（2026-12-31 ユーザー指摘「GO アイコンを押してからの立ち上がりに 15 秒かかる」）。iPhone のブラウザー（WebKit）は、保存場所を 1 つ開くだけでも、
// アプリの全部の保存場所に入っているものを 1 件ずつ読み終えるまで答えない（CacheStorageManager::allCaches）。漫画は 1 ページが 1 件なので、保存するほど、画面が出るのも絵が出るのも遅れる。
// IndexedDB は、いくつ入れても開く時間が変わらない。
//
// - 保存した作品のページ・かけら・字幕は、作品ごとの DB（msgo-saved/<ID>）に分ける。消すときは DB ごと消す（大きい動画でもすぐ終わる）
// - 題名・ページの一覧・表紙は、msgo-saved にまとめる（一覧の表紙を出すのに、作品の数だけ開かなくて済む）。/pages か /files があれば、その作品は端末にある
// - 1 件は、中身（f。ArrayBuffer）と、種類などの印（h）。Blob のまま入れると、iPhone では読み戻せないことがある
// - 前の版で Cache Storage に入れたものは、js/moveold.js が移し終えるまで、ここにないときだけ見に行く（old）
self.msgoBox ??= (() => {
  const SAVED = 'msgo-saved', MOST = 6, READ_MS = 6000, WRITE_MS = 30000;
  const none = () => { /* 閉じるだけ */ };
  const soon = (ms, asked) => { let t; return Promise.race([asked, new Promise((_, no) => { t = setTimeout(() => no(Object.assign(new Error('端末の保存場所が答えません'), { name: 'TimeoutError' })), ms); })]).finally(() => clearTimeout(t)); };

  // ---------- 開く・閉じる ----------
  // 開いている DB（名前 → 開けたら IDBDatabase、なければ null になる約束）。使った順に並べ、多くなったら古いものから閉じる
  const doors = new Map();
  /** 開く。make でなければ、ないものを作らずに null を返す */
  const open = (name, make) => new Promise((ok, no) => {
    const r = indexedDB.open(name, 1);
    let missing = false;
    r.onupgradeneeded = () => { if (make) { r.result.createObjectStore('f'); r.result.createObjectStore('h'); } else { missing = true; r.transaction.abort(); } };
    r.onsuccess = () => ok(r.result);
    r.onerror = (e) => { e.preventDefault?.(); if (missing) ok(null); else no(r.error); };
  });
  function shut(name, door = doors.get(name)) {
    if (door && doors.get(name) === door) doors.delete(name);
    door?.then((db) => db?.close(), none);
  }
  function enter(name, make) {
    let door = doors.get(name);
    if (door) doors.delete(name);
    else {
      door = open(name, make);
      const drop = () => { if (doors.get(name) === door) doors.delete(name); };
      door.then((db) => { if (db) db.onversionchange = db.onclose = () => shut(name, door); else drop(); }, drop);
    }
    doors.set(name, door);
    for (const old of [...doors.keys()]) { if (doors.size <= MOST) break; if (old !== name) shut(old); }
    return door;
  }
  /**
   * 1 回の読み書き。離れて戻ったあとなどで、つながりが切れていたら、開き直して 1 回だけやり直す。
   * 作品ごとの DB は、入れるとき（put）にだけ作り、なければ undefined を返す。まとめて入れる DB は、いつでも作る（ないものを、絵を 1 枚出すたびに探し直さない）
   */
  async function run(name, mode, work, make = !name.includes('/')) {
    const ms = mode === 'readonly' ? READ_MS : WRITE_MS;
    for (let again = false, tries = 0; ;) {
      const door = enter(name, make);
      try {
        const db = await soon(ms, door);
        if (!db) {   // ない（読むだけのつもりで、ほかが先に開いていた分なら、作り直して開く）
          if (!make) return undefined;
          if (++tries > 3) throw new Error('端末の保存場所を作れません');
          continue;
        }
        return await soon(ms, new Promise((ok, no) => {
          const t = db.transaction(['f', 'h'], mode);
          let out;
          t.oncomplete = () => ok(out);
          t.onabort = () => no(t.error ?? new DOMException('途中で止まりました', 'AbortError'));
          work(t.objectStore('f'), t.objectStore('h'), (v) => { out = v; });
        }));
      } catch (e) {
        shut(name, door);
        if (again || e?.name === 'QuotaExceededError') throw e;
        again = true;
      }
    }
  }

  // ---------- 名前と DB ----------
  const PIECE = /^\/saved\/([^/]+)\/((?:page|f|s)\/.+)$/;
  /** [DB の名前, その中の名前, 作品（ページやかけらのとき）] */
  const at = (place, key) => { const m = place === SAVED && PIECE.exec(key); return m ? [`${SAVED}/${m[1]}`, m[2], m[1]] : [place, key, null]; };
  const whole = new Set();   // 端末にあると分かった作品
  /** その作品が端末に入っているか（保存していない作品のために、作品の DB を開きに行かない） */
  async function isWhole(id) {
    if (whole.has(id)) return true;
    const has = await run(SAVED, 'readonly', (_, h, done) => { for (const kind of ['pages', 'files']) { const r = h.getKey(`/saved/${id}/${kind}`); r.onsuccess = () => { if (r.result !== undefined) done(true); }; } });
    if (has) whole.add(id);
    return !!has;
  }

  // ---------- 読む・書く ----------
  /** 入っているもの { data: ArrayBuffer, head: { 名前: 値 } }。なければ undefined */
  async function get(place, key) {
    const [name, k, id] = at(place, key);
    if (id && !(await isWhole(id))) return undefined;
    const hit = await run(name, 'readonly', (f, h, done) => { const a = f.get(k), b = h.get(k); b.onsuccess = () => { if (b.result) done({ data: a.result, head: b.result }); }; });
    if (!hit && id) whole.delete(id);   // 消したあと
    return hit;
  }
  /** 印だけ（大きいかけらの中身を読まずに、入っているかを確かめる） */
  function headOf(place, key) {
    const [name, k] = at(place, key);
    return run(name, 'readonly', (_, h, done) => { const r = h.get(k); r.onsuccess = () => done(r.result); });
  }
  function put(place, key, data, head = {}) {
    const [name, k] = at(place, key);
    return run(name, 'readwrite', (f, h) => { f.put(data, k); h.put(head, k); }, true);
  }
  async function remove(place, keys) {
    const groups = new Map();
    for (const key of [keys].flat()) { const [name, k] = at(place, key); groups.set(name, [...(groups.get(name) ?? []), k]); }
    for (const [name, list] of groups) await run(name, 'readwrite', (f, h) => { for (const k of list) { f.delete(k); h.delete(k); } });
  }
  /** 入っているものの名前を全部。id を渡せば、その作品のページやかけらの名前（page/0・f/0/3 など） */
  const keys = async (place, id = null) => (await run(id == null ? place : `${place}/${id}`, 'readonly', (_, h, done) => { const r = h.getAllKeys(); r.onsuccess = () => done(r.result); })) ?? [];
  /** DB ごと消す */
  async function drop(name) {
    shut(name);
    await soon(READ_MS, new Promise((ok, no) => { const r = indexedDB.deleteDatabase(name); r.onsuccess = () => ok(); r.onerror = () => no(r.error); }));
  }
  /** 保存した作品を消す。先に「端末にある」の印を外す */
  async function dropWork(id) {
    whole.delete(id);
    await remove(SAVED, ['pages', 'files', 'work', 'thumb'].map((kind) => `/saved/${id}/${kind}`));
    await drop(`${SAVED}/${id}`);
  }

  // ---------- 前の版の保存場所（Cache Storage） ----------
  let olds = null;
  /** まだ残っている、前の版の保存場所の名前。iPhone では、残っている間、聞くだけで何秒もかかる */
  const oldNames = () => (olds ??= (typeof caches === 'undefined' ? Promise.resolve([]) : caches.keys()).then((all) => new Set(all.filter((n) => n.startsWith('msgo-'))), () => { olds = null; return new Set(); }));
  /** 前の版で入れたもの（Response）。なければ undefined */
  async function old(place, key) {
    if (!(await oldNames()).has(place)) return undefined;
    try { return await caches.match(key, { cacheName: place }); } catch { return undefined; }
  }

  const reply = (hit) => new Response(hit.data, { headers: hit.head });
  /** 入っているものを Response で。ここになければ、前の版の保存場所から */
  async function find(place, key) {
    const hit = await get(place, key).catch(() => undefined);
    return hit ? reply(hit) : old(place, key);
  }
  return { get, headOf, put, remove, keys, drop, dropWork, find, reply, old, oldNames, forgetOld: () => { olds = null; } };
})();
