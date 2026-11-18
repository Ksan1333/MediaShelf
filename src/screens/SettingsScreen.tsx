// 設定画面: 接続先（ComfyUI・LLM）、表示、焼成の既定値、品質ゲート、窯の温度のしきい値。
// MediaShelf の設定と同じく、すべての節を 1 ページに上から並べ、左に節の目次を置く（2026-11-18。前はタブ）。
import { PageHeader } from "../components/PageHeader";
import { useEffect, useLayoutEffect, useRef, useState, type CSSProperties, type ReactNode } from "react";
import { BackupPanel } from "../components/BackupPanel";
import { DoctorPanel } from "../components/DoctorPanel";
import { Icon, type IconName } from "../components/icons";
import { PathField } from "../components/PathField";
import { WorkDirPanel } from "../components/WorkDirPanel";
import { DiskPanel } from "../components/DiskPanel";
import { CivitaiSyncFields } from "../components/CivitaiSyncFields";
import { ComfyProcessPanel } from "../components/ComfyProcessPanel";
import { ComfySetup, type ComfyInstalled } from "../components/ComfySetup";
import { ask } from "../components/Overlay";
import { OllamaSetup, ollamaInstalled } from "../components/OllamaSetup";
import { api, applyTheme, thermalDefaults, type CrackStatus, type WorkflowInfo, type LlmProvider, type Settings, type Theme, type ThermalConfig } from "../lib/api";

/**
 * 設定の節。1 ページに上から並べ、左の目次（窓が狭いと上の札の並び）で選ぶとその節へスクロールする。
 * スクロールすると、目次の印がいま見ている節に動く。節ごとに地と枠に色を付けて見分ける
 * （色はサイドバーのタイルと同じく、炎・釉薬・土から選び、白いアイコンとの差を 3:1 以上にしてある）
 */
export type SettingsTab = "doctor" | "connect" | "judge" | "workflow" | "storage" | "heat" | "display";

const SECTIONS: { id: SettingsTab; label: string; icon: IconName; color: string }[] = [
  { id: "doctor", label: "動作の確認", icon: "check", color: "#3E8F82" },
  { id: "connect", label: "接続", icon: "plug", color: "#4A7DBF" },
  { id: "judge", label: "焼成と判定", icon: "fire", color: "#D9622B" },
  { id: "workflow", label: "ワークフローと後処理", icon: "flow", color: "#B87D17" },
  { id: "storage", label: "保存先とデータ", icon: "folder", color: "#9A6440" },
  { id: "heat", label: "窯の温度", icon: "thermo", color: "#C8402F" },
  { id: "display", label: "表示", icon: "display", color: "#6F665C" },
];

/** 節の囲み（地と枠に節の色。見出しは節の色の文字と、色付きのタイル） */
function Section({ id, children }: { id: SettingsTab; children: ReactNode }) {
  const sec = SECTIONS.find((x) => x.id === id) ?? SECTIONS[0];
  return (
    <section id={`settings-${id}`} className="settings-section" style={{ "--sec": sec.color } as CSSProperties} aria-labelledby={`settings-h-${id}`}>
      <h2 className="settings-section-label" id={`settings-h-${id}`}>
        <span className="settings-glyph" aria-hidden="true">
          <Icon name={sec.icon} size={17} />
        </span>
        {sec.label}
      </h2>
      {children}
    </section>
  );
}

interface Props {
  settings: Settings;
  onSaved: (s: Settings) => void;
  /** 開いたときに見せる節（前に見ていた節か、ほかの画面から指定した節） */
  tab: SettingsTab;
  /** ほかの画面から節を指定して開いた回（変わったら、その節へ送る） */
  jump: number;
  /** いま見ている節が変わった（覚えておく） */
  onTab: (t: SettingsTab) => void;
}

const THEMES: { value: Theme; label: string }[] = [
  { value: "dark", label: "ダーク" },
  { value: "light", label: "ライト" },
  { value: "system", label: "OSに合わせる" },
];

function NumberField(props: { id: string; label: string; value: number; step?: number; min?: number; max?: number; onChange: (v: number) => void }) {
  return (
    <div className="field">
      <label htmlFor={props.id}>{props.label}</label>
      <input
        id={props.id}
        className="input"
        type="number"
        value={props.value}
        step={props.step ?? 1}
        min={props.min}
        max={props.max}
        onChange={(e) => props.onChange(Number(e.target.value))}
      />
    </div>
  );
}

export function SettingsScreen({ settings, onSaved, tab, jump, onTab }: Props) {
  const [draft, setDraft] = useState<Settings>(settings);
  // 手で変えたか。変えていなければ、外で更新された設定（読み込みの完了、窯出しでの書き出し設定の保存など）に追従する
  const [dirty, setDirty] = useState(false);
  useEffect(() => {
    if (!dirty) setDraft(settings);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [settings]);
  const [models, setModels] = useState<string[]>([]);
  const [taggerModels, setTaggerModels] = useState<string[] | null>(null);
  const [taggerError, setTaggerError] = useState<string | null>(null);
  const [hasToken, setHasToken] = useState<boolean | null>(null);
  const [tokenInput, setTokenInput] = useState("");
  const [tokenMessage, setTokenMessage] = useState<string | null>(null);
  const [exported, setExported] = useState<string | null>(null);
  const [crack, setCrack] = useState<CrackStatus | null>(null);
  const [trainResult, setTrainResult] = useState<string | null>(null);
  const [upscaleModels, setUpscaleModels] = useState<string[] | null>(null);
  const [defaultExportDir, setDefaultExportDir] = useState("");
  const [workflows, setWorkflows] = useState<WorkflowInfo[]>([]);
  const [wfName, setWfName] = useState("");
  const [wfJson, setWfJson] = useState("");
  const [wfMessage, setWfMessage] = useState<string | null>(null);

  useEffect(() => {
    api.listWorkflows().then(setWorkflows).catch(() => {});
  }, []);

  async function importWorkflow() {
    setWfMessage(null);
    try {
      const info = await api.importWorkflow(wfName, wfJson);
      setWfMessage(`「${info.name}」を読み込みました${info.notes.length ? `。${info.notes.join("。")}` : ""}`);
      setWfName("");
      setWfJson("");
      setWorkflows(await api.listWorkflows());
    } catch (e) {
      setWfMessage(String(e));
    }
  }

  async function onWorkflowFile(file: File | undefined) {
    if (!file) return;
    setWfJson(await file.text());
    if (!wfName.trim()) setWfName(file.name.replace(/\.json$/i, ""));
  }

  useEffect(() => {
    api.exportDir().then(setDefaultExportDir).catch(() => {});
  }, []);

  useEffect(() => {
    api
      .upscaleModels(settings.comfy_url)
      .then(setUpscaleModels)
      .catch(() => setUpscaleModels(null));
  }, [settings.comfy_url]);

  useEffect(() => {
    api.crackModelStatus().then(setCrack).catch(() => setCrack(null));
  }, []);

  async function train() {
    try {
      const r = await api.trainCrackModel();
      setTrainResult(
        `学習しました（${r.samples}件: 焼き上がり ${r.fired}・ひび割れ ${r.cracked}）。検証用 ${r.holdoutSize}件での正解率 ${Math.round(r.holdoutAccuracy * 100)}%。` +
          (r.topRiskyTags.length ? ` 破綻と結びつきの強いタグ: ${r.topRiskyTags.slice(0, 5).join(", ")}` : ""),
      );
      setCrack(await api.crackModelStatus());
    } catch (e) {
      setTrainResult(String(e));
    }
  }

  useEffect(() => {
    api.civitaiHasToken().then(setHasToken).catch(() => setHasToken(null));
    api.hfHasToken().then(setHfHasToken).catch(() => setHfHasToken(null));
  }, []);

  const [hfHasToken, setHfHasToken] = useState<boolean | null>(null);
  const [hfTokenInput, setHfTokenInput] = useState("");
  const [hfTokenMessage, setHfTokenMessage] = useState<string | null>(null);
  async function saveHfToken() {
    try {
      await api.hfSetToken(hfTokenInput);
      setHfTokenInput("");
      setHfHasToken(true);
      setHfTokenMessage("保存しました");
    } catch (e) {
      setHfTokenMessage(String(e));
    }
  }
  async function clearHfToken() {
    try {
      await api.hfClearToken();
      setHfHasToken(false);
      setHfTokenMessage("削除しました");
    } catch (e) {
      setHfTokenMessage(String(e));
    }
  }

  async function saveToken() {
    try {
      await api.civitaiSetToken(tokenInput);
      setTokenInput("");
      setHasToken(true);
      setTokenMessage("保存しました");
    } catch (e) {
      setTokenMessage(String(e));
    }
  }

  async function clearToken() {
    try {
      await api.civitaiClearToken();
      setHasToken(false);
      setTokenMessage("削除しました");
    } catch (e) {
      setTokenMessage(String(e));
    }
  }

  async function exportTraining() {
    try {
      setExported(`書き出しました: ${await api.exportTrainingData()}`);
    } catch (e) {
      setExported(String(e));
    }
  }
  const [modelError, setModelError] = useState<string | null>(null);
  // Ollama が入っていなければ、入れるボタンを出す
  const [hasOllama, setHasOllama] = useState(true);
  useEffect(() => {
    void ollamaInstalled().then(setHasOllama);
  }, []);
  // 入れた ComfyUI を設定に入れる（GPU がなければ CPU で動かす引数を足す）
  function applyComfy(r: ComfyInstalled) {
    setDraft((d) => {
      const args = d.launch.args.split(/\s+/).includes("--cpu") || !r.cpu ? d.launch.args : `${d.launch.args} --cpu`.trim();
      return { ...d, comfy_dir: r.dir, launch: { ...d.launch, args } };
    });
    setDirty(true);
    setMessage({ ok: true, text: r.version ? `ComfyUI ${r.version} を入れました。「ComfyUI を起動する」で起動できます` : "Kiln が入れた ComfyUI を使います" });
  }
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);

  const set = <K extends keyof Settings>(key: K, value: Settings[K]) => {
    setDraft((d) => ({ ...d, [key]: value }));
    setDirty(true);
    setMessage(null);
  };
  const setLlm = (patch: Partial<Settings["llm"]>) => set("llm", { ...draft.llm, ...patch });
  const setGate = (patch: Partial<Settings["gate"]>) => set("gate", { ...draft.gate, ...patch });
  const thermal: ThermalConfig = draft.thermal ?? thermalDefaults(null);
  const setThermal = (patch: Partial<ThermalConfig>) => set("thermal", { ...thermal, ...patch });

  const setTagger = (patch: Partial<Settings["tagger"]>) => set("tagger", { ...draft.tagger, ...patch });

  async function loadTaggerModels() {
    setTaggerError(null);
    try {
      setTaggerModels(await api.taggerModels(draft.comfy_url));
    } catch (e) {
      setTaggerModels(null);
      setTaggerError(String(e));
    }
  }

  async function loadModels() {
    setModelError(null);
    try {
      const list = await api.llmModels(draft.llm);
      setModels(list);
      if (list.length > 0 && !list.includes(draft.llm.model)) setLlm({ model: list[0] });
    } catch (e) {
      setModels([]);
      setModelError(String(e));
    }
  }

  // テーマは押したらすぐ反映し、その場で保存する（自動保存を待たない）。
  // ほかの欄の保存していない変更は巻き込まないよう、保存済みの設定にテーマだけを足して保存する
  async function changeTheme(theme: Theme) {
    applyTheme(theme);
    setDraft((d) => ({ ...d, theme }));
    const next = { ...settings, theme };
    try {
      await api.saveSettings(next);
      onSaved(next);
    } catch (e) {
      setMessage({ ok: false, text: `テーマを保存できませんでした: ${String(e)}` });
    }
  }

  // 変えたら自動で保存する（保存ボタンはない）。打っている途中で何度も保存しないよう、手が止まってから保存する
  const draftRef = useRef(draft);
  draftRef.current = draft;
  const pendingRef = useRef(false);
  async function save(snapshot: Settings) {
    pendingRef.current = false;
    try {
      await api.saveSettings(snapshot);
      onSaved(snapshot);
      // 保存している間にさらに変えていたら、まだ保存済みにしない（次の自動保存に任せる）
      if (draftRef.current === snapshot) setDirty(false);
      setMessage({ ok: true, text: "保存しました" });
    } catch (e) {
      setMessage({ ok: false, text: `保存できませんでした: ${String(e)}` });
    }
  }
  useEffect(() => {
    if (!dirty) return;
    pendingRef.current = true;
    const timer = setTimeout(() => save(draft), 700);
    return () => clearTimeout(timer);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [draft, dirty]);
  // 待っている間に設定画面を離れても、変えた内容は保存する
  useEffect(
    () => () => {
      if (pendingRef.current) save(draftRef.current);
    },
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [],
  );

  // ---- 目次（MediaShelf の設定と同じ）: 選ぶとその節へ送り、スクロールすると目次の印がいま見ている節に動く ----
  const pageRef = useRef<HTMLDivElement>(null);
  const [current, setCurrent] = useState<SettingsTab>(tab);
  // 目次で選んだ節へ送っている間は、その節を選んだままにする（ホイール・キー・つまみ・指で動かしたらやめる）
  const settle = useRef<SettingsTab | null>(null);
  /** スクロールする枠（.main）と、目次が横にあるか（広い窓）・上に貼り付く札か（狭い窓）、節の頭を合わせる高さ */
  function frame() {
    const page = pageRef.current;
    const main = page?.closest<HTMLElement>(".main") ?? null;
    const toc = page?.querySelector<HTMLElement>(".settings-toc") ?? null;
    const body = page?.querySelector<HTMLElement>(".settings-body") ?? null;
    if (!main || !toc || !body) return null;
    const side = toc.getBoundingClientRect().right <= body.getBoundingClientRect().left;
    // 狭い窓の目次は、窓の上から 8px に貼り付く（.settings-toc の top: -20px と .main の上の余白 28px）
    const offset = side ? 16 : 8 + toc.offsetHeight + 12;
    return { main, offset, top: main.getBoundingClientRect().top };
  }
  function go(id: SettingsTab, smooth: boolean) {
    const f = frame();
    const el = document.getElementById(`settings-${id}`);
    if (!f || !el) return;
    settle.current = id;
    setCurrent(id);
    const behavior: ScrollBehavior = smooth && !matchMedia("(prefers-reduced-motion: reduce)").matches ? "smooth" : "auto";
    const y = id === SECTIONS[0].id ? 0 : f.main.scrollTop + el.getBoundingClientRect().top - f.top - f.offset;
    f.main.scrollTo({ top: Math.max(0, y), behavior });
  }
  // 開いたとき・ほかの画面から節を指定して開いたとき（窯の温度の画面の「しきい値を変える」など）は、その節へ
  useLayoutEffect(() => {
    go(tab, false);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [jump]);
  useEffect(() => {
    const f = frame();
    if (!f) return;
    const main = f.main;
    const spy = () => {
      if (settle.current) return;
      const g = frame();
      if (!g) return;
      let cur: SettingsTab = SECTIONS[0].id;
      if (main.scrollTop > 0 && main.scrollTop + main.clientHeight >= main.scrollHeight - 2) cur = SECTIONS[SECTIONS.length - 1].id;
      else
        for (const sec of SECTIONS) {
          const el = document.getElementById(`settings-${sec.id}`);
          if (el && el.getBoundingClientRect().top - g.top <= g.offset + 48) cur = sec.id;
        }
      setCurrent(cur);
    };
    const stop = () => {
      settle.current = null;
    };
    // 節へ送ったあとで、上の節の中身が読み込まれて高さが変わったら（ディスクの使用量・バックアップの一覧など）、
    // 窓の幅が変わって目次の置き方が変わったら、選んだ節へ合わせ直す（自分で動かしたあとは合わせない）
    const ro = new ResizeObserver(() => {
      if (settle.current) go(settle.current, false);
    });
    const body = pageRef.current?.querySelector(".settings-body");
    if (body) ro.observe(body);
    main.addEventListener("scroll", spy, { passive: true });
    main.addEventListener("wheel", stop, { passive: true });
    main.addEventListener("touchstart", stop, { passive: true });
    main.addEventListener("pointerdown", stop);
    document.addEventListener("keydown", stop);
    return () => {
      ro.disconnect();
      main.removeEventListener("scroll", spy);
      main.removeEventListener("wheel", stop);
      main.removeEventListener("touchstart", stop);
      main.removeEventListener("pointerdown", stop);
      document.removeEventListener("keydown", stop);
    };
  }, []);
  // いま見ている節を覚えておく（ほかの画面へ行って戻ったときも、同じ節を開く）
  useEffect(() => {
    if (current !== tab) onTab(current);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [current]);

  return (
    <>
      <PageHeader
        title="設定"
        note="変えるとすぐ保存されます"
        actions={
          <span role="status" style={{ color: message && !message.ok ? "var(--bad)" : "var(--sub)", fontSize: 14 }}>
            {message && !message.ok ? message.text : dirty ? "保存しています…" : message?.text}
          </span>
        }
      />

      <div className="settings-page" ref={pageRef}>
        <nav className="settings-toc" aria-label="設定の節">
          {SECTIONS.map((sec) => (
            <button
              key={sec.id}
              type="button"
              className="toc-item"
              aria-current={current === sec.id ? "true" : undefined}
              style={{ "--sec": sec.color } as CSSProperties}
              onClick={() => go(sec.id, true)}
            >
              <span className="toc-glyph" aria-hidden="true">
                <Icon name={sec.icon} size={15} />
              </span>
              <span className="toc-label">{sec.label}</span>
            </button>
          ))}
        </nav>

        <div className="settings-body">
          <Section id="doctor">
            <section className="card">
              <DoctorPanel />
            </section>
          </Section>

          <Section id="connect">
            <section className="card">
              <h3>ComfyUI</h3>
              <div className="field">
                <label htmlFor="comfy">接続先</label>
                <input id="comfy" className="input" value={draft.comfy_url} onChange={(e) => set("comfy_url", e.target.value)} />
              </div>
              <p className="muted" style={{ margin: 0 }}>
                127.0.0.1 のままにしてください。ComfyUI には認証がないため、LAN に公開しない前提です。
              </p>
              <PathField
                id="comfy-dir"
                label="インストール先（models フォルダを含むフォルダ）"
                placeholder="例: D:\AI\ComfyUI"
                value={draft.comfy_dir}
                onChange={(v) => set("comfy_dir", v)}
              />
              {!draft.comfy_dir.trim() && <ComfySetup onDone={applyComfy} />}
              <label style={{ display: "flex", gap: 10, alignItems: "center", fontSize: 14 }}>
                <input type="checkbox" checked={draft.models_by_base} onChange={(e) => set("models_by_base", e.target.checked)} style={{ width: 20, height: 20 }} />
                ダウンロードした素材をベースモデル別のフォルダに分ける（例: loras/Illustrious）
              </label>
              <PathField
                id="archive-dir-settings"
                label="モデルの退避先（OFF にしたモデルを置くフォルダ。HDD など）"
                placeholder="例: E:\Kiln\models"
                value={draft.model_archive_dir}
                onChange={(v) => set("model_archive_dir", v)}
              />
              <span className="muted">
                素材の画面で OFF にしたモデルを、ここへ移して ComfyUI から見えなくします（SSD を空けるため）。ComfyUI の models の外のフォルダにしてください。素材の画面の「退避先」でも決められます。
              </span>
            </section>

            <section className="card">
              <h3>ComfyUI の起動</h3>
              <p className="muted" style={{ margin: 0 }}>
                空のままなら、インストール先から ComfyUI を探して起動します（ポータブル版は同梱の Python で main.py を直接起動し、ブラウザは開きません）。ComfyUI Desktop（アプリ版）は、起動するものにアプリの場所を入れてください。変えた内容はすぐ保存されるので、そのまま起動できます。
              </p>
              <PathField
                id="launch-cmd"
                label="起動するもの（空なら自動）"
                kind="file"
                filters={[{ name: "起動できるもの", extensions: ["exe", "bat", "cmd", "ps1"] }]}
                placeholder="例: D:\AI\ComfyUI_windows_portable\python_embeded\python.exe"
                value={draft.launch.command}
                onChange={(v) => set("launch", { ...draft.launch, command: v })}
              />
              <PathField
                id="launch-dir"
                label="起動するときのフォルダ（空なら自動）"
                value={draft.launch.workdir}
                onChange={(v) => set("launch", { ...draft.launch, workdir: v })}
              />
              <div className="field">
                <label htmlFor="launch-args">追加の引数</label>
                <input id="launch-args" className="input" placeholder="例: --lowvram" value={draft.launch.args} onChange={(e) => set("launch", { ...draft.launch, args: e.target.value })} />
              </div>
              <label style={{ display: "flex", gap: 10, alignItems: "center", fontSize: 14 }}>
                <input type="checkbox" checked={draft.launch.auto_start} onChange={(e) => set("launch", { ...draft.launch, auto_start: e.target.checked })} style={{ width: 20, height: 20 }} />
                Kiln の起動時に ComfyUI も起動する（すでに動いていれば何もしない）
              </label>
              <label style={{ display: "flex", gap: 10, alignItems: "center", fontSize: 14 }}>
                <input type="checkbox" checked={draft.launch.stop_on_exit} onChange={(e) => set("launch", { ...draft.launch, stop_on_exit: e.target.checked })} style={{ width: 20, height: 20 }} />
                Kiln を閉じるとき、Kiln から起動した ComfyUI を止める
              </label>
              <ComfyProcessPanel />
            </section>

            <section className="card">
              <h3>Civitai</h3>
              <div className="field">
                <label htmlFor="civitai-base">接続先</label>
                <select id="civitai-base" className="select" value={draft.civitai_base} onChange={(e) => set("civitai_base", e.target.value)}>
                  <option value="https://civitai.red">civitai.red（成人向けを含むすべて）</option>
                  <option value="https://civitai.com">civitai.com（全年齢のものだけ）</option>
                  {!["https://civitai.red", "https://civitai.com"].includes(draft.civitai_base) && <option value={draft.civitai_base}>{draft.civitai_base}</option>}
                </select>
                <span className="muted">サイトの画面で開く Civitai と、モデル・画像の情報を読むところ。どちらも同じアカウント・API キーで使えます。</span>
              </div>
              <div className="field">
                <label htmlFor="token">API キー（ダウンロード・アカウントの「保存したもの」の読み込み・Civitai への反映に必要）</label>
                <div style={{ display: "flex", gap: 8 }}>
                  <input
                    id="token"
                    className="input"
                    type="password"
                    autoComplete="off"
                    style={{ flex: 1 }}
                    placeholder={hasToken ? "保存済み（変更する場合のみ入力）" : "Civitai のアカウント設定で発行したトークン"}
                    value={tokenInput}
                    onChange={(e) => setTokenInput(e.target.value)}
                  />
                  <button type="button" className="btn" onClick={saveToken} disabled={!tokenInput.trim()}>
                    保存
                  </button>
                  {hasToken && (
                    <button type="button" className="btn" onClick={clearToken}>
                      削除
                    </button>
                  )}
                </div>
                <span className="muted">
                  {hasToken === null ? "" : hasToken ? "保存済み。" : "未登録。"}
                  キーは Windows の資格情報マネージャーに保存し、設定ファイルには書きません。「保存したもの」を読むには、キーの権限に Collections の Read（読み取り）が要ります（Full なら含まれます）。
                  {tokenMessage && ` ${tokenMessage}`}
                </span>
              </div>
              <CivitaiSyncFields value={draft.civitai_sync} onChange={(v) => set("civitai_sync", v)} hasToken={hasToken} />
              <label style={{ display: "flex", gap: 10, alignItems: "flex-start", fontSize: 14 }}>
                <input type="checkbox" checked={draft.allow_pickle} onChange={(e) => set("allow_pickle", e.target.checked)} style={{ width: 20, height: 20 }} />
                .safetensors 以外（.ckpt / .pt）のダウンロードも許可する（任意のコードを実行される恐れがあるため非推奨）
              </label>
              <span className="muted">この設定は Hugging Face からのダウンロードにも効きます。</span>
            </section>

            <section className="card">
              <h3>Hugging Face</h3>
              <div className="field">
                <label htmlFor="hf-token">トークン（利用条件への同意が要るモデルと、非公開のモデルに必要）</label>
                <div style={{ display: "flex", gap: 8 }}>
                  <input
                    id="hf-token"
                    className="input"
                    type="password"
                    autoComplete="off"
                    style={{ flex: 1, minWidth: 0 }}
                    placeholder={hfHasToken ? "保存済み（変更する場合のみ入力）" : "huggingface.co の Settings → Access Tokens で発行（Read で十分）"}
                    value={hfTokenInput}
                    onChange={(e) => setHfTokenInput(e.target.value)}
                  />
                  <button type="button" className="btn" onClick={saveHfToken} disabled={!hfTokenInput.trim()}>
                    保存
                  </button>
                  {hfHasToken && (
                    <button type="button" className="btn" onClick={clearHfToken}>
                      削除
                    </button>
                  )}
                </div>
                <span className="muted">
                  {hfHasToken === null ? "" : hfHasToken ? "保存済み。" : "未登録（公開のモデルはなくてもダウンロードできます）。"}
                  トークンは Windows の資格情報マネージャーに保存し、設定ファイルには書きません。
                  {hfTokenMessage && ` ${hfTokenMessage}`}
                </span>
              </div>
            </section>

            <section className="card">
              <h3>ローカル LLM</h3>
              <div className="grid-2">
                <div className="field">
                  <label htmlFor="provider">種類</label>
                  <select id="provider" className="select" value={draft.llm.provider} onChange={(e) => setLlm({ provider: e.target.value as LlmProvider })}>
                    <option value="ollama">Ollama</option>
                    <option value="open_ai_compatible">LM Studio など（OpenAI 互換）</option>
                  </select>
                </div>
                <div className="field">
                  <label htmlFor="llm-url">接続先</label>
                  <input id="llm-url" className="input" value={draft.llm.base_url} onChange={(e) => setLlm({ base_url: e.target.value })} />
                </div>
              </div>
              <div className="field">
                <label htmlFor="llm-model">モデル</label>
                <div style={{ display: "flex", gap: 8 }}>
                  {models.length > 0 ? (
                    <select id="llm-model" className="select" style={{ flex: 1 }} value={draft.llm.model} onChange={(e) => setLlm({ model: e.target.value })}>
                      {models.map((m) => (
                        <option key={m} value={m}>
                          {m}
                        </option>
                      ))}
                    </select>
                  ) : (
                    <input id="llm-model" className="input" style={{ flex: 1 }} value={draft.llm.model} placeholder="例: qwen3:8b" onChange={(e) => setLlm({ model: e.target.value })} />
                  )}
                  <button type="button" className="btn" onClick={loadModels}>
                    一覧を取得
                  </button>
                </div>
                {modelError && <span style={{ color: "var(--bad)", fontSize: 13 }}>{modelError}</span>}
              </div>
              {draft.llm.provider === "ollama" && !hasOllama && (
                <OllamaSetup
                  buttonClass="btn"
                  hintClass="muted"
                  note="この PC に Ollama が入っていません。公式の配布元からインストーラーを取って、画面なしで入れます。入れ終わると Ollama が起動するので、モデルを入れてから「一覧を取得」を押してください。"
                  onDone={() => {
                    setHasOllama(true);
                    void loadModels();
                  }}
                />
              )}
              <label style={{ display: "flex", gap: 10, alignItems: "flex-start", fontSize: 14 }}>
                <input type="checkbox" checked={draft.llm.unload_after} onChange={(e) => setLlm({ unload_after: e.target.checked })} style={{ width: 20, height: 20 }} />
                応答後すぐにモデルを VRAM から降ろす（画像生成に VRAM を譲る。Ollama のみ）
              </label>
              <div className="field">
                <label htmlFor="vision-model">画像レビューに使うモデル（画像を読めるもの。空なら使わない）</label>
                <input
                  id="vision-model"
                  className="input"
                  list="llm-model-list"
                  placeholder="例: qwen2.5vl:7b、gemma3:12b"
                  value={draft.vision_model}
                  onChange={(e) => set("vision_model", e.target.value)}
                />
                <datalist id="llm-model-list">
                  {models.map((m) => (
                    <option key={m} value={m} />
                  ))}
                </datalist>
              </div>
              <span className="muted">窯出しの「LLM に見てもらう」で使います。接続先は上と同じです。</span>
            </section>
          </Section>

          <Section id="judge">
            <section className="card">
              <h3>焼成の既定値と品質ゲート</h3>
              <div className="grid-2">
                <NumberField id="target" label="焼き上がりの枚数" value={draft.default_target} min={1} onChange={(v) => set("default_target", v)} />
                <NumberField id="factor" label="試行の上限（目標の何倍か）" value={draft.attempts_factor} min={1} onChange={(v) => set("attempts_factor", v)} />
                <NumberField
                  id="match"
                  label="タグ一致率の基準（%）"
                  value={Math.round(draft.gate.min_match_rate * 100)}
                  min={0}
                  max={100}
                  onChange={(v) => setGate({ min_match_rate: v / 100 })}
                />
                <NumberField id="broken" label="破綻スコアの上限（0〜1）" value={draft.gate.max_broken_score} step={0.05} min={0} max={1} onChange={(v) => setGate({ max_broken_score: v })} />
              </div>
              <p className="muted" style={{ margin: 0 }}>
                焼成画面の「標準」はこの値を使い、「厳しめ」「ゆるめ」はここから一定量ずらします。破綻スコアは、破綻判定が入ってから効きます。
              </p>
              <div style={{ display: "flex", gap: 10, alignItems: "center", flexWrap: "wrap" }}>
                <button type="button" className="btn" onClick={exportTraining}>
                  判定の記録を書き出す（CSV）
                </button>
                <span className="muted">窯出しで直した判定は、破綻判定を学習させるデータになります。</span>
              </div>
              {exported && <span className="muted" style={{ overflowWrap: "anywhere" }}>{exported}</span>}
            </section>

            <section className="card">
              <h3>タグ判定（素焼きの判定）</h3>
              <label style={{ display: "flex", gap: 10, alignItems: "center", fontSize: 14 }}>
                <input type="checkbox" checked={draft.tagger.enabled} onChange={(e) => setTagger({ enabled: e.target.checked })} style={{ width: 20, height: 20 }} />
                焼くたびにタグを推定し、指示との一致率を判定する
              </label>
              <div className="field">
                <label htmlFor="tagger-model">タガーのモデル</label>
                <div style={{ display: "flex", gap: 8 }}>
                  {taggerModels && taggerModels.length > 0 ? (
                    <select id="tagger-model" className="select" style={{ flex: 1 }} value={draft.tagger.model} onChange={(e) => setTagger({ model: e.target.value })}>
                      <option value="">自動で選ぶ（v3 系を優先）</option>
                      {taggerModels.map((m) => (
                        <option key={m} value={m}>
                          {m}
                        </option>
                      ))}
                    </select>
                  ) : (
                    <input id="tagger-model" className="input" style={{ flex: 1 }} value={draft.tagger.model} placeholder="空なら自動で選ぶ" onChange={(e) => setTagger({ model: e.target.value })} />
                  )}
                  <button type="button" className="btn" onClick={loadTaggerModels}>
                    一覧を取得
                  </button>
                </div>
                {taggerModels && taggerModels.length === 0 && (
                  <span style={{ color: "var(--warn)", fontSize: 13 }}>
                    ComfyUI に WD14 Tagger ノード（ComfyUI-WD14-Tagger）が入っていません。ComfyUI Manager から追加してください。
                  </span>
                )}
                {taggerError && <span style={{ color: "var(--bad)", fontSize: 13 }}>{taggerError}</span>}
              </div>
              <div className="grid-2">
                <NumberField id="tag-th" label="タグとみなす確信度（0〜1）" value={draft.tagger.threshold} step={0.05} min={0} max={1} onChange={(v) => setTagger({ threshold: v })} />
                <NumberField
                  id="tag-ch"
                  label="キャラクター名の確信度（0〜1）"
                  value={draft.tagger.character_threshold}
                  step={0.05}
                  min={0}
                  max={1}
                  onChange={(v) => setTagger({ character_threshold: v })}
                />
              </div>
              <p className="muted" style={{ margin: 0 }}>
                タガーは画風・光・構図の語（cinematic lighting など）をほとんど推定しないため、そうした語が多い本文では一致率が低めに出ます。棄却が多すぎるときは基準を下げてください。
              </p>
            </section>

            <section className="card">
              <h3>ひび割れ（破綻）の判定</h3>
              <div className="field">
                <label htmlFor="defects">これらのタグが推定されたら、ひび割れにする（カンマ区切り）</label>
                <textarea
                  id="defects"
                  className="textarea"
                  rows={3}
                  value={draft.defect_tags.join(", ")}
                  onChange={(e) => set("defect_tags", e.target.value.split(",").map((t) => t.trim()).filter(Boolean))}
                />
              </div>
              <label style={{ display: "flex", gap: 10, alignItems: "center", fontSize: 14 }}>
                <input type="checkbox" checked={draft.use_crack_model} onChange={(e) => set("use_crack_model", e.target.checked)} style={{ width: 20, height: 20 }} />
                学習した破綻スコアを判定に使う
              </label>
              <p className="muted" style={{ margin: 0 }}>
                破綻スコアは、窯出しで付けた最終判定（焼き上がり / ひび割れ）と推定タグから学習します。
                {crack &&
                  ` 今使えるデータ: 焼き上がり ${crack.availableFired}件・ひび割れ ${crack.availableCracked}件（それぞれ ${crack.minPerClass}件以上で学習できます）。` +
                    (crack.trainedOn > 0 ? ` 学習済み: ${crack.trainedOn}件、正解率 ${Math.round(crack.holdoutAccuracy * 100)}%（検証 ${crack.holdoutSize}件）。` : " まだ学習していません。")}
              </p>
              <div>
                <button type="button" className="btn" onClick={train}>
                  破綻スコアを学習する
                </button>
              </div>
              {trainResult && <span className="muted">{trainResult}</span>}
              <p className="muted" style={{ margin: 0 }}>
                タグを見て判定するため、指の本数のような細かな破綻は見逃すことがあります。棄却された画像は窯出しで確認し、誤りは直してください。直すほど精度が上がります。
              </p>
            </section>

            <section className="card">
              <h3>ネガティブのプリセット</h3>
              <p className="muted" style={{ margin: 0 }}>
                焼成画面で選ぶと、ベースモデルの既定のネガティブに足します。本文に入っているタグは、矛盾しないよう自動で外します。
              </p>
              {draft.negative_presets.map((p, i) => (
                <div key={i} style={{ display: "grid", gap: 6, borderTop: i ? "1px solid var(--line)" : undefined, paddingTop: i ? 10 : 0 }}>
                  <div style={{ display: "flex", gap: 8 }}>
                    <label htmlFor={`np-name-${i}`} className="visually-hidden">
                      プリセットの名前
                    </label>
                    <input
                      id={`np-name-${i}`}
                      className="input"
                      value={p.name}
                      onChange={(e) => set("negative_presets", draft.negative_presets.map((x, j) => (j === i ? { ...x, name: e.target.value } : x)))}
                    />
                    <button type="button" className="btn" onClick={() => set("negative_presets", draft.negative_presets.filter((_, j) => j !== i))}>
                      消す
                    </button>
                  </div>
                  <label htmlFor={`np-tags-${i}`} className="visually-hidden">
                    タグ
                  </label>
                  <textarea
                    id={`np-tags-${i}`}
                    className="textarea"
                    rows={2}
                    value={p.tags}
                    onChange={(e) => set("negative_presets", draft.negative_presets.map((x, j) => (j === i ? { ...x, tags: e.target.value } : x)))}
                  />
                </div>
              ))}
              <div>
                <button type="button" className="btn" onClick={() => set("negative_presets", [...draft.negative_presets, { name: "新しいプリセット", tags: "" }])}>
                  プリセットを足す
                </button>
              </div>
            </section>
          </Section>

          <Section id="workflow">
            <section className="card">
              <h3>ワークフロー</h3>
              <p className="muted" style={{ margin: 0 }}>
                ComfyUI で組んだワークフローを、メニューの「Export (API)」で JSON に保存して読み込みます。本文・シード・ステップ数などは、Kiln
                が見つけたノード（KSampler・CLIPTextEncode・EmptyLatentImage・CheckpointLoaderSimple・SaveImage）に差し込みます。
              </p>
              <div className="field">
                <label htmlFor="wf-file">JSON ファイル</label>
                <input id="wf-file" type="file" accept=".json,application/json" onChange={(e) => onWorkflowFile(e.target.files?.[0])} />
              </div>
              <div className="field">
                <label htmlFor="wf-name">名前</label>
                <input id="wf-name" className="input" placeholder="例: 高解像度補助つき" value={wfName} onChange={(e) => setWfName(e.target.value)} />
              </div>
              <div>
                <button type="button" className="btn primary" onClick={importWorkflow} disabled={!wfName.trim() || !wfJson.trim()}>
                  読み込む
                </button>
              </div>
              {wfMessage && <span className="muted">{wfMessage}</span>}
              {workflows.length > 0 && (
                <ul style={{ margin: 0, paddingLeft: 0, listStyle: "none", display: "grid", gap: 8 }}>
                  {workflows.map((w) => (
                    <li key={w.id} style={{ display: "flex", justifyContent: "space-between", gap: 8, alignItems: "flex-start" }}>
                      <div style={{ display: "grid", gap: 2 }}>
                        <strong style={{ fontSize: 14 }}>{w.name}</strong>
                        {w.error && <span className="error" style={{ margin: 0 }}>{w.error}</span>}
                        {w.notes.map((n) => (
                          <span key={n} className="muted" style={{ fontSize: 13 }}>
                            {n}
                          </span>
                        ))}
                      </div>
                      <button
                        type="button"
                        className="btn"
                        onClick={async () => {
                          const ok = await ask({
                            title: `ワークフロー「${w.name}」を消しますか？`,
                            message: "焼成の画面で選んでいたときは、標準（txt2img）に戻ります。元に戻せません。",
                            ok: "消す",
                            danger: true,
                          });
                          if (!ok) return;
                          api
                            .deleteWorkflow(w.id)
                            .then(() => api.listWorkflows().then(setWorkflows))
                            .catch((e) => setWfMessage(String(e)));
                        }}
                      >
                        消す
                      </button>
                    </li>
                  ))}
                </ul>
              )}
            </section>

            <section className="card">
              <h3>後処理（アップスケール・書き出し）</h3>
              <div className="field">
                <label htmlFor="up-model">アップスケールモデル</label>
                {upscaleModels && upscaleModels.length > 0 ? (
                  <select id="up-model" className="select" value={draft.upscale_model} onChange={(e) => set("upscale_model", e.target.value)}>
                    <option value="">一覧の先頭を使う</option>
                    {upscaleModels.map((m) => (
                      <option key={m} value={m}>
                        {m}
                      </option>
                    ))}
                  </select>
                ) : (
                  <input id="up-model" className="input" placeholder="例: 4x-UltraSharp.pth" value={draft.upscale_model} onChange={(e) => set("upscale_model", e.target.value)} />
                )}
              </div>
              {upscaleModels !== null && upscaleModels.length === 0 && (
                <p className="muted" style={{ margin: 0 }}>
                  ComfyUI の models/upscale_models にモデルがありません。サイトの画面の Hugging Face・Civitai で、アップスケーラー（4x-UltraSharp など）を探して入れられます（種類は「Upscaler」）。
                </p>
              )}
              <NumberField id="up-factor" label="倍率（元の大きさ基準。1〜8）" value={draft.upscale_factor} step={0.5} min={1} max={8} onChange={(v) => set("upscale_factor", v)} />
              <span className="muted">4 倍のモデルで 2 倍にしたいときは、拡大したあとに縮めてそろえます。生成情報は元の画像のものを引き継ぎます。</span>
              <PathField
                id="ex-dir"
                label="書き出し先のフォルダ（空なら作業フォルダの exports）"
                placeholder={defaultExportDir}
                value={draft.export_dir}
                onChange={(v) => set("export_dir", v)}
              />
              <span className="muted">形式や大きさは、窯出しの「まとめて書き出す」で選びます。</span>
            </section>
          </Section>

          <Section id="storage">
            <section className="card">
              <h3>作業フォルダ</h3>
              <WorkDirPanel />
            </section>

            <section className="card">
              <h3>バックアップと復元</h3>
              <PathField
                id="backup-dir"
                label="置き場のフォルダ（空なら KsanHub のバックアップの保存先の kiln\app-backups）"
                placeholder="例: D:\Backup\Kiln"
                value={draft.backup_dir}
                onChange={(v) => set("backup_dir", v)}
              />
              <BackupPanel
                onRestored={() =>
                  api
                    .getSettings()
                    .then((s) => {
                      setDraft(s);
                      onSaved(s);
                      applyTheme(s.theme);
                    })
                    .catch(() => {})
                }
              />
            </section>

            <section className="card">
              <h3>ディスク</h3>
              <DiskPanel />
            </section>
          </Section>

          <Section id="heat">
            <section className="card">
              <h3>止める温度（°C）</h3>
              <label style={{ display: "flex", gap: 10, alignItems: "center", fontSize: 14 }}>
                <input type="checkbox" checked={draft.thermal === null} onChange={(e) => set("thermal", e.target.checked ? null : thermalDefaults(null))} style={{ width: 20, height: 20 }} />
                GPU の減速温度から自動で決める（おすすめ）
              </label>
              {draft.thermal && (
                <div className="grid-2">
                  <NumberField id="warn" label="警告（通知のみ）" value={thermal.warn_c} onChange={(v) => setThermal({ warn_c: v })} />
                  <NumberField id="pause" label="一時停止" value={thermal.pause_c} onChange={(v) => setThermal({ pause_c: v })} />
                  <NumberField id="resume" label="再開（この温度以下）" value={thermal.resume_c} onChange={(v) => setThermal({ resume_c: v })} />
                  <NumberField id="cool" label="再開までの冷却時間（秒）" value={thermal.cooldown_secs} min={0} onChange={(v) => setThermal({ cooldown_secs: v })} />
                  <NumberField id="kill" label="緊急停止（実行中も中断）" value={thermal.emergency_c} onChange={(v) => setThermal({ emergency_c: v })} />
                </div>
              )}
              <p className="muted" style={{ margin: 0 }}>
                再開 ＜ 警告 ≦ 一時停止 ＜ 緊急停止 の順にしてください。停止と再開に差があるほど、止まったり動いたりを繰り返しにくくなります。
              </p>
              <h4 style={{ margin: "8px 0 0", fontSize: 14 }}>温度を読めないときの休憩</h4>
              <p className="muted" style={{ margin: 0 }}>
                NVIDIA 以外の GPU などで温度を読めないときは、温度の代わりに時間で区切って休みます。休む時間を 0 にすると休みません。
              </p>
              <div className="grid-2">
                <NumberField id="blind-work" label="焼き続ける時間（分）" value={draft.blind_work_minutes} min={1} onChange={(v) => set("blind_work_minutes", Math.max(1, Math.round(v)))} />
                <NumberField id="blind-rest" label="休む時間（分）" value={draft.blind_rest_minutes} min={0} onChange={(v) => set("blind_rest_minutes", Math.max(0, Math.round(v)))} />
              </div>
              <h4 style={{ margin: "8px 0 0", fontSize: 14 }}>GPU のメモリ</h4>
              <p className="muted" style={{ margin: 0 }}>
                ComfyUI が使えるメモリ（GPU の空き＋ComfyUI が持っている分）がこの量に届かない間は、1 枚ずつ焼く前に待ちます。待つときは、GPU を多く使っているアプリの名前を出します。ほかのアプリ（Basho のローカル AI など）と GPU を分け合うための設定です。0 なら確かめません。SDXL なら 6〜8GB が目安です。
              </p>
              <div className="grid-2">
                <NumberField id="min-vram" label="焼き始めるのに要る量（GB）" value={draft.min_vram_gb} step={0.5} min={0} max={96} onChange={(v) => set("min_vram_gb", Math.min(96, Math.max(0, v)))} />
              </div>
            </section>
          </Section>

          <Section id="display">
            <section className="card">
              <span className="muted">テーマ</span>
              <div role="group" aria-label="テーマ" className="segmented">
                {THEMES.map((t) => (
                  <button key={t.value} type="button" aria-pressed={draft.theme === t.value} onClick={() => changeTheme(t.value)}>
                    {t.label}
                  </button>
                ))}
              </div>
            </section>
          </Section>
        </div>
      </div>
    </>
  );
}
