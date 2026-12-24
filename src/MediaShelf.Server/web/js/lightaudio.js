// 音声の作品を軽く保存する（2026-12-24 ユーザー「GO でダウンロードするのが遅い」）。作品には同じ曲の mp3 と wav が両方入っていることが多く、
// 全部を運ぶと 10 倍ほどの量になる。同じ曲の軽い形があれば wav・flac は運ばず、なければ PC が作り直した軽い形を運ぶ。
const HEAVY = /\.(wav|flac)$/i, LIGHT = /\.(mp3|m4a|m4b|aac|ogg|oga|opus)$/i;
/** 形だけを表す言葉（「mp3」「WAV 版」「ハイレゾ音源」「320kbps」） */
const FORMAT = /mp3|wave?|flac|m4a|aac|ogg|opus|ハイレゾ|hi-?res|ロスレス|lossless|(高|低|最高)音質|軽量|圧縮|\d+\s*(kbps|bit|k?hz)/g;
const plain = (s) => s.normalize('NFKC').toLowerCase();
const words = (s) => s.replace(/[\s\p{P}\p{S}]+/gu, ' ').trim();
/** 形の言葉を外したフォルダーの名前。形の言葉が入っていたら、付いてくる番号や「版」も外す（「1_mp3」と「2_wav」を同じにする） */
function bare(s) {
  const t = plain(s), cut = t.replace(FORMAT, ' ');
  return cut === t ? words(t) : words(cut.replace(/^[\s\d._-]+/, '').replace(/版|形式|音源|ファイル|データ/g, ' '));
}
/** どの曲か：置き場所と名前から、形の違いだけを外したもの。同じなら同じ曲（SE あり・なしのように中身の違うものは、別の曲のまま） */
function trackOf(path) {
  const parts = path.split('/'), name = parts.pop().replace(/\.[^.]+$/, '');
  return [...parts.map(bare).filter(Boolean), words(plain(name).replace(FORMAT, ' '))].join('/');
}
export const isHeavy = (name) => HEAVY.test(name);
/** 同じ曲の軽い形があるファイルを抜いた一覧（並びは元のまま） */
export function lightFiles(files) {
  const have = new Set(files.filter((f) => LIGHT.test(f.name)).map((f) => trackOf(f.path)));
  return files.filter((f) => !isHeavy(f.name) || !have.has(trackOf(f.path)));
}
/** 運ぶ量の見当。PC が作り直す曲は、AAC 256 kbps にした大きさをおよそで数える */
export const lightSize = (files) => files.reduce((n, f) => n + (f.stored ?? (!isHeavy(f.name) ? f.size : Math.round(f.size / (/\.flac$/i.test(f.name) ? 3 : 6)))), 0);
