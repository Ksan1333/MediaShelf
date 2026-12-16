// 窯の温度画面: GPU の現在値、直近の温度の推移、停止のしきい値。
// しきい値は焼成で実際に使う値を出す（設定画面で決めた値。決めていなければ GPU の減速温度から決めた値）。変えるのは設定画面の「窯の温度」。
import { PageHeader } from "../components/PageHeader";
import { useEffect, useRef, useState } from "react";
import { api, inTauri, onEvent, thermalDefaults, type GpuReading, type HeatUpdate, type ThermalConfig } from "../lib/api";

const HISTORY = 90; // 2秒おきで約3分

const STATE_TEXT: Record<HeatUpdate["state"]["state"], string> = {
  normal: "平常",
  warning: "注意（通知のみ）",
  paused: "一時停止中（冷却待ち）",
  emergency: "緊急停止中",
};

/** 焼成側（kiln-core の ThermalConfig::validate）と同じく、順番がおかしい値は使わない */
const valid = (t: ThermalConfig) => t.resume_c < t.warn_c && t.warn_c <= t.pause_c && t.pause_c < t.emergency_c;

export function HeatScreen({ thermal, onOpenSettings }: { thermal: ThermalConfig | null; onOpenSettings: () => void }) {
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

  // グラフは表示の幅どおりに描く（縮めて描くと目盛りの文字が小さくなるため）
  const chartRef = useRef<HTMLDivElement>(null);
  const [chartW, setChartW] = useState(760);
  useEffect(() => {
    const el = chartRef.current;
    if (!el) return;
    const ro = new ResizeObserver(([entry]) => setChartW(Math.max(320, Math.round(entry.contentRect.width))));
    ro.observe(el);
    return () => ro.disconnect();
  }, [available]);

  const custom = thermal !== null && valid(thermal);
  const t = custom ? thermal : thermalDefaults(reading?.slowdownC ?? null);
  const gb = (b: number) => (b / 1024 ** 3).toFixed(1);

  // 温度グラフ（40〜100°C を縦軸に取る）
  const right = chartW - 8;
  const y = (c: number) => 200 - ((Math.min(100, Math.max(40, c)) - 40) / 60) * 180;
  const x = (i: number) => 40 + (i / (HISTORY - 1)) * (right - 40);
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
              <div ref={chartRef}>
                <svg width={chartW} height={230} viewBox={`0 0 ${chartW} 230`} role="img" aria-label="直近3分の GPU 温度の推移" style={{ display: "block" }}>
                  {[40, 60, 80, 100].map((c) => (
                    <g key={c}>
                      <line x1="40" x2={right} y1={y(c)} y2={y(c)} stroke="var(--line)" strokeOpacity={c === 40 ? 1 : 0.5} />
                      <text x="32" y={y(c) + 5} textAnchor="end" fontSize="13" fill="var(--sub)">
                        {c}
                      </text>
                    </g>
                  ))}
                  <line x1="40" x2={right} y1={y(t.pause_c)} y2={y(t.pause_c)} stroke="var(--bad)" strokeDasharray="5 4" />
                  <text x={right} y={y(t.pause_c) - 6} textAnchor="end" fontSize="13" fill="var(--bad)">
                    停止 {t.pause_c}
                  </text>
                  <line x1="40" x2={right} y1={y(t.resume_c)} y2={y(t.resume_c)} stroke="var(--good)" strokeDasharray="5 4" />
                  <text x={right} y={y(t.resume_c) + 17} textAnchor="end" fontSize="13" fill="var(--good)">
                    再開 {t.resume_c}
                  </text>
                  {history.length > 1 && <polyline points={points} fill="none" stroke="var(--text)" strokeWidth="2.5" strokeLinejoin="round" />}
                </svg>
              </div>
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
                {custom ? "設定画面で決めた値です。" : reading?.slowdownC != null ? "GPU の減速温度から自動で決めた値です。" : "既定値です。"}
              </p>
              <div>
                <button type="button" className="btn" onClick={onOpenSettings}>
                  しきい値を変える
                </button>
              </div>
            </section>
          </div>
        </>
      )}
    </>
  );
}
