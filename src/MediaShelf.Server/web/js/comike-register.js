// 即売会のサークルに、X・pixiv の URL と絵を入れる欄（2026-12-29 ユーザー希望「スマホでも登録できるようにしたい」）。
// - アカウントの URL は、そのサークルの X・pixiv になる。投稿と作品の URL は「告知のページ」に並び、絵は PC の即売会の「…」から保存する（X は自動の読み取りを断っているので、PC が裏で取りに行くことはしない）
// - 絵は、スマホに保存した画像やスクリーンショットから選ぶ。縮めてから送るので、会場の弱い電波でも送りやすい
// どちらも端末に先に入り、つながったときに PC へ届く（comike-data.js）
import { net } from './api.js';
import { addPhoto, changeCircle, comike, linksOf } from './comike-data.js';
import { toast } from './files.js';
import { icon } from './icons.js';
import { offlineSupported } from './offline.js';

/** 送る絵の長辺（お品書きの細かい字が読める大きさ） */
const LONGEST = 2400;

/** kinds：入れられる絵の種類（[名前, 見せる名前]） */
export const registerHtml = (kinds) => `<h2 class="section-title">登録</h2>
  <form class="creg"><input class="plain-input" type="text" inputmode="url" autocapitalize="off" autocorrect="off" autocomplete="off" spellcheck="false" enterkeyhint="done" placeholder="X・pixiv の URL を貼る" aria-label="X・pixiv の URL"><button class="btn" disabled>登録</button></form>
  <div class="cbtns cadds" role="group" aria-label="スマホの画像を入れる">${kinds.map(([kind, name]) => `<label class="btn">${icon.plus(16)}${name}<input class="sr" type="file" accept="image/*" ${kind === 'cut' ? '' : 'multiple'} data-add="${kind}" aria-label="${name}の画像を選ぶ"></label>`).join('')}</div>
  <p class="note">URL は、アカウント・投稿・作品のどれでも。絵は、スマホに保存した画像から選びます。</p>`;

/** 欄を動くようにする。now は今のサークルを返し、done は入れたあとの描き直し */
export function bindRegister(root, kinds, now, done) {
  const form = root.querySelector('.creg'), input = form.querySelector('input'), button = form.querySelector('button');
  input.addEventListener('input', () => { button.disabled = !input.value.trim(); });
  form.addEventListener('submit', (e) => {
    e.preventDefault();
    const { posts, x, pixiv } = linksOf(input.value);
    if (!posts.length && !x && !pixiv) { toast(input.value.trim() ? 'X か pixiv の URL が見つかりません。アカウント・投稿・作品のページの URL を貼ってください。' : 'URL を貼ってください。', 6000); return; }
    changeCircle(now(), { links: [...posts, x && `https://x.com/${x}`, pixiv && `https://www.pixiv.net/users/${pixiv}`].filter(Boolean).join(' ') });
    input.value = '';
    button.disabled = true;
    input.blur();
    done();
    const accounts = [x && `X（@${x}）`, pixiv && `pixiv（${pixiv}）`].filter(Boolean).join('と ');
    toast([accounts && `${accounts}を登録しました。`, posts.length && `投稿を ${posts.length} 件登録しました。絵は、PC の即売会の「…」から保存できます。`].filter(Boolean).join(''), 7000);
  });
  root.querySelectorAll('[data-add]').forEach((box) => box.addEventListener('change', async () => {
    const files = [...box.files], kind = box.dataset.add, name = kinds.find(([k]) => k === kind)[1];
    box.value = '';   // 同じ画像をもう一度選べるように
    if (!files.length) return;
    if (!offlineSupported && !net.online) { toast('PC につながっていません。このアドレスでは、つながっているときだけ絵を入れられます。', 6000); return; }
    const { event } = comike.board;
    let added = 0, why = '';
    toast(`${name}を入れています…`, 60_000);
    for (const file of files) {
      const blob = await shrink(file);
      if (!blob) { why = '画像として読めませんでした'; continue; }
      if (comike.board?.event !== event) return;   // 縮めている間に、別の回へ切り替えた
      try { await addPhoto(now(), kind, blob); added++; } catch (e) { why = e.status ? e.message : offlineSupported ? 'この端末の空きが足りないかもしれません' : 'PC につながりませんでした'; }
    }
    done();
    toast(!why ? `${name}を ${added} 枚入れました。` : added ? `${name}を ${added} 枚入れました。残りの ${files.length - added} 枚は入れられませんでした（${why}）。` : `${name}を入れられませんでした（${why}）。`, why ? 7000 : 3200);
  }));
}

/** 縮めて JPEG にする（iPhone の HEIC も、ここで JPEG になる）。画像でない・小さすぎるものは null */
async function shrink(file) {
  const url = URL.createObjectURL(file);
  try {
    const img = new Image();
    img.src = url;
    await img.decode();
    const { naturalWidth: w, naturalHeight: h } = img, k = Math.min(1, LONGEST / Math.max(w, h));
    if (Math.min(w, h) < 40) return null;
    const canvas = Object.assign(document.createElement('canvas'), { width: Math.max(1, Math.round(w * k)), height: Math.max(1, Math.round(h * k)) }), g = canvas.getContext('2d');
    g.fillStyle = '#fff';   // JPEG は、透けた所が黒くなる
    g.fillRect(0, 0, canvas.width, canvas.height);
    g.imageSmoothingQuality = 'high';
    g.drawImage(img, 0, 0, canvas.width, canvas.height);
    return await new Promise((done) => { canvas.toBlob(done, 'image/jpeg', 0.88); });
  } catch { return null; } finally { URL.revokeObjectURL(url); }
}
window.addEventListener('msgo:comike-refused', (e) => toast(`PC に入れられなかった絵があります（${e.detail}）。`, 7000));
