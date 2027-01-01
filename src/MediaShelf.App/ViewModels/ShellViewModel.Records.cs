using System.Data.Common;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// 見た記録を書く（docs/design/features/stats.md）。集計は ShellViewModel.Stats.cs。設定の「機能」の「記録」を入れている間だけ書く。
public partial class ShellViewModel
{
    /// <summary>再生の知らせの間がこれより長ければ、止まっていた（スリープなど）とみなして数えない。</summary>
    private static readonly TimeSpan PlayGap = TimeSpan.FromSeconds(30);

    private ViewClock? _viewing;
    private ViewClock? _playing;

    /// <summary>今の時刻（テストで進める）。</summary>
    internal Func<DateTime> RecordNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>「記録 1,204 件」（読み終えるまでは「…」）。</summary>
    [ObservableProperty]
    public partial string RecordsText { get; private set; } = "…";

    // ---- ビューア ----

    /// <summary>ビューアが替わった・閉じた・画像を送った・操作した。見ている作品が替わっていれば、前の記録を書いて数え直す。</summary>
    private void FollowViewing()
    {
        var now = RecordNow();
        var work = Viewer is null || IsContentsOpen ? null : (_viewerWork ?? ViewerCurrent)?.Work;
        if (work is not null && (IsLoose(work) || !IsFeatureOn(Feature.Records)))
            work = null; // ライブラリの外のファイルは残さない
        if (_viewing is { } before)
        {
            before.Touch(now);
            if (before.WorkId == work?.Id)
            {
                MarkPage(before);
                return;
            }
            _viewing = null;
            Write(before);
        }
        if (work is null)
            return;
        _viewing = new(work.Id, work.Kind == MediaKind.Image ? ViewKind.Watch : ViewKind.Read, now);
        MarkPage(_viewing);
    }

    private void MarkPage(ViewClock clock)
    {
        if (Viewer is { } viewer && _viewerWork is not null)
            clock.Page(viewer.BookPage, viewer.PagePosition >= viewer.PageCount - 1); // 絵を読み終える前に閉じても、最後のページまで送っていれば数える
    }

    /// <summary>同じ作品の別の巻を開いたときも、巻ごとに 1 つの記録にする。</summary>
    private void EndViewing()
    {
        if (_viewing is not { } clock)
            return;
        _viewing = null;
        clock.Touch(RecordNow());
        Write(clock);
    }

    // ---- 動画・音声（再生していた時間だけ） ----

    private void FollowPlaying(PlayerViewModel player, WorkSummary work)
    {
        if (IsLoose(work) || !IsFeatureOn(Feature.Records))
            return;
        var clock = _playing = new(work.Id, work.Kind == MediaKind.Audio ? ViewKind.Listen : ViewKind.Watch, RecordNow());
        player.PropertyChanged += (_, e) =>
        {
            if (!ReferenceEquals(_playing, clock))
                return;
            if (e.PropertyName == nameof(PlayerViewModel.Position) && !player.IsPaused)
                clock.Touch(RecordNow(), PlayGap);
            else if (e.PropertyName is nameof(PlayerViewModel.IsPaused) or nameof(PlayerViewModel.Position))
                clock.Skip(RecordNow());
        };
    }

    private void EndPlaying()
    {
        if (_playing is not { } clock)
            return;
        _playing = null;
        Write(clock);
    }

    // ---- 書く・消す ----

    private void Write(ViewClock clock)
    {
        if (clock.ToEvent() is { } view)
            Write(view);
    }

    /// <summary>続きからの保存と同じ順に、裏で書く（閉じるときは書き終わりを待つ）。</summary>
    private void Write(ViewEvent view)
    {
        if (!IsFeatureOn(Feature.Records))
            return;
        _progressSave = _progressSave.ContinueWith(_ =>
        {
            try
            {
                _library.AddViewEvent(view);
            }
            catch (DbException)
            {
                // 記録を残せなくても、見るのは続ける
            }
        }, TaskScheduler.Default);
    }

    private void WritePlayed(WorkSummary work, TimeSpan played)
    {
        if (played >= TimeSpan.FromSeconds(1))
            Write(new ViewEvent(work.Id, DateTime.UtcNow - played, (int)Math.Round(played.TotalSeconds), ViewKind.Play));
    }

    /// <summary>設定を開いたときに、件数を裏で読む。</summary>
    internal async Task LoadRecordsTextAsync()
    {
        var count = await Task.Run(_library.CountViewEvents);
        RecordsText = count == 0 ? "まだありません" : $"{count:N0} 件";
        _hasRecords = count > 0;
        ClearRecordsCommand.NotifyCanExecuteChanged();
    }

    private bool _hasRecords;

    private bool CanClearRecords() => _hasRecords;

    [RelayCommand(CanExecute = nameof(CanClearRecords))]
    private async Task ClearRecordsAsync()
    {
        if (!_dialogs.Confirm("見た記録を消しますか？", $"記録 {RecordsText}を消します。元に戻せません。続きから・★・遊んだ時間・作品はそのままです。", [], "消す"))
            return;
        await Task.Run(_library.ClearViewEvents);
        await LoadRecordsTextAsync();
        Stats = null;
        StatusText = "見た記録を消しました";
    }
}
