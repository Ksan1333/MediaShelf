using System.Text.Json.Nodes;

namespace MediaShelf.App.Create;

/// <summary>
/// 生成エンジンの設定の、まとまりごとの既定の値（engine/crates/kiln-core/src/settings.rs と同じ）。
/// まとまりの中の 1 項目だけを書き換えるとき、まだ保存されていないまとまりはこれを土台にする。ずれていないことは、本物のエンジンと比べるテストで確かめる。
/// </summary>
public static class EngineDefaults
{
    private const string Json = """
        {
          "llm": { "provider": "ollama", "base_url": "http://127.0.0.1:11434", "model": "", "unload_after": true },
          "gate": { "min_match_rate": 0.6, "tag_confidence": 0.35, "max_broken_score": 0.4, "min_luminance_std": 4.0 },
          "tagger": { "enabled": true, "model": "", "threshold": 0.35, "character_threshold": 0.85 },
          "export": { "format": "png", "jpeg_quality": 92, "long_edge": 0, "keep_metadata": false, "prefer_upscaled": true },
          "launch": { "command": "", "args": "", "workdir": "", "auto_start": true, "stop_on_exit": true },
          "civitai_sync": { "image_collection": null, "like_images": false, "model_collection": null },
          "rokuro": {
            "tier": "standard", "count": 1, "min_vram_gb": 9.0, "negative": "", "auto_suggest": true,
            "gate": { "min_luminance_std": 4.0, "still_max_diff": 0.006, "flicker_brightness_jump": 0.18, "flicker_ratio": 5.0, "flicker_min_diff": 0.12, "drift_max_diff": 0.2 }
          },
          "thermal": { "warn_c": 83, "pause_c": 87, "resume_c": 75, "cooldown_secs": 180, "emergency_c": 92 }
        }
        """;

    public static JsonObject All => (JsonObject)JsonNode.Parse(Json)!;

    public static JsonObject Of(string group) => All[group]?.DeepClone() as JsonObject ?? [];

    /// <summary>ネガティブのプリセットの既定。</summary>
    public static IReadOnlyList<(string Name, string Tags)> NegativePresets { get; } =
    [
        ("文字・透かしを避ける", "text, watermark, signature, logo, username, artist name"),
        ("手と体の破綻を強めに避ける", "bad hands, extra fingers, missing fingers, fused fingers, bad anatomy, extra limbs, deformed"),
        ("写実寄りを避ける", "photorealistic, realistic, photo, 3d"),
        ("イラスト寄りを避ける", "anime, cartoon, illustration, drawing, painting"),
    ];
}
