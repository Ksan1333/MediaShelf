using System.Windows.Threading;
using MediaShelf.App.Collect;
using MediaShelf.App.Create;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Features;
using MediaShelf.Remote.Desk;

namespace MediaShelf.App.Remote;

/// <summary>
/// MediaShelf 本体の側で、スマホからの頼みごとに答える（2026-12-17）。整理は <see cref="ShellViewModel"/>、集めるは <see cref="CollectView"/>、
/// 作るは <see cref="PhoneCreate"/> がする。
/// どちらも画面のスレッドで動かす（PC の画面の操作とぶつからないように）。絵だけは裏で作る。
/// </summary>
internal sealed class PhoneDesk(Dispatcher dispatcher, ShellViewModel shell, Func<CollectView?> collect, PhoneCreate? create = null, AppRequests? apps = null)
{
    private static readonly HashSet<string> CollectOps = new(StringComparer.Ordinal)
    {
        "sites", "site-open", "site-more", "site-seen", "save", "jobs", "retry", "retry-all", "cancel", "forget", "pause", "pic",
    };

    /// <summary>サーバーからの知らせ: 作品（id）の続きからを、スマホが書いた。</summary>
    public const string ViewedOp = "viewed";

    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CollectView? _collect;
    private long _lastAsked = Environment.TickCount64;

    /// <summary>ライブラリを読み終えた。ここまでの頼みごとには「起こしています」と返す。</summary>
    public void Ready() => _ready.TrySetResult();

    /// <summary>最後に頼まれてからの長さ。</summary>
    public TimeSpan Quiet => TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _lastAsked));

    /// <summary>スマホから頼まれた保存がまだ続いているか（集めるを使っていなければ false）。</summary>
    public bool IsCollecting => _collect?.HasActiveDownloads == true;

    /// <summary>スマホから頼まれた生成の準備をしているか。</summary>
    public bool IsCreating => create?.IsWorking == true || apps?.IsWorking == true;

    public async Task<DeskReply> HandleAsync(DeskRequest request, CancellationToken cancel)
    {
        // スマホで続きからが変わった知らせ。頼みごとではないので、裏で起きた本体を起こしたままにしない
        if (request.Op == ViewedOp)
        {
            if (_ready.Task.IsCompleted && request.Args["id"]?.GetValue<string>() is { Length: > 0 } viewed)
                _ = dispatcher.InvokeAsync(() => Task.WhenAll((shell.Group?.Shells ?? [shell]).ToList().Select(s => s.FollowPhoneAsync(viewed)))); // 分けた窓も
            return new DeskReply(200, []);
        }
        Interlocked.Exchange(ref _lastAsked, Environment.TickCount64);
        if (!_ready.Task.IsCompleted)
        {
            if (await dispatcher.InvokeAsync(() => shell.IsViewerOnly))
                return DeskChannel.Refuse("PC では、MediaShelf でファイルを 1 つ開いているだけです。PC でその画面を閉じると、ここから使えます");
            if (await Task.WhenAny(_ready.Task, Task.Delay(TimeSpan.FromSeconds(3), cancel)) != _ready.Task)
                return new DeskReply(DeskChannel.NotReady, []);
        }
        try
        {
            if (request.Op == "thumb")
            {
                var id = request.Args["id"]?.GetValue<string>() ?? "";
                return (PhoneCreate.IsMade(id) ? create?.Thumbnail(id, request.HideR18, request.Args.ContainsKey("big")) : shell.PhoneThumbnail(id, request.HideR18)) is { } picture ? new DeskReply(200, [], picture) : DeskChannel.Refuse("絵がありません", 404);
            }
            var answer = await dispatcher.InvokeAsync(async () =>
            {
                if (request.Op.StartsWith("create", StringComparison.Ordinal) && !shell.IsFeatureOn(Feature.Create))
                    return DeskChannel.Refuse("「作る」は、PC の設定で切っています");
                if (CollectOps.Contains(request.Op) && !shell.IsFeatureOn(Feature.Collect))
                    return DeskChannel.Refuse("「集める」は、PC の設定で切っています");
                if (request.Op.StartsWith("create-app-", StringComparison.Ordinal))
                    return apps is null ? DeskChannel.Refuse("PC の「作る」を使えません") : await apps.AnswerAsync(request);
                if (request.Op.StartsWith("create", StringComparison.Ordinal))
                    return create is null ? DeskChannel.Refuse("PC の「作る」を使えません") : await create.AnswerAsync(request);
                if (!CollectOps.Contains(request.Op))
                    return await shell.AnswerPhoneAsync(request);
                _collect ??= collect();
                return _collect is null ? DeskChannel.Refuse("PC の「集める」を使えません") : await _collect.AnswerPhoneAsync(request, cancel);
            }).Task.Unwrap();
            return answer ?? DeskChannel.Refuse("その操作はありません", 404);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 1 つの頼みごとが失敗しても、待ち受けは続ける
            CrashLog.Write($"スマホからの頼みごとの例外（{request.Op}）\n{ex}");
            return DeskChannel.Refuse($"PC でできませんでした: {ex.GetBaseException().Message}");
        }
    }
}
