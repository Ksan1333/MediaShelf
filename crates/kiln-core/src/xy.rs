//! 試し焼き（X/Y 比較）: 1〜2 個の設定を軸にして、値の組み合わせを総当たりで焼く。
//!
//! 軸以外の設定（シードを含む）はすべてのマスで同じにするので、違いは軸の値だけから生まれる。

use serde::{Deserialize, Serialize};
use thiserror::Error;

use crate::workflow::GenParams;

/// 1回の試し焼きで焼けるマスの上限（焼き過ぎと発熱を防ぐ）。
pub const MAX_CELLS: usize = 64;

#[derive(Debug, Error, PartialEq)]
pub enum XyError {
    #[error("{axis}: 値がありません")]
    Empty { axis: &'static str },
    #[error("{axis}: 「{value}」は数値として読めません")]
    NotNumber { axis: &'static str, value: String },
    #[error("{axis}: 「{value}」は範囲外です")]
    OutOfRange { axis: &'static str, value: String },
    #[error("プロンプト置換: 置き換える語「{0}」が本文にありません")]
    SearchNotFound(String),
    #[error("LoRA の強さ: {0} 番目の LoRA がありません")]
    NoLora(usize),
    #[error("マスが {0} 個になります。{MAX_CELLS} 個以下にしてください")]
    TooMany(usize),
    #[error("X と Y に同じ設定は選べません")]
    SameAxis,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum AxisKind {
    Seed,
    Steps,
    Cfg,
    Sampler,
    Scheduler,
    Checkpoint,
    /// プロンプトの置換。最初の値が本文中の置き換える語で、各マスでそれを値に置き換える
    PromptSr,
    /// `index` 番目（0 から）の LoRA の強さ
    LoraStrength {
        index: usize,
    },
    Width,
    Height,
}

impl AxisKind {
    pub fn label(&self) -> &'static str {
        match self {
            AxisKind::Seed => "シード",
            AxisKind::Steps => "ステップ数",
            AxisKind::Cfg => "CFG",
            AxisKind::Sampler => "サンプラー",
            AxisKind::Scheduler => "スケジューラー",
            AxisKind::Checkpoint => "モデル",
            AxisKind::PromptSr => "プロンプト置換",
            AxisKind::LoraStrength { .. } => "LoRA の強さ",
            AxisKind::Width => "幅",
            AxisKind::Height => "高さ",
        }
    }

    fn is_numeric(&self) -> bool {
        matches!(
            self,
            AxisKind::Seed
                | AxisKind::Steps
                | AxisKind::Cfg
                | AxisKind::LoraStrength { .. }
                | AxisKind::Width
                | AxisKind::Height
        )
    }

    fn same_setting(&self, other: &AxisKind) -> bool {
        std::mem::discriminant(self) == std::mem::discriminant(other)
            && match (self, other) {
                (AxisKind::LoraStrength { index: a }, AxisKind::LoraStrength { index: b }) => {
                    a == b
                }
                _ => true,
            }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Axis {
    #[serde(flatten)]
    pub kind: AxisKind,
    pub values: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct XyPlan {
    pub base: GenParams,
    pub x: Axis,
    pub y: Option<Axis>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Cell {
    pub xi: usize,
    pub yi: usize,
    pub params: GenParams,
}

fn trim_num(v: f64) -> String {
    let s = format!("{v:.4}");
    let s = s.trim_end_matches('0').trim_end_matches('.');
    if s == "-0" { "0".into() } else { s.to_string() }
}

/// 入力欄の文字列を値の一覧にする。カンマ区切りで、数値の軸では範囲も書ける。
/// - `20, 30, 40`
/// - `1-4`（1 ずつ）
/// - `5-9 (+2)` / `4-8 (+1.5)`（刻み幅を指定）
pub fn parse_values(kind: &AxisKind, text: &str) -> Result<Vec<String>, XyError> {
    let axis = kind.label();
    let mut out = Vec::new();
    // 置換の語にはカンマを含めにくいので、改行区切りも受け付ける
    let sep: &[char] = if *kind == AxisKind::PromptSr && text.contains('\n') {
        &['\n']
    } else {
        &[',', '\n']
    };
    for raw in text.split(sep) {
        let item = raw.trim();
        if item.is_empty() {
            continue;
        }
        if kind.is_numeric() {
            if let Some(range) = parse_range(item) {
                let (a, b, step) = range.map_err(|_| XyError::NotNumber {
                    axis,
                    value: item.into(),
                })?;
                if step <= 0.0 || ((b - a) / step).abs() > MAX_CELLS as f64 {
                    return Err(XyError::OutOfRange {
                        axis,
                        value: item.into(),
                    });
                }
                let dir = if b >= a { 1.0 } else { -1.0 };
                let mut v = a;
                while (dir > 0.0 && v <= b + 1e-9) || (dir < 0.0 && v >= b - 1e-9) {
                    out.push(trim_num(v));
                    v += step * dir;
                }
                continue;
            }
            item.parse::<f64>().map_err(|_| XyError::NotNumber {
                axis,
                value: item.into(),
            })?;
        }
        out.push(item.to_string());
    }
    if out.is_empty() {
        return Err(XyError::Empty { axis });
    }
    Ok(out)
}

/// `a-b` または `a-b (+s)`。範囲の書き方でなければ None。
fn parse_range(item: &str) -> Option<Result<(f64, f64, f64), ()>> {
    let (span, step) = match item.split_once('(') {
        Some((span, rest)) => {
            let step = rest
                .trim()
                .trim_end_matches(')')
                .trim()
                .trim_start_matches('+')
                .trim();
            (span.trim(), Some(step))
        }
        None => (item, None),
    };
    // 先頭の負号を範囲の区切りと取り違えないよう、2文字目以降で区切りを探す
    let dash = span
        .char_indices()
        .skip(1)
        .find(|&(_, c)| c == '-')
        .map(|(i, _)| i)?;
    let (a, b) = (span[..dash].trim(), span[dash + 1..].trim());
    let parse = || -> Result<(f64, f64, f64), ()> {
        let a: f64 = a.parse().map_err(|_| ())?;
        let b: f64 = b.parse().map_err(|_| ())?;
        let s: f64 = step
            .map(|s| s.parse().map_err(|_| ()))
            .transpose()?
            .unwrap_or(1.0);
        Ok((a, b, s))
    };
    Some(parse())
}

fn apply_value(p: &mut GenParams, axis: &Axis, i: usize) -> Result<(), XyError> {
    let label = axis.kind.label();
    let v = axis.values[i].trim();
    let num = || {
        v.parse::<f64>().map_err(|_| XyError::NotNumber {
            axis: label,
            value: v.into(),
        })
    };
    let out_of_range = || XyError::OutOfRange {
        axis: label,
        value: v.into(),
    };
    match &axis.kind {
        AxisKind::Seed => {
            let n = num()?;
            if n < 0.0 || n.fract() != 0.0 || n > (1u64 << 53) as f64 {
                return Err(out_of_range());
            }
            p.seed = n as u64;
        }
        AxisKind::Steps => {
            let n = num()?;
            if !(1.0..=200.0).contains(&n) || n.fract() != 0.0 {
                return Err(out_of_range());
            }
            p.steps = n as u32;
        }
        AxisKind::Cfg => {
            let n = num()?;
            if !(0.0..=30.0).contains(&n) {
                return Err(out_of_range());
            }
            p.cfg = n as f32;
        }
        AxisKind::Width | AxisKind::Height => {
            let n = num()?;
            if !(64.0..=4096.0).contains(&n) || n.fract() != 0.0 || (n as u32) % 8 != 0 {
                return Err(out_of_range());
            }
            if axis.kind == AxisKind::Width {
                p.width = n as u32
            } else {
                p.height = n as u32
            }
        }
        AxisKind::LoraStrength { index } => {
            let n = num()?;
            if !(-5.0..=5.0).contains(&n) {
                return Err(out_of_range());
            }
            p.loras
                .get_mut(*index)
                .ok_or(XyError::NoLora(*index + 1))?
                .strength = n as f32;
        }
        AxisKind::Sampler => p.sampler_name = v.into(),
        AxisKind::Scheduler => p.scheduler = v.into(),
        AxisKind::Checkpoint => p.checkpoint = Some(v.into()),
        AxisKind::PromptSr => {
            let search = axis.values[0].trim();
            if !p.positive.contains(search) {
                return Err(XyError::SearchNotFound(search.into()));
            }
            p.positive = p.positive.replace(search, v);
        }
    }
    Ok(())
}

impl XyPlan {
    pub fn size(&self) -> (usize, usize) {
        (
            self.x.values.len(),
            self.y.as_ref().map_or(1, |y| y.values.len()),
        )
    }

    /// すべてのマスの設定を作る。並びは Y の行ごとに X を左から。
    pub fn cells(&self) -> Result<Vec<Cell>, XyError> {
        if self.x.values.is_empty() {
            return Err(XyError::Empty {
                axis: self.x.kind.label(),
            });
        }
        if let Some(y) = &self.y {
            if y.values.is_empty() {
                return Err(XyError::Empty {
                    axis: y.kind.label(),
                });
            }
            if y.kind.same_setting(&self.x.kind) {
                return Err(XyError::SameAxis);
            }
        }
        let (nx, ny) = self.size();
        if nx * ny > MAX_CELLS {
            return Err(XyError::TooMany(nx * ny));
        }
        let mut out = Vec::with_capacity(nx * ny);
        for yi in 0..ny {
            for xi in 0..nx {
                let mut p = self.base.clone();
                // 置換は元の本文に対して行うので、Y を先に当てると X の置換語が消えることがある。X → Y の順で当てる
                apply_value(&mut p, &self.x, xi)?;
                if let Some(y) = &self.y {
                    apply_value(&mut p, y, yi)?;
                }
                out.push(Cell { xi, yi, params: p });
            }
        }
        Ok(out)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::workflow::LoraSpec;

    fn base() -> GenParams {
        GenParams {
            positive: "1girl, red dress, rain".into(),
            seed: 42,
            steps: 25,
            cfg: 6.0,
            loras: vec![LoraSpec {
                name: "style.safetensors".into(),
                strength: 0.8,
            }],
            ..Default::default()
        }
    }

    fn axis(kind: AxisKind, text: &str) -> Axis {
        Axis {
            values: parse_values(&kind, text).unwrap(),
            kind,
        }
    }

    #[test]
    fn reads_the_shape_the_screen_sends() {
        let plan: XyPlan = serde_json::from_value(serde_json::json!({
            "base": { "positive": "1girl", "negative": "", "seed": 1, "steps": 20, "cfg": 5.0, "sampler_name": "euler",
                      "scheduler": "normal", "width": 832, "height": 1216, "checkpoint": null, "filename_prefix": "kiln" },
            "x": { "kind": "lora_strength", "index": 0, "values": ["0.5"] },
            "y": null
        }))
        .unwrap();
        assert_eq!(plan.x.kind, AxisKind::LoraStrength { index: 0 });
        let kind: AxisKind = serde_json::from_value(serde_json::json!({ "kind": "cfg" })).unwrap();
        assert_eq!(kind, AxisKind::Cfg);
        // 保存したものを読み戻せる
        let back: XyPlan = serde_json::from_str(&serde_json::to_string(&plan).unwrap()).unwrap();
        assert_eq!(back, plan);
    }

    #[test]
    fn parses_lists_and_ranges() {
        assert_eq!(
            parse_values(&AxisKind::Steps, "20, 30 ,40").unwrap(),
            ["20", "30", "40"]
        );
        assert_eq!(
            parse_values(&AxisKind::Steps, "1-4").unwrap(),
            ["1", "2", "3", "4"]
        );
        assert_eq!(
            parse_values(&AxisKind::Cfg, "4-7 (+1.5)").unwrap(),
            ["4", "5.5", "7"]
        );
        assert_eq!(
            parse_values(&AxisKind::Cfg, "8-6").unwrap(),
            ["8", "7", "6"]
        );
        assert_eq!(
            parse_values(&AxisKind::LoraStrength { index: 0 }, "-1-0 (+0.5)").unwrap(),
            ["-1", "-0.5", "0"]
        );
        assert_eq!(
            parse_values(&AxisKind::Sampler, "euler, dpmpp_2m").unwrap(),
            ["euler", "dpmpp_2m"]
        );
        // 文字の軸では「-」を範囲として扱わない
        assert_eq!(
            parse_values(&AxisKind::Checkpoint, "a-b.safetensors").unwrap(),
            ["a-b.safetensors"]
        );
        // 置換は改行区切りならカンマを含められる
        assert_eq!(
            parse_values(&AxisKind::PromptSr, "red dress\nblue dress, hat").unwrap(),
            ["red dress", "blue dress, hat"]
        );
    }

    #[test]
    fn rejects_bad_values() {
        assert!(matches!(
            parse_values(&AxisKind::Steps, "20, abc"),
            Err(XyError::NotNumber { .. })
        ));
        assert!(matches!(
            parse_values(&AxisKind::Steps, " , "),
            Err(XyError::Empty { .. })
        ));
        assert!(matches!(
            parse_values(&AxisKind::Steps, "1-1000"),
            Err(XyError::OutOfRange { .. })
        ));
        assert!(matches!(
            parse_values(&AxisKind::Cfg, "1-5 (+0)"),
            Err(XyError::OutOfRange { .. })
        ));
    }

    #[test]
    fn builds_grid_row_by_row_keeping_other_settings() {
        let plan = XyPlan {
            base: base(),
            x: axis(AxisKind::Steps, "20,30"),
            y: Some(axis(AxisKind::Cfg, "4,6,8")),
        };
        let cells = plan.cells().unwrap();
        assert_eq!(plan.size(), (2, 3));
        assert_eq!(cells.len(), 6);
        assert_eq!(
            (
                cells[1].xi,
                cells[1].yi,
                cells[1].params.steps,
                cells[1].params.cfg
            ),
            (1, 0, 30, 4.0)
        );
        assert_eq!(
            (
                cells[4].xi,
                cells[4].yi,
                cells[4].params.steps,
                cells[4].params.cfg
            ),
            (0, 2, 20, 8.0)
        );
        assert!(
            cells.iter().all(|c| c.params.seed == 42),
            "軸でなければシードはそろえる"
        );
    }

    #[test]
    fn prompt_replace_lora_strength_and_checkpoint() {
        let plan = XyPlan {
            base: base(),
            x: axis(AxisKind::PromptSr, "red dress, blue dress, kimono"),
            y: Some(axis(AxisKind::LoraStrength { index: 0 }, "0.4, 1")),
        };
        let cells = plan.cells().unwrap();
        assert_eq!(cells[0].params.positive, "1girl, red dress, rain");
        assert_eq!(cells[2].params.positive, "1girl, kimono, rain");
        assert_eq!(cells[5].params.loras[0].strength, 1.0);

        let plan = XyPlan {
            base: base(),
            x: axis(AxisKind::Checkpoint, "a.safetensors, b.safetensors"),
            y: None,
        };
        assert_eq!(
            plan.cells().unwrap()[1].params.checkpoint.as_deref(),
            Some("b.safetensors")
        );
    }

    #[test]
    fn reports_plan_errors() {
        let plan = XyPlan {
            base: base(),
            x: axis(AxisKind::PromptSr, "green, blue"),
            y: None,
        };
        assert_eq!(plan.cells(), Err(XyError::SearchNotFound("green".into())));

        let plan = XyPlan {
            base: base(),
            x: axis(AxisKind::LoraStrength { index: 1 }, "0.5"),
            y: None,
        };
        assert_eq!(plan.cells(), Err(XyError::NoLora(2)));

        let plan = XyPlan {
            base: base(),
            x: axis(AxisKind::Steps, "1-9"),
            y: Some(axis(AxisKind::Steps, "1,2")),
        };
        assert_eq!(plan.cells(), Err(XyError::SameAxis));

        let plan = XyPlan {
            base: base(),
            x: axis(AxisKind::Seed, "1-9"),
            y: Some(axis(AxisKind::Cfg, "1-8")),
        };
        assert_eq!(plan.cells(), Err(XyError::TooMany(72)));

        let plan = XyPlan {
            base: base(),
            x: axis(AxisKind::Width, "832, 1004"),
            y: None,
        };
        assert!(
            matches!(plan.cells(), Err(XyError::OutOfRange { .. })),
            "8 の倍数でない幅"
        );

        // LoRA の別の番号どうしなら X と Y に置ける
        let mut b = base();
        b.loras.push(LoraSpec {
            name: "detail".into(),
            strength: 0.5,
        });
        let plan = XyPlan {
            base: b,
            x: axis(AxisKind::LoraStrength { index: 0 }, "0, 1"),
            y: Some(axis(AxisKind::LoraStrength { index: 1 }, "0, 1")),
        };
        assert_eq!(plan.cells().unwrap().len(), 4);
    }
}
