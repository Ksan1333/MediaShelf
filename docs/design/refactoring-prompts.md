# 改良とリファクタリングのプロンプト

[refactoring-plan.md](refactoring-plan.md) の作業を Claude Code に頼むときの文。上から順に 1 つずつ、新しいセッションで貼る。どれも、共通ルール（AgentRules の AGENTS.md）と、このリポジトリの AGENTS.md に従う前提。

## A. MediaShelf Go の改良（6 章。最初に行う）

```
docs/design/refactoring-plan.md の 6 章（MediaShelf Go の改良）をやって。
順番は 6-3（整理で中身を開けない不具合）→ 6-1（下のメニューを ギャラリー／転送／前回開いた作品／整理／設定 にする）→ 6-2（窮屈さを減らす）。
- 6-3 は計画に書いた原因（desk.js の workMenu の「読む」の条件と、PhoneWork にルートの ID と相対パスがないこと）をまずコードで確かめてから直す。画像・動画・音声は必ず開けるようにする（新着の作品も）。作品を押したときに「開く」にするか、操作のシートのままにするかは、作る前に私に聞いて。
- 6-1 で「検索」の画面をなくすときは、今の検索でできること（タイトル・作者・タグ、保存済みでも探せる）を落とさない。整理が使えないときもタブの位置は変えず、理由を出す。
- 6-2 は案なので、作る前に tools/go-mock で iPhone の幅（390px）の画面を撮って、今の形と案の形を並べて見せて。私が選んでから作る。
- 終わったら、変える前と後の画面を撮って見せる。docs/design/mediashelf-go.md・仕様書・CHANGELOG を直し、テストを通して commit・push する。実機の iPhone では確かめられないので「実機では未確認」と書く。
```

## B. 仕様書を「今の振る舞い」だけにする（1 章）

```
docs/design/refactoring-plan.md の 1 章（ドキュメントのリファクタリング）をやって。1-1 から 1-5 を順に、1 つ終わるごとに commit・push する。
- 消す・移す前に、その中身が CHANGELOG か docs/history/ に残っていることを確かめる。今の振る舞いの説明は 1 行も落とさない。
- 1-3 で分けたら、APP_SPECIFICATION.md は目次にし、各ファイルの大きさを表にして報告する（目標：1 ファイル 60 KB 以下、合計 150 KB 以下）。
- 1-4 の tools/spec-html.ps1 は Windows でしか確かめられないので、直したら「実機では未確認」と書き、私が動かすコマンドを 1 行で示す。AgentRules の MediaShelf の Release の行も、分けた仕様書に合わせて直す。
- コードには触らない。
```

## C. CatalogStore を分ける（2-1）

```
docs/design/refactoring-plan.md の 2-1（CatalogStore を分ける）をやって。
- 振る舞いは変えない。公開しているメソッドの名前と引数は変えず、表ごと（作品・タグ・作者・メディア・移行など）に partial クラスへ分ける。
- 分ける前と後で、テストを全部通す（数と結果を報告する）。
- 1 commit で 1 まとまりにし、終わるごとに push する。
```

## D. ShellView・ShellViewModel を分ける（2-2・2-3）

```
docs/design/refactoring-plan.md の 2-2 と 2-3（ShellView と ShellViewModel を分ける）をやって。
- 見た目と振る舞いは変えない。サイドバー・上の帯（パンくず・検索）・一覧・ビューアの枠・右下の進み具合を、1 つずつ UserControl と ViewModel に分ける。1 部品 1 commit。
- 分けるたびに、テストを全部通し、主な画面（ホーム・フォルダー・メディア別・作者別・新着の整理・設定・作る）を RenderTargetBitmap で描いて、分ける前の絵と並べて比べる。違いがあれば直してから次へ進む。
- 画面を触って確かめることはしないので、最後に私が試す操作の一覧を書く。
```

## E. LibraryService・DownloadService を分ける（2-4・2-5）

```
docs/design/refactoring-plan.md の 2-4 と 2-5（LibraryService と DownloadService を分ける）をやって。
- 振る舞いは変えない。LibraryService は走査・移動・削除・タグなどの役割ごと、DownloadService はサイトごとの処理と、キュー・保存の共通部分に分ける。
- 1 まとまり 1 commit。毎回テストを全部通す。足りないテストがあれば、分ける前に足す（今の振る舞いを固定するため）。
```

## F. 検証（3 章）

```
docs/design/refactoring-plan.md の 3 章（検証）のうち、3-3（画面の停止の集計）をやって。
- crash.log の UiStallMonitor の行を読み、画面ごと・直前の操作ごとに、回数・合計の時間・いちばん長い停止を表にするスクリプトを tools/ に作る。
- この PC の crash.log で動かし、上位 10 件を報告する。原因の見当がつくものは、コードの場所も書く。直すのは私が選んでから。
```

3-1（GPU）・3-2（20 万件）・3-4（手数）は持ち主が PC で行う。結果を伝えて「この結果で 4 章の順番を決めて」と頼む。

## G. 使いやすさの改良（4 章）・見た目（5 章）

```
docs/design/refactoring-plan.md の 4-<番号> をやって。
- 作る前に、今の形と直したあとの形を RenderTargetBitmap で描いて並べて見せる。私が選んでから作る。
- 0 章のルール（ボタンの位置を変えない、使えないボタンは淡色で残す）を守る。
```
