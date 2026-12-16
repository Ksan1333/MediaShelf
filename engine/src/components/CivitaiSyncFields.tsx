// 設定の「Kiln で保存・ダウンロードしたとき、Civitai でも」: 作例の画像に 👍 を付ける・入れるコレクション、
// ダウンロードしたモデルを入れるコレクション。いまの API キーでできるかも見せる。
import { useEffect, useState } from "react";
import { api, type CivitaiCollection, type CivitaiSync, type CollectionRef, type SyncTargets } from "../lib/api";

interface Props {
  value: CivitaiSync;
  onChange: (v: CivitaiSync) => void;
  /** API キーが登録されているか（null は確かめている途中） */
  hasToken: boolean | null;
}

const NONE = "";
const NEW = "__new__";

const READ_LABEL: Record<string, string> = { Private: "非公開", Public: "公開", Unlisted: "限定公開" };

function optionLabel(c: CivitaiCollection): string {
  const notes = [READ_LABEL[c.read] ?? "", c.mode === "Bookmark" ? "サイトの「保存」の入れ物" : ""].filter(Boolean);
  return notes.length ? `${c.name}（${notes.join("・")}）` : c.name;
}

export function CivitaiSyncFields({ value, onChange, hasToken }: Props) {
  const [targets, setTargets] = useState<SyncTargets | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function load() {
    setLoading(true);
    setError(null);
    try {
      setTargets(await api.civitaiSyncTargets());
    } catch (e) {
      setTargets(null);
      setError(String(e));
    } finally {
      setLoading(false);
    }
  }
  useEffect(() => {
    if (hasToken) void load();
    else setTargets(null);
  }, [hasToken]);

  const added = (c: CivitaiCollection) => setTargets((t) => (t ? { ...t, collections: [...t.collections, c] } : t));
  const usesCollect = !!value.image_collection || !!value.model_collection;
  // 選んだことに、いまのキーの権限が足りないもの
  const lacking = [
    usesCollect && targets?.canCollect === false ? "コレクションに入れる（Collections の Write）" : "",
    value.like_images && targets?.canLike === false ? "👍 を付ける（Social の Write と、Profile & Settings の Read）" : "",
  ].filter(Boolean);
  const can = (v: boolean | null | undefined) => (v === true ? "できる" : v === false ? "できない" : "分からない");

  return (
    <div className="field" style={{ gap: 12 }}>
      <h4 style={{ margin: "8px 0 0", fontSize: 14 }}>Kiln で保存・ダウンロードしたとき、Civitai でも</h4>
      <label style={{ display: "flex", gap: 10, alignItems: "center", fontSize: 14 }}>
        <input
          type="checkbox"
          checked={value.like_images}
          disabled={!hasToken}
          onChange={(e) => onChange({ ...value, like_images: e.target.checked })}
          style={{ width: 20, height: 20 }}
        />
        作例に保存した画像に 👍（いいね）を付ける（もう付いていればそのまま）
      </label>
      <CollectionPicker
        id="sync-image-collection"
        label="作例に保存した画像を入れるコレクション"
        kind="Image"
        defaultName="Kiln の作例"
        value={value.image_collection}
        targets={targets}
        disabled={!hasToken}
        onChange={(c) => onChange({ ...value, image_collection: c })}
        onCreated={added}
      />
      <CollectionPicker
        id="sync-model-collection"
        label="ダウンロードしたモデルを入れるコレクション（モデルには 👍 を付けられません）"
        kind="Model"
        defaultName="Kiln のモデル"
        value={value.model_collection}
        targets={targets}
        disabled={!hasToken}
        onChange={(c) => onChange({ ...value, model_collection: c })}
        onCreated={added}
      />
      <div style={{ display: "flex", gap: 8, alignItems: "center", flexWrap: "wrap" }}>
        <button type="button" className="btn" onClick={() => void load()} disabled={!hasToken || loading}>
          {loading ? "読み込んでいます…" : "コレクションの一覧を読み直す"}
        </button>
        {targets && (
          <span className="muted">
            いまの API キーでは、コレクションに入れることが{can(targets.canCollect)}・👍 を付けることが{can(targets.canLike)}
          </span>
        )}
      </div>
      {hasToken === false && <span className="muted">上の欄で API キーを登録すると選べます。</span>}
      {error && <span className="bad-text" style={{ fontSize: 13 }}>{error}</span>}
      {lacking.length > 0 && (
        <p className="warn-text">
          いまの API キーには、{lacking.join("・")}権限がありません。Civitai のアカウント設定（API Keys）で、Creator か Full Access のキー（または、その権限に印を付けたキー）を作り直し、上の欄で登録し直してください。それまでは、Kiln にだけ保存します。
        </p>
      )}
      <span className="muted">
        Civitai に反映できなくても、Kiln の保存・ダウンロードはそのままで、理由を知らせます。Civitai の「保存したもの」から取り込んだもの（もう Civitai にあるもの）には何もしません。👍 は Civitai
        に回数の制限があるため、1 枚ずつ 2 秒あけて付けます。
      </span>
    </div>
  );
}

function CollectionPicker(props: {
  id: string;
  label: string;
  kind: "Image" | "Model";
  defaultName: string;
  value: CollectionRef | null;
  targets: SyncTargets | null;
  disabled: boolean;
  onChange: (c: CollectionRef | null) => void;
  onCreated: (c: CivitaiCollection) => void;
}) {
  const { id, label, kind, value, targets, disabled, onChange } = props;
  const [creating, setCreating] = useState(false);
  const [name, setName] = useState(props.defaultName);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  // 種類の決まっていないコレクションには、何でも入れられる
  const choices = (targets?.collections ?? []).filter((c) => c.kind === kind || c.kind === "");
  const known = !!value && choices.some((c) => c.id === value.id);

  function pick(v: string) {
    setMessage(null);
    if (v === NEW) {
      setCreating(true);
      return;
    }
    setCreating(false);
    if (v === NONE) return onChange(null);
    const c = choices.find((c) => String(c.id) === v);
    if (c) onChange({ id: c.id, name: c.name });
  }

  async function create() {
    setBusy(true);
    setMessage(null);
    try {
      const c = await api.civitaiCreateCollection(name, kind);
      props.onCreated(c);
      onChange({ id: c.id, name: c.name });
      setCreating(false);
      setMessage(`「${c.name}」を作りました（非公開）`);
    } catch (e) {
      setMessage(String(e));
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="field">
      <label htmlFor={id}>{label}</label>
      <select id={id} className="select" value={creating ? NEW : value ? String(value.id) : NONE} disabled={disabled} onChange={(e) => pick(e.target.value)}>
        <option value={NONE}>入れない</option>
        {value && !known && <option value={String(value.id)}>{targets ? `${value.name}（いまの一覧にありません）` : value.name}</option>}
        {choices.map((c) => (
          <option key={c.id} value={String(c.id)}>
            {optionLabel(c)}
          </option>
        ))}
        {targets && <option value={NEW}>＋ 新しく作る（非公開）…</option>}
      </select>
      {creating && (
        <div style={{ display: "flex", gap: 8 }}>
          <input
            className="input"
            style={{ flex: 1, minWidth: 0 }}
            maxLength={30}
            aria-label="新しいコレクションの名前"
            value={name}
            onChange={(e) => setName(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === "Enter" && name.trim() && !busy) void create();
            }}
          />
          <button type="button" className="btn primary" onClick={() => void create()} disabled={busy || !name.trim()}>
            {busy ? "作っています…" : "作る"}
          </button>
          <button type="button" className="btn" onClick={() => setCreating(false)} disabled={busy}>
            やめる
          </button>
        </div>
      )}
      {message && <span className="muted">{message}</span>}
    </div>
  );
}
