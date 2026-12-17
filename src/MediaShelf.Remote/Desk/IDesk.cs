using System.Text.Json.Nodes;

namespace MediaShelf.Remote.Desk;

/// <summary>
/// MediaShelf 本体への頼みごと（2026-12-17 ユーザー希望「MediaShelfGOでもPCと同じ操作ができるようにしたい」）。
/// サーバーは本体と別のプロセスなので、ライブラリを変える操作と「集める」は、動いている本体に頼む（本体の一覧・元に戻す・走査とぶつからない）。
/// </summary>
/// <param name="Op">何をするか（<see cref="Api.DeskApi.Ops"/> にあるものだけ）。</param>
/// <param name="Args">中身（端末から届いたまま。本体が確かめる）。</param>
/// <param name="HideR18">「R18 の作品を出さない」にしているか。</param>
public sealed record DeskRequest(string Op, JsonObject Args, bool HideR18);

/// <summary>本体の返事。Data は絵（op が thumb・pic のとき）。</summary>
public sealed record DeskReply(int Status, JsonObject Json, byte[]? Data = null);

/// <summary>本体へ頼みごとを渡すもの。本体が動いていなければ、窓を出さずに起こす。</summary>
public interface IDesk
{
    /// <summary>頼む。本体を起こしている途中なら null（端末は少し待って、もう一度頼む）。</summary>
    Task<DeskReply?> CallAsync(DeskRequest request, CancellationToken ct);
}
