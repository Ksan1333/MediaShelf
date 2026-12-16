// 窯出しの「組」（サイドバーの見本）: LoRA の組と言葉の組を、夜なべを開かずに作る・直す・消す画面。
// 言葉の組はワイルドカードそのもの（2026-11-19 にワイルドカードのタブをここにまとめた。WildcardsPanel は消した）。
// LoRA の組は設定の「LoRA の組」（夜なべの「LoRA の組から ▾」で読み込む）、
// 言葉の組はワイルドカード（夜なべの「言葉の組から ▾」で読み込む。本文に __名前__ と書いても使える）に入れる。
// 夜なべのカードで名前を付けた組も、同じ所に入るので、ここに並ぶ。
// 2026-11-19 に足した。
// 1 つの LoRA は 1 つの組にだけ入れる（2026-11-20。lib/loraGroups）: ほかの組に入っている LoRA は、足す欄に灰色で出して選べず、
// 「ジャンルから ▾」でも除く。前から 2 つの組に入っているもの（この決まりの前に入れたもの）は消さずに、印を付けて見せる。
import { useEffect, useMemo, useRef, useState, type CSSProperties, type KeyboardEvent as ReactKeyboardEvent, type MouseEvent, type PointerEvent as ReactPointerEvent } from "react";
import { useFitHeight } from "../lib/useFitHeight";
import { ModelPicker, type PickerOption } from "./ModelPicker";
import { ask, openMenu, openMenuAt, toast, type MenuItem } from "./Overlay";
import { WORD_PRESETS, parseOptions, wildcardName } from "./ExplorePanel";
import { compareGenres } from "../lib/genre";
import { api, previewsOf, shortModelName, type SavedLoraGroup, type Wildcard } from "../lib/api";
import { loraGroupCounts, loraKey, loraOwners, sameGroupName as sameName, takenElsewhere, takenText } from "../lib/loraGroups";

/** 編集中のもの。orig は元の名前（新しく作るときは null） */
type Edit = { kind: "lora"; orig: string | null; name: string; loras: string[] } | { kind: "word"; orig: string | null; name: string; text: string };

/** 言葉の組の候補（1 行に 1 つ。空の行は捨てる。同じものは 1 つに） */
const lines = (s: string) => [...new Set(s.split("\n").map((x) => x.trim()).filter(Boolean))];

const sameEdit = (a: Edit | null, b: Edit | null) => JSON.stringify(a) === JSON.stringify(b);

export function GroupsPanel() {
  const [loraGroups, setLoraGroups] = useState<SavedLoraGroup[]>([]);
  const [wildcards, setWildcards] = useState<Wildcard[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [edit, setEditState] = useState<Edit | null>(null);
  // 開いたときの中身（変えたかどうかを見る）
  const [base, setBase] = useState<Edit | null>(null);
  const dirty = !!edit && !sameEdit(edit, base);

  // 手持ちの LoRA（ComfyUI から見えるもの。OFF にしたものは入らない）と、その作例・ベースモデル・ジャンル
  const [options, setOptions] = useState<PickerOption[]>([]);
  const [lorasRead, setLorasRead] = useState(false);

  useEffect(() => {
    api
      .getLoraGroups()
      .then(setLoraGroups)
      .catch((e) => setError(String(e)));
    api
      .listWildcards()
      .then(setWildcards)
      .catch((e) => setError(String(e)));
    Promise.all([api.localModels(), api.getLoraGenres().catch(() => ({}) as Record<string, string>)])
      .then(([list, manual]) => {
        const opts = list
          .filter((m) => m.kind === "LORA" && !m.archived)
          .map(
            (m): PickerOption => ({
              value: m.name,
              previews: previewsOf(m.sidecar),
              note: m.sidecar?.baseModel ?? null,
              keywords: m.sidecar?.modelName ?? null,
              genre: manual[loraKey(m.name)] ?? m.genre ?? null,
            }),
          )
          .sort((a, b) => a.value.localeCompare(b.value));
        setOptions(opts);
        setLorasRead(true);
      })
      .catch(() => setLorasRead(false));
  }, []);

  // 画面を窓の高さに収め、カードの中だけをスクロールする（2026-11-19）
  const fitPage = useFitHeight(12, true);
  // 行の左のつまみをつまんで上下に動かして並べ替える（2026-11-20）
  const loraDrag = useRowDrag((i, to) => moveLoraGroup(i, to));
  const wordDrag = useRowDrag((i, to) => moveWord(i, to));

  /** LoRA の組を並べ替える（並びのまま保存する） */
  const moveLoraGroup = (i: number, to: number) => {
    const next = move(loraGroups, i, to);
    if (next === loraGroups) return;
    setLoraGroups(next);
    api
      .setLoraGroups(next)
      .then(setLoraGroups)
      .catch((e) => toast(`並べ替えを保存できませんでした: ${String(e)}`, "bad"));
  };
  /** 言葉の組を並べ替える（並びを設定に保存する） */
  const moveWord = (i: number, to: number) => {
    const next = move(wildcards, i, to);
    if (next === wildcards) return;
    setWildcards(next);
    api
      .setWildcardOrder(next.map((w) => w.name))
      .then(setWildcards)
      .catch((e) => toast(`並べ替えを保存できませんでした: ${String(e)}`, "bad"));
  };

  const byKey = useMemo(() => new Map(options.map((o) => [loraKey(o.value), o])), [options]);
  // LoRA ごとの、入っている組の数（2 以上なら、この決まりの前にほかの組にも入れたもの）
  const groupCount = useMemo(() => loraGroupCounts(loraGroups), [loraGroups]);
  // 直している組のほかの組に入っている LoRA と、その組の名前（足す欄では灰色にして選べなくする）
  const editOrig = edit?.kind === "lora" ? edit.orig : null;
  const owners = useMemo(() => loraOwners(loraGroups, editOrig), [loraGroups, editOrig]);
  // 直している組に、保存したときから入っているもの（ほかの組との重なりは、これなら前からのもの＝黄色、ほかは新しく足したもの＝赤）
  const origKeys = useMemo(() => new Set((editOrig ? (loraGroups.find((g) => sameName(g.name, editOrig))?.loras ?? []) : []).map(loraKey)), [loraGroups, editOrig]);

  /** 編集を始める（直している途中なら、捨ててよいか聞く） */
  const begin = async (next: Edit | null) => {
    if (dirty) {
      const ok = await ask({ title: "直している途中の組があります", message: "保存していない変更を捨てて、ほかの組を開きますか？", ok: "捨てて開く", danger: true });
      if (!ok) return;
    }
    setError(null);
    setEditState(next);
    setBase(next);
  };
  const setEdit = (e: Edit) => setEditState(e);

  const openLora = (g: SavedLoraGroup) => void begin({ kind: "lora", orig: g.name, name: g.name, loras: [...g.loras] });
  const openWord = (w: Wildcard) => void begin({ kind: "word", orig: w.name, name: w.name, text: w.items.join("\n") });
  const newLora = (name = "", loras: string[] = []) => void begin({ kind: "lora", orig: null, name, loras });
  const newWord = (name = "", text = "") => void begin({ kind: "word", orig: null, name, text });

  // ---- LoRA の組 ----
  async function saveLora(e: Extract<Edit, { kind: "lora" }>) {
    const name = e.name.trim();
    if (!name) return setError("組の名前を書いてください（絵柄・キャラ・ポーズなど）");
    if (e.loras.length === 0) return setError("LoRA を 1 つ以上足してください");
    try {
      const fresh = await api.getLoraGroups();
      if (fresh.some((x) => sameName(x.name, name) && !(e.orig && sameName(x.name, e.orig)))) return setError(`「${name}」という LoRA の組はもうあります。別の名前にしてください`);
      // ほかの組に入っている LoRA は入れない（前からこの組にも入っていたものは残せる）
      const before = e.orig ? (fresh.find((x) => sameName(x.name, e.orig!))?.loras ?? []) : [];
      const taken = takenElsewhere(fresh, e.orig, e.loras, before);
      if (taken.length > 0) {
        // ほかの所（夜なべのカードなど）で組が変わっていることもあるので、読み直して、どの行がかぶったかを出す
        setLoraGroups(fresh);
        return setError(`${takenText(taken)}に入っています。1 つの LoRA は 1 つの組にだけ入れられるので、外してから保存してください`);
      }
      const item = { name, loras: [...e.loras] };
      const at = e.orig ? fresh.findIndex((x) => sameName(x.name, e.orig!)) : -1;
      const list = at >= 0 ? fresh.map((x, j) => (j === at ? item : x)) : [...fresh, item];
      setLoraGroups(await api.setLoraGroups(list));
      const saved: Edit = { ...e, orig: name, name };
      setEditState(saved);
      setBase(saved);
      setError(null);
      toast(`LoRA の組「${name}」を保存しました（${e.loras.length} 個）`, "good");
    } catch (err) {
      setError(`保存できませんでした: ${String(err)}`);
    }
  }
  async function removeLora(name: string) {
    const ok = await ask({ title: `LoRA の組「${name}」を消しますか？`, message: "組だけを消します。LoRA のファイルと、今の夜なべの設定はそのままです。", ok: "消す", danger: true });
    if (!ok) return;
    try {
      const fresh = await api.getLoraGroups();
      setLoraGroups(await api.setLoraGroups(fresh.filter((x) => !sameName(x.name, name))));
      if (edit?.kind === "lora" && edit.orig && sameName(edit.orig, name)) {
        setEditState(null);
        setBase(null);
      }
      toast(`LoRA の組「${name}」を消しました`, "good");
    } catch (err) {
      setError(`消せませんでした: ${String(err)}`);
    }
  }
  /** ジャンル（絵柄・キャラなど）ごとの LoRA から、新しい組を作る（ほかの組に入っているものは除く） */
  const genreMenu = (ev: MouseEvent<HTMLButtonElement>) => {
    const r = ev.currentTarget.getBoundingClientRect();
    const byGenre = new Map<string, string[]>();
    for (const o of options) if (o.genre) byGenre.set(o.genre, [...(byGenre.get(o.genre) ?? []), o.value]);
    const genres = [...byGenre.entries()].sort((a, b) => compareGenres(a[0], b[0]));
    const taken = loraOwners(loraGroups);
    const items: MenuItem[] =
      genres.length === 0
        ? [{ label: lorasRead ? "ジャンルの分かる LoRA がありません" : "手持ちの LoRA を読めませんでした", onSelect: () => {}, disabled: true }]
        : genres.map(([g, list]): MenuItem => {
            const free = list.filter((v) => !taken.has(loraKey(v)));
            const skip = list.length - free.length;
            if (free.length === 0) return { label: `ジャンル「${g}」の ${list.length} 個は、どれもほかの組に入っています`, onSelect: () => {}, disabled: true };
            return {
              label: `ジャンル「${g}」の ${free.length} 個で作る${skip > 0 ? `（ほかの組に入っている ${skip} 個は除く）` : ""}`,
              onSelect: () => newLora(loraGroups.some((x) => sameName(x.name, g)) ? "" : g, free),
            };
          });
    openMenuAt(r.left, r.bottom + 4, items, ev.currentTarget);
  };

  // ---- 言葉の組（ワイルドカード） ----
  async function saveWord(e: Extract<Edit, { kind: "word" }>) {
    const name = wildcardName(e.name);
    const items = lines(e.text);
    if (!name) return setError("組の名前を書いてください（表情・ポーズなど）");
    if (items.length === 0) return setError("候補を 1 つ以上書いてください（1 行に 1 つ）");
    try {
      const fresh = await api.listWildcards();
      const renamed = e.orig !== null && e.orig !== name;
      if ((e.orig === null || renamed) && fresh.some((w) => w.name === name)) return setError(`「${name}」という言葉の組（ワイルドカード）はもうあります。別の名前にしてください`);
      await api.saveWildcard(name, items);
      // 名前を変えたら、前の名前のものを消す（本文に __前の名前__ と書いていると、その部分は選ばれなくなる）
      if (renamed && e.orig) await api.saveWildcard(e.orig, []);
      setWildcards(await api.listWildcards());
      const saved: Edit = { kind: "word", orig: name, name, text: items.join("\n") };
      setEditState(saved);
      setBase(saved);
      setError(null);
      toast(`言葉の組「${name}」を保存しました（${items.length} 語）${renamed ? `。本文に __${e.orig}__ と書いていたら __${name}__ に直してください` : ""}`, "good");
    } catch (err) {
      setError(`保存できませんでした: ${String(err)}`);
    }
  }
  async function removeWord(name: string) {
    const ok = await ask({ title: `言葉の組「${name}」を消しますか？`, message: `ワイルドカードの __${name}__ も消えます。本文で使っていると、その部分は選ばれなくなります。元に戻せません。`, ok: "消す", danger: true });
    if (!ok) return;
    try {
      await api.saveWildcard(name, []);
      setWildcards(await api.listWildcards());
      if (edit?.kind === "word" && edit.orig === name) {
        setEditState(null);
        setBase(null);
      }
      toast(`言葉の組「${name}」を消しました`, "good");
    } catch (err) {
      setError(`消せませんでした: ${String(err)}`);
    }
  }
  const presetMenu = (ev: MouseEvent<HTMLButtonElement>) => {
    const r = ev.currentTarget.getBoundingClientRect();
    const items: MenuItem[] = WORD_PRESETS.map((p) => {
      const have = wildcards.find((w) => w.name === wildcardName(p.name));
      return {
        label: `${p.name}（${parseOptions(p.text).length} 語）${have ? "・あるものに足す" : ""}`,
        onSelect: () =>
          have
            ? void begin({ kind: "word", orig: have.name, name: have.name, text: [...new Set([...have.items, ...parseOptions(p.text)])].join("\n") })
            : newWord(p.name, parseOptions(p.text).join("\n")),
      };
    });
    openMenuAt(r.left, r.bottom + 4, items, ev.currentTarget);
  };

  const isOpen = (kind: Edit["kind"], name: string) => edit?.kind === kind && edit.orig === name;

  return (
    <div className="columns groups-page" ref={fitPage}>
      <div className="col-main">
        {error && !edit && <p className="error">{error}</p>}
        <section className="card groups-card" aria-label="LoRA の組">
          <div className="groups-head">
            <div className="groups-head-text">
              <h2 className="groups-title">LoRA の組</h2>
              <p className="muted" style={{ margin: 0 }}>
                絵柄・キャラ・ポーズなど、まとめて使う LoRA。夜なべの「LoRA の組から ▾」で読み込みます。1 つの LoRA は 1 つの組にだけ入れられます。
              </p>
            </div>
            <div className="row-actions">
              <button type="button" className="btn" onClick={genreMenu} aria-haspopup="menu">
                ジャンルから ▾
              </button>
              <button type="button" className="btn primary" onClick={() => newLora()}>
                LoRA の組を作る
              </button>
            </div>
          </div>
          {loraGroups.length === 0 ? (
            <p className="muted" style={{ margin: 0 }}>
              まだありません。「LoRA の組を作る」で名前を付け、LoRA を足して保存します。
            </p>
          ) : (
            <ul className="wc-list">
              {loraGroups.map((g, gi) => {
                const missing = lorasRead ? g.loras.filter((l) => !byKey.has(loraKey(l))).length : 0;
                // この決まりの前に、ほかの組にも入れたもの
                const dup = g.loras.filter((l) => (groupCount.get(loraKey(l)) ?? 0) > 1).length;
                return (
                  <li key={g.name} className={`groups-row${loraDrag.dragging === gi ? " dragging" : ""}`} style={loraDrag.rowStyle(gi)}>
                    <Grip name={g.name} {...loraDrag.handle(gi, loraGroups.length)} />
                    <button
                      type="button"
                      className="wc-item"
                      aria-pressed={isOpen("lora", g.name)}
                      onClick={() => openLora(g)}
                      onContextMenu={(e) =>
                        openMenu(e, [
                          { label: "編集", onSelect: () => openLora(g) },
                          // 「複製して作る」はなくした（1 つの LoRA は 1 つの組にだけ入れるので、複製はどれも足せない。2026-11-20）
                          "separator",
                          { label: "上へ", onSelect: () => moveLoraGroup(gi, gi - 1), disabled: gi === 0 },
                          { label: "下へ", onSelect: () => moveLoraGroup(gi, gi + 1), disabled: gi === loraGroups.length - 1 },
                          "separator",
                          { label: "消す…", onSelect: () => void removeLora(g.name), danger: true },
                        ])
                      }
                    >
                      <span className="wc-name groups-name">{g.name}</span>
                      <span className="wc-count">{g.loras.length}</span>
                      <span className="wc-preview">
                        {missing > 0 && <span className="groups-missing">{missing} 個は ComfyUI にない・</span>}
                        {dup > 0 && (
                          <span className="groups-dup" title="1 つの LoRA は 1 つの組にだけ入れる決まりの前に、ほかの組にも入れたもの。組を開くと、どれか分かります">
                            {dup} 個はほかの組にも入っている・
                          </span>
                        )}
                        {g.loras.slice(0, 6).map(shortModelName).join("・")}
                      </span>
                    </button>
                  </li>
                );
              })}
            </ul>
          )}
        </section>

        <section className="card groups-card" aria-label="言葉の組">
          <div className="groups-head">
            <div className="groups-head-text">
              <h2 className="groups-title">言葉の組（ワイルドカード）</h2>
              <p className="muted" style={{ margin: 0 }}>
                表情・ポーズ・場所など、1 枚ごとに候補から 1 つ選ぶ言葉。本文に __名前__ と書くとそこに入り、夜なべでは「言葉の組から ▾」で読み込めます。
              </p>
            </div>
            <div className="row-actions">
              <button type="button" className="btn" onClick={presetMenu} aria-haspopup="menu">
                よく使う組から ▾
              </button>
              <button type="button" className="btn primary" onClick={() => newWord()}>
                言葉の組を作る
              </button>
            </div>
          </div>
          {wildcards.length === 0 ? (
            <p className="muted" style={{ margin: 0 }}>
              まだありません。「言葉の組を作る」か「よく使う組から ▾」で作ります。
            </p>
          ) : (
            <ul className="wc-list">
              {wildcards.map((w, wi) => (
                <li key={w.name} className={`groups-row${wordDrag.dragging === wi ? " dragging" : ""}`} style={wordDrag.rowStyle(wi)}>
                  <Grip name={w.name} {...wordDrag.handle(wi, wildcards.length)} />
                  <button
                    type="button"
                    className="wc-item"
                    aria-pressed={isOpen("word", w.name)}
                    onClick={() => openWord(w)}
                    onContextMenu={(e) =>
                      openMenu(e, [
                        { label: "編集", onSelect: () => openWord(w) },
                        { label: `__${w.name}__ をコピー`, onSelect: () => void navigator.clipboard.writeText(`__${w.name}__`).then(() => toast("コピーしました", "good")) },
                        "separator",
                        { label: "上へ", onSelect: () => moveWord(wi, wi - 1), disabled: wi === 0 },
                        { label: "下へ", onSelect: () => moveWord(wi, wi + 1), disabled: wi === wildcards.length - 1 },
                        "separator",
                        { label: "消す…", onSelect: () => void removeWord(w.name), danger: true },
                      ])
                    }
                  >
                    <span className="wc-name groups-name">{w.name}</span>
                    <span className="wc-count">{w.items.length}</span>
                    <span className="wc-preview">{w.items.slice(0, 6).join("・")}</span>
                  </button>
                </li>
              ))}
            </ul>
          )}
        </section>
      </div>

      <div className="col-side">
        {edit ? (
          edit.kind === "lora" ? (
            <section className="card wc-edit groups-edit" aria-label={edit.orig ? `LoRA の組「${edit.orig}」を直す` : "LoRA の組を作る"}>
              <div className="groups-edit-top">
                <h2 style={{ margin: 0 }}>{edit.orig ? `LoRA の組「${edit.orig}」` : "LoRA の組を作る"}</h2>
                <EditActions dirty={dirty} canSave={dirty || !edit.orig} onSave={() => void saveLora(edit)} onClose={() => void begin(null)} onRemove={edit.orig ? () => void removeLora(edit.orig!) : undefined} />
              </div>
              {error && <p className="error">{error}</p>}
              <div className="field">
                <label htmlFor="grp-lora-name">名前</label>
                <input id="grp-lora-name" className="input" value={edit.name} placeholder="例: 絵柄" onChange={(e) => setEdit({ ...edit, name: e.target.value })} />
              </div>
              <div className="field groups-lora-field">
                <span className="field-label">LoRA（{edit.loras.length} 個。夜なべでは 1 枚ごとにこの中から 1 つ選ぶ）</span>
                {/* 足す欄は一覧の上に置く（足しても欄とボタンが動かないように。2026-11-19） */}
                <ModelPicker
                  id="grp-lora-add"
                  value=""
                  ariaLabel="組に LoRA を足す"
                  placeholder={edit.loras.length > 0 ? "さらに足す…" : "LoRA を足す…（Civitai の名前やジャンルでも探せます）"}
                  // ほかの組に入っている LoRA は、灰色で「『キャラ』に入っています」と出して選べなくする
                  options={options
                    .filter((o) => !edit.loras.some((l) => loraKey(l) === loraKey(o.value)))
                    .map((o) => {
                      const by = owners.get(loraKey(o.value));
                      return by ? { ...o, blocked: `「${by}」に入っています` } : o;
                    })}
                  keepOpen
                  onPick={(v) => {
                    if (!owners.has(loraKey(v))) setEdit({ ...edit, loras: [...edit.loras, v] });
                  }}
                  onPickMany={(vs) =>
                    setEdit({ ...edit, loras: [...edit.loras, ...vs.filter((v) => !owners.has(loraKey(v)) && !edit.loras.some((l) => loraKey(l) === loraKey(v)))] })
                  }
                />
                {!lorasRead && <span className="muted rot-note">手持ちの LoRA を読めませんでした。ComfyUI の場所は設定で決めます。</span>}
                {edit.loras.length > 0 && (
                  <ul className="rot-list">
                    {edit.loras.map((name, i) => {
                      const o = byKey.get(loraKey(name));
                      const gone = lorasRead && !o;
                      // ほかの組にも入っているもの。保存したときから入っていれば、この決まりの前に入れたもの（どちらかの組から外してもらう）。
                      // そうでなければ、新しく足してかぶったもの（外さないと保存できない）
                      const other = owners.get(loraKey(name));
                      const clash = !!other && !origKeys.has(loraKey(name));
                      return (
                        <li
                          key={name}
                          className="rot-row"
                          onContextMenu={(e) =>
                            openMenu(e, [
                              { label: "上へ", onSelect: () => setEdit({ ...edit, loras: move(edit.loras, i, i - 1) }), disabled: i === 0 },
                              { label: "下へ", onSelect: () => setEdit({ ...edit, loras: move(edit.loras, i, i + 1) }), disabled: i === edit.loras.length - 1 },
                              "separator",
                              { label: "外す", onSelect: () => setEdit({ ...edit, loras: edit.loras.filter((_, k) => k !== i) }), danger: true },
                            ])
                          }
                        >
                          <span className="rot-no" aria-hidden="true">
                            {i + 1}
                          </span>
                          <span className="rot-name" title={name}>
                            {shortModelName(name)}
                          </span>
                          {other &&
                            (clash ? (
                              <span className="groups-missing" title="ほかの組に入っているので、この組には入れられません（1 つの LoRA は 1 つの組にだけ）。外してから保存してください">
                                「{other}」に入っている
                              </span>
                            ) : (
                              <span className="groups-dup" title="1 つの LoRA は 1 つの組にだけ入れる決まりの前に、ほかの組にも入れたもの。どちらかの組から外してください">
                                「{other}」にも入っている
                              </span>
                            ))}
                          {gone ? (
                            <span className="groups-missing" title="ComfyUI の models/loras にありません（素材の画面で OFF にした・消したなど）。夜なべに読み込むときは飛ばします">
                              ComfyUI にない
                            </span>
                          ) : (
                            o?.note && <span className="groups-note">{o.note}</span>
                          )}
                          <button type="button" className="icon-btn small" aria-label={`${shortModelName(name)} を外す`} title="外す" onClick={() => setEdit({ ...edit, loras: edit.loras.filter((_, k) => k !== i) })}>
                            ×
                          </button>
                        </li>
                      );
                    })}
                  </ul>
                )}
              </div>
            </section>
          ) : (
            <section className="card wc-edit groups-edit" aria-label={edit.orig ? `言葉の組「${edit.orig}」を直す` : "言葉の組を作る"}>
              <div className="groups-edit-top">
                <h2 style={{ margin: 0 }}>{edit.orig ? `言葉の組「${edit.orig}」` : "言葉の組を作る"}</h2>
                <EditActions dirty={dirty} canSave={dirty || !edit.orig} onSave={() => void saveWord(edit)} onClose={() => void begin(null)} onRemove={edit.orig ? () => void removeWord(edit.orig!) : undefined} />
              </div>
              {error && <p className="error">{error}</p>}
              <div className="field">
                <label htmlFor="grp-word-name">名前</label>
                <input id="grp-word-name" className="input" value={edit.name} placeholder="例: 表情" onChange={(e) => setEdit({ ...edit, name: e.target.value })} />
                {edit.name.trim() && wildcardName(edit.name) !== edit.name.trim() && <span className="muted rot-note">空白とカンマは _ にして __{wildcardName(edit.name)}__ で保存します</span>}
              </div>
              <div className="field groups-word-field">
                <label htmlFor="grp-word-items">候補（1 行に 1 つ。{lines(edit.text).length} 語）</label>
                <textarea id="grp-word-items" className="textarea" rows={12} value={edit.text} placeholder={"smile\nserious\nsurprised"} onChange={(e) => setEdit({ ...edit, text: e.target.value })} />
                <div className="row-actions">
                  <button
                    type="button"
                    className="btn small"
                    title="カンマ区切りで貼った候補を、1 行に 1 つに分ける"
                    disabled={!/[,、]/.test(edit.text)}
                    onClick={() => setEdit({ ...edit, text: parseOptions(edit.text).join("\n") })}
                  >
                    カンマで分ける
                  </button>
                </div>
              </div>
            </section>
          )
        ) : (
          <section className="card groups-hint">
            <p className="muted" style={{ margin: 0 }}>
              左の組を押すと、ここで直せます。作った組は、焼成の画面の「夜なべ」で読み込んで、1 枚ごとに組の中から 1 つずつ選んで焼きます（絵柄 5 個・キャラ 10 個なら 5 × 10 通り）。
            </p>
          </section>
        )}
      </div>
    </div>
  );
}

interface DragState {
  i: number;
  to: number;
  dy: number;
  /** 1 行ぶんの高さ（行の間を含む） */
  h: number;
}

/**
 * 一覧の行を、左のつまみをつまんで上下に動かして並べ替える（2026-11-20）。
 * つまんだ行はポインターについて動き、ほかの行は入る場所を空けるようにずれる。離すと onMove(元の位置, 新しい位置)。
 * つまみにフォーカスして ↑ ↓ キーでも 1 つずつ動かせる
 */
function useRowDrag(onMove: (i: number, to: number) => void) {
  const [drag, setDrag] = useState<DragState | null>(null);
  const live = useRef<{ startY: number; mids: number[]; state: DragState } | null>(null);
  const end = (commit: boolean) => {
    const cur = live.current;
    live.current = null;
    setDrag(null);
    if (commit && cur && cur.state.to !== cur.state.i) onMove(cur.state.i, cur.state.to);
  };
  const handle = (i: number, n: number) => ({
    disabled: n < 2,
    onPointerDown: (e: ReactPointerEvent<HTMLElement>) => {
      if (e.button !== 0 || n < 2) return;
      const li = e.currentTarget.closest("li");
      const rows = li?.parentElement ? ([...li.parentElement.children] as HTMLElement[]) : [];
      if (!li || rows.length < 2) return;
      const boxes = rows.map((r) => r.getBoundingClientRect());
      const h = boxes[1].top - boxes[0].top;
      const state = { i, to: i, dy: 0, h };
      live.current = { startY: e.clientY, mids: boxes.map((r) => r.top + r.height / 2), state };
      e.currentTarget.setPointerCapture(e.pointerId);
      e.preventDefault();
      setDrag(state);
    },
    onPointerMove: (e: ReactPointerEvent<HTMLElement>) => {
      const cur = live.current;
      if (!cur) return;
      const dy = e.clientY - cur.startY;
      const mid = cur.mids[cur.state.i] + dy;
      // つまんだ行の真ん中が、ほかの行の真ん中を越えたら、そこへ入れる
      let to = cur.state.i;
      while (to < cur.mids.length - 1 && mid > cur.mids[to + 1]) to++;
      while (to > 0 && mid < cur.mids[to - 1]) to--;
      cur.state = { ...cur.state, dy, to };
      setDrag(cur.state);
    },
    onPointerUp: () => end(true),
    onPointerCancel: () => end(false),
    onKeyDown: (e: ReactKeyboardEvent<HTMLElement>) => {
      if (e.key === "ArrowUp" && i > 0) onMove(i, i - 1);
      else if (e.key === "ArrowDown" && i < n - 1) onMove(i, i + 1);
      else if (e.key === "Escape" && live.current) end(false);
      else return;
      e.preventDefault();
    },
  });
  /** 行のずらし方（つまんだ行はポインターについて動き、間の行は 1 行ぶんずれる） */
  const rowStyle = (i: number): CSSProperties | undefined => {
    if (!drag) return undefined;
    if (i === drag.i) return { transform: `translateY(${drag.dy}px)` };
    if (drag.i < i && i <= drag.to) return { transform: `translateY(${-drag.h}px)` };
    if (drag.to <= i && i < drag.i) return { transform: `translateY(${drag.h}px)` };
    return undefined;
  };
  return { handle, rowStyle, dragging: drag?.i ?? null };
}

/** 行の左のつまみ（6 つの点） */
function Grip({ name, disabled, ...events }: { name: string; disabled: boolean } & Omit<ReturnType<ReturnType<typeof useRowDrag>["handle"]>, "disabled">) {
  return (
    <span
      role="button"
      tabIndex={disabled ? -1 : 0}
      aria-disabled={disabled}
      className="groups-grip"
      aria-label={`「${name}」を並べ替える（つまんで上下に動かす。↑ ↓ キーでも）`}
      title="つまんで上下に動かすと並べ替えます（↑ ↓ キーでも）"
      {...events}
    >
      <svg width="10" height="16" viewBox="0 0 10 16" aria-hidden="true">
        {[2, 8, 14].flatMap((y) => [<circle key={`a${y}`} cx="2.5" cy={y} r="1.6" />, <circle key={`b${y}`} cx="7.5" cy={y} r="1.6" />])}
      </svg>
    </span>
  );
}

/** 編集カードの上の操作（保存・閉じる・消す） */
function EditActions({ dirty, canSave, onSave, onClose, onRemove }: { dirty: boolean; canSave: boolean; onSave: () => void; onClose: () => void; onRemove?: () => void }) {
  return (
    <div className="row-actions groups-edit-actions">
      <button type="button" className="btn primary" onClick={onSave} disabled={!canSave}>
        保存
      </button>
      <button type="button" className="btn" onClick={onClose}>
        {dirty ? "やめる" : "閉じる"}
      </button>
      {onRemove && (
        <button type="button" className="btn danger-text" onClick={onRemove}>
          消す
        </button>
      )}
    </div>
  );
}

/** 並びの i 番目を to へ動かす */
function move<T>(list: T[], i: number, to: number): T[] {
  if (to < 0 || to >= list.length) return list;
  const next = [...list];
  const [x] = next.splice(i, 1);
  next.splice(to, 0, x);
  return next;
}
