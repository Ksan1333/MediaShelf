// モデル・LoRA の参考の作例（Civitai の版の画像を 4 枚まで）。一覧の行の高さを変えずに、横に並べる。
// 名前・情報の文字が使わずに空いている幅にだけ出す（入らない分は出さない。CSS の .model-thumbs）。
import { useState } from "react";
import { civitaiThumb } from "../lib/api";

export function ModelThumbs({ urls, name }: { urls: string[]; name: string }) {
  // 読めなかった画像（消された・つながらない）は出さない
  const [broken, setBroken] = useState<ReadonlySet<string>>(new Set());
  const shown = urls.filter((u) => !broken.has(u)).slice(0, 4);
  if (shown.length === 0) return null;
  return (
    <div className="model-thumbs" role="img" aria-label={`${name} の作例`} title="Civitai の作例（参考）">
      <div className="model-thumbs-in">
        {shown.map((u) => (
          <img
            key={u}
            src={civitaiThumb(u, 160)}
            alt=""
            loading="lazy"
            decoding="async"
            draggable={false}
            onError={() => setBroken((b) => new Set(b).add(u))}
          />
        ))}
      </div>
    </div>
  );
}
