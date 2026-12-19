using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Platform;

namespace MediaShelf.App.ViewModels;

// ---- データの救出（2026-12-19。docs/design/data-recovery.md） ----
public sealed partial class ShellViewModel
{
    public const string RecoveryLabel = "データの救出";

    /// <summary>「取り出す」の中のパンくずの名前。</summary>
    private const string SalvageLabel = "取り出す";

    public bool IsRecoveryPage => SelectedNav?.IsRecovery == true;

    private RecoveryViewModel? _recovery;

    /// <summary>初めて開いたときに作る。</summary>
    public RecoveryViewModel Recovery => _recovery ??= NewRecovery(new RecoveryGateway());

    internal RecoveryViewModel NewRecovery(IRecoveryGateway gateway)
    {
        var recovery = new RecoveryViewModel(gateway, new RecoveryHost(_dialogs, (text, cancel) => BeginActivity(text, cancel), EndActivity, text => StatusText = text,
            path => OpenInBackground(() => _opener.Open(path), result => result == OpenResult.Opened ? "書き出し先を開きました" : "書き出し先を開けませんでした"),
            path => AddFolderSettingAtAsync(path, s => s with { Handling = FolderHandling.Inbox }, "新着の整理にしました（中の作品が左の「新着の整理」に出ます）", asScanTarget: true)));
        recovery.PageChanged += RaisePageLayout;
        _recovery = recovery;
        OnPropertyChanged(nameof(Recovery));
        return recovery;
    }

    /// <summary>「データの救出 › 取り出す」の中にいるか。</summary>
    private bool IsInSalvage => IsRecoveryPage && _recovery is { ShowFiles: true };

    /// <summary>アプリを終えるとき: 写している途中なら止め（写し終えた分は残る）、管理者の Helper を終わらせる。</summary>
    internal Task StopRecoveryForExitAsync() => _recovery?.EndSessionsAsync() ?? Task.CompletedTask;
}
