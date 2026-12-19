# データの救出のプロンプト

[data-recovery.md](data-recovery.md) の作業を Claude Code に頼むときの文。上から順に 1 つずつ、新しいセッションで貼る。どれも、共通ルール（AgentRules の AGENTS.md）と、このリポジトリの AGENTS.md に従う前提。

## P1. 土台

```
docs/design/data-recovery.md の P1（土台）をやって。先に「守ること」と「構成」を読む。
- MediaShelf.Recovery（net10.0）と MediaShelf.Recovery.Helper（net10.0-windows、requireAdministrator）を作り、slnx とテストのプロジェクトに足す。
- IBlockSource（.img と物理ディスク）・MBR／GPT・NTFS の生きているファイルの読み取り（ブートセクター・MFT のレコードと fixup・属性・data run）を作る。$I の読み取りは RecycleBinFolder.Read と同じ形式なので、Recovery へ移して両方から使う（振る舞いは変えない）。
- テストの複製は tools/make-recovery-fixture.ps1 で作り、tests の下に ZIP で置く。作る前に、置く大きさを私に伝える。
- Helper と本体は名前付きパイプ（EngineClient と同じ形）で話す。パイプの ACL は今のユーザーだけにする。
- 元のディスクへの書き込みが起こらないこと（読み取り専用で開く・書き出し先が同じ物理ディスクなら拒む）をテストで固定する。
- 画面はまだ作らない。ADR 0023 を書き、テストを通して commit・push する。物理ディスクを読む部分は「実機では未確認」と書き、私が試すコマンドを書く。
```

## P2. 残っているファイルの取り出しと画面

```
docs/design/data-recovery.md の P2（R2 と画面）をやって。先に docs/design/ui-principles.md と refactoring-plan.md の 0 章を読む。
- 画面は設計書の「画面」の節のとおり（カードを並べる形）。作る前に RenderTargetBitmap で描いて見せる。私が選んでから作る。サイドバーは「ツール」に「データの救出」を 1 つ足すだけで、ほかの位置は変えない。
- 写し方は MoveExecutor.CopyFiles と同じく、一時の名前で写して照合してから名前を付ける。日時は元のまま。
- 終わったら docs/spec/recovery.md を作り、AGENTS.md の表に 1 行足し、CHANGELOG を直す。テストを通して commit・push する。最後に、私が実機で試す操作の一覧を書く。
```

## P3. ごみ箱（ほかのユーザー・古い PC）

```
docs/design/data-recovery.md の P3（R3）をやって。
- $Recycle.Bin の全 SID を読む。元に戻すことはせず、書き出し先へ写す。
- 今のごみ箱の画面（仕様 7.3）は変えない。
- テストの複製に $I（v1・v2）を入れてテストする。仕様・CHANGELOG を直し、commit・push する。
```

## P4. ディスクの複製

```
docs/design/data-recovery.md の P4（R1 ディスクの複製）をやって。
- 3 段の読み方・.img.map・止めたところからの再開・読めないセクターの 0 埋めを作る。
- 読めないセクターを混ぜた疑似の IBlockSource でテストする（地図・0 埋め・再開・中止）。
- 読めないものが急に増えたときに止めるかを聞く条件は、作る前に私に案を見せる。
- テストを通して commit・push する。実機の古いディスクでは私が試すので、手順を書く。
```

## P5. MFT の走査

```
docs/design/data-recovery.md の P5（R5）をやって。
- 消したレコードを探し、名前とフォルダーを組み立て、$Bitmap で「良い／一部上書き／中身なし」を決める。
- テストの複製で、消しただけのファイルが「良い」で中身まで一致し、消したあと上書きしたものが「一部上書き」になることを確かめる。
- 20 万レコードで速さを測り、結果を報告する。仕様・CHANGELOG を直し、commit・push する。
```

## P6. カービング

```
docs/design/data-recovery.md の P6（R6）をやって。
- 型の表のとおり作る。型ごとに、正しいファイル・途中で切れたファイル・偽の先頭を含むデータでテストする。
- 空いているクラスターだけを読む形を既定にし、R5 で取り出したものと中身が同じものは出さない。
- 1 TB を読む時間の見積もりを、テストの速さから出して報告する。仕様・CHANGELOG を直し、commit・push する。
```

## P7. シャドウコピー（調査）

```
docs/design/data-recovery.md の P7（R4）をやって。まず作らずに調べる。
- つないだ古いシステムのディスクのシャドウコピーがこの PC から見えるかを、私が実機で確かめるためのコマンドを書いて。
- 私が結果を伝えたら、見えるなら R4 を作り、見えないなら設計書の R4 に「作らない」と理由を書いて閉じる。
```

## P8. 外部のツール

```
docs/design/data-recovery.md の P8（R7）をやって。
- PhotoRec は同梱せず、設定で場所を選ぶ。winfr は入っているかを探す。引数は winfr /? の出力を私に貼ってもらってから決める。
- どちらも書き出し先が別の物理ディスクであることを、起動の前に確かめる。
- 仕様・CHANGELOG を直し、commit・push する。実機では未確認と書く。
```
