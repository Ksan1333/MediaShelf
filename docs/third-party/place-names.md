# 地名の表と地図の絵

| もの | 入手元 | ライセンス | コード |
| --- | --- | --- | --- |
| 地名の表（`src/MediaShelf.Organizing/places.tsv.gz`。同梱） | GeoNames（https://www.geonames.org/ ）の `JP.zip`・`cities15000.zip`・`alternatenames/JP.zip`（2026-12-20 に取得） | CC BY 4.0。表記は配布物の THIRD-PARTY-NOTICES.txt | `PlaceNames.cs`、作る道具は `tools/places/build.py` |
| 地図の絵（同梱しない。「撮影地の地図」を入れて画面を開いたときに取る） | OpenStreetMap（https://tile.openstreetmap.org/ ） | データは ODbL。地図の右下に「© OpenStreetMap contributors」を出す | `MapTiles.cs` |

## 地名の表

- 日本は市区町村（政令市の区は市の名前にまとめる。町村の日本語名が GeoNames になかった 5 つは `build.py` に書いた）、ほかの国は人口 5 万人以上の都市と首都・州都。国の名前は Node の `Intl.DisplayNames`。
- いちばん近い代表点の名前を出すので、市区町村の境では隣の名前になることがある。100 km 以内に点がなければ「そのほかの場所」。

## 地図の絵の取り方（https://operations.osmfoundation.org/policies/tiles/ 。2026-12-20 に確認）

- 見えている所の絵だけを取る。先に取っておく・まとめて落とす機能は作らない。
- User-Agent にアプリの名前と版を入れる（個人の情報は入れない）。
- 応答の期限（Cache-Control・Expires。なければ 7 日）まで手元のものを使い、切れたら ETag で確かめ直す。断られたら休む。
- 出典を、隠れない形で地図の右下に出す。
