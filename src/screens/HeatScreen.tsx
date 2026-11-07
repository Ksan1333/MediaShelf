// 窯の温度画面: GPU の現在値、直近の温度の推移、停止のしきい値。
// しきい値の変更と保存は設定画面（次の段階）で行う。今は GPU の減速温度から決めた既定値を表示する。
import { PageHeader } from "../components/PageHeader";
import { useEffect, useState } from "react";
import { api, inTauri, onEvent, thermalDefaults, type GpuReading, type HeatUpdate } from "../lib/api";

const HISTORY = 90; // 2秒おきで約3分

const STATE_TEXT: Record<HeatUpdate["state"]["state"], string> = {
  normal: "平常",
  warning: "注意（通知のみ）",
  paused: "一時停止中（冷却待ち）",
  emergency: "緊急停止中",
};

export function HeatScreen() {
  const [reading, setReading] = useState<GpuReading | null>(null);
  const [available, setAvailable] = useState(true);
  const [history, setHistory] = useState<number[]>([]);
  const [guardState, setGuardState] = useState<HeatUpdate["state"]["state"] | null>(null);

  useEffect(() => {
    if (!inTauri()) {
      setAvailable(false);
      return;
    }
    const push = (r: GpuReading) => {
      setReading(r);
      setHistory((h) => [...h, r.tempC].slice(-HISTORY));
    };
    const poll = () =>
      api
        .gpuStatus()
        .then((r) => {
          setAvailable(r !== null);
          if (r) push(r);
        })
        .catch(() => setAvailable(false));
    poll();
    const timer = setInterval(poll, 2000);
    const off = onEvent<HeatUpdate>("heat-update", (u) => setGuardState(u.state.state));
    return () => {
      clearInterval(timer);
      off();
    };
  }, []);

  const t = thermalDefaults(reading?.slowdownC ?? null);
  const gb = (b: number) => (b / 1024 ** 3).toFixed(1);

  // 温度グラフ（40〜100°C を縦軸に取る）
  const y = (c: number) => 200 - ((Math.min(100, Math.max(40, c)) - 40) / 60) * 180;
  const x = (i: number) => 40 + (i / (HISTORY - 1)) * 700;
  const points = history.map((c, i) => `${x(i + HISTORY - history.length)},${y(c)}`).join(" ");

  return (
    <>
      <PageHeader title="窯の温度" note="GPU の温度と負荷" />

      {!available ? (
        <section className="card">
          <h2>GPU の情報を取れません</h2>
          <p className="muted" style={{ margin: 0 }}>
            NVIDIA の GPU とドライバーが必要です。取れない場合も焼成はできますが、温度による自動停止は働きません。
          </p>
        </section>
      ) : (
        <>
          <div className="stat-grid">
            <div className="stat">
              <span className="muted">GPU 温度</span>
              <strong style={{ color: reading && reading.tempC >= t.warn_c ? "var(--warn)" : undefined }}>
                {reading ? `${reading.tempC.toFixed(0)}°C` : "—"}
              </strong>
              <span className="muted">{reading ? `一時停止まで あと ${Math.max(0, t.pause_c - reading.tempC).toFixed(0)}°C` : ""}</span>
            </div>
            <div className="stat">
              <span className="muted">VRAM</span>
              <strong>{reading ? `${gb(reading.vramUsed)} / ${gb(reading.vramTotal)} GB` : "—"}</strong>
              <span className="muted">{reading?.name}</span>
            </div>
            <div className="stat">
              <span className="muted">GPU 使用率</span>
              <strong>{reading ? `${reading.utilization}%` : "—"}</strong>
              <span className="muted">{guardState ? STATE_TEXT[guardState] : "焼成していません"}</span>
            </div>
            <div className="stat">
              <span className="muted">消費電力</span>
              <strong>{reading?.powerW != null ? `${reading.powerW.toFixed(0)} W` : "—"}</strong>
              <span className="muted">{reading?.slowdownC != null ? `GPU の減速温度 ${reading.slowdownC}°C` : ""}</span>
            </div>
          </div>

          <div className="columns">
            <section className="card col-main">
              <h2>GPU 温度（直近3分、°C）</h2>
              <svg viewBox="0 0 760 230" role="img" aria-label="直近3分の GPU 温度の推移" style={{ width: "100%", height: "auto" }}>
                {[40, 60, 80, 100].map((c) => (
                  <g key={c}>
                    <line x1="40" x2="740" y1={y(c)} y2={y(c)} stroke="var(--line)" strokeOpacity={c === 40 ? 1 : 0.5} />
                    <text x="32" y={y(c) + 4} textAnchor="end" fontSize="12" fill="var(--sub)">
                      {c}
                    </text>
                  </g>
                ))}
                <line x1="40" x2="740" y1={y(t.pause_c)} y2={y(t.pause_c)} stroke="var(--bad)" strokeDasharray="5 4" />
                <text x="740" y={y(t.pause_c) - 6} textAnchor="end" fontSize="11" fill="var(--bad)">
                  停止 {t.pause_c}
                </text>
                <line x1="40" x2="740" y1={y(t.resume_c)} y2={y(t.resume_c)} stroke="var(--good)" strokeDasharray="5 4" />
                <text x="740" y={y(t.resume_c) + 15} textAnchor="end" fontSize="11" fill="var(--good)">
                  再開 {t.resume_c}
                </text>
                {history.length > 1 && <polyline points={points} fill="none" stroke="var(--text)" strokeWidth="2.5" strokeLinejoin="round" />}
              </svg>
            </section>

            <section className="card col-side">
              <h2>停止のしきい値（°C）</h2>
              {[
                ["警告（通知のみ）", t.warn_c],
                ["一時停止", t.pause_c],
                [`再開（以下が${t.cooldown_secs / 60}分続いたら）`, t.resume_c],
                ["緊急停止（実行中も中断）", t.emergency_c],
              ].map(([label, value]) => (
                <div key={label} style={{ display: "flex", justifyContent: "space-between", gap: 12 }}>
                  <span>{label}</span>
                  <strong>{value}</strong>
                </div>
              ))}
              <p className="muted" style={{ margin: 0 }}>
                {reading?.slowdownC != null ? "GPU の減速温度から自動で決めた値です。" : "既定値です。"}変更は設定画面（次の段階）でできるようになります。
              </p>
            </section>
          </div>
        </>
      )}
    </>
  );
}
