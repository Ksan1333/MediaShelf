using System.Text.Json.Nodes;
using MediaShelf.Remote.Files;

namespace MediaShelf.Remote.Api;

/// <summary>API のエラー。JSON で {"error": "&lt;コード&gt;", "message": "&lt;日本語の説明&gt;"} を返す（MediaRelay と同じ形）。</summary>
public sealed class ApiError(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public JsonObject? Extra { get; private set; }

    public static ApiError BadRequest(string message) => new(400, "bad_request", message);
    public static ApiError Unauthorized() => new(401, "unauthorized", "ペアリングが必要です");
    public static ApiError Forbidden(string message) => new(403, "forbidden", message);
    public static ApiError NotFound(string message) => new(404, "not_found", message);
    public static ApiError Conflict(string code, string message) => new(409, code, message);
    public static ApiError Paused() => new(503, "paused", "PCで一時停止中です");
    public static ApiError NotSupported() => new(501, "not_supported", "この PC ではできない操作です");

    /// <summary>エラーの JSON に項目を足す（例：今の受信位置）。</summary>
    public ApiError With(string key, JsonNode? value)
    {
        Extra ??= [];
        Extra[key] = value;
        return this;
    }

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["error"] = Code, ["message"] = Message };
        if (Extra is not null)
        {
            foreach (var (k, v) in Extra) o[k] = v?.DeepClone();
        }
        return o;
    }

    public static ApiError From(RemotePathException e) => e.Kind switch
    {
        PathErrorKind.Invalid => BadRequest($"使えない名前です: {e.Message}"),
        PathErrorKind.NotFound => NotFound("ファイルかフォルダーが見つかりません"),
        _ => Forbidden("公開フォルダーの外は開けません"),
    };
}
