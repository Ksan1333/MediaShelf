using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

// スマホ（MediaShelf Go・Pocket）で読んだ・見た所に、開いたままの PC の画面を合わせる（2027-01-02 ユーザー指摘「Pocket や Go で読んだ漫画の状況が
// PC 版に反映されない」）。続きからの記録は同じ library.db なので、開き直せば合う。ここでするのは、開いたままの本・止めてある動画と音声・おすすめの札。
// 新しいほうを正とする: ここでページを送った・再生したあとに、スマホが書いた記録だけに合わせる。
public sealed partial class ShellViewModel
{
    /// <summary>スマホでページを送るたびに知らせが来るので、おすすめを並べ直すのは、これだけ落ち着いてから。</summary>
    internal TimeSpan RecommendSettle { get; set; } = TimeSpan.FromSeconds(3);

    private int _recommendTold;

    /// <summary>スマホで続きからが変わった（サーバーが知らせる）。workId が null なら、今出しているもの（タブを出し直したとき）。</summary>
    internal async Task FollowPhoneAsync(string? workId = null)
    {
        await FollowBookAsync(workId);
        await FollowPlayerAsync(workId);
        if (workId is null || !IsRecommendPage)
            return;
        var told = ++_recommendTold;
        await Task.Delay(RecommendSettle);
        if (told == _recommendTold)
            RefreshRecommend();
    }

    private async Task FollowBookAsync(string? workId)
    {
        if (Viewer is not { } viewer || _viewerWork is not { } row || IsLoose(row.Work) || workId is not null && row.Work.Id != workId)
            return;
        if (await ReadProgressAsync(row.Work) is not { Page: { } page } progress || !ReferenceEquals(Viewer, viewer) || progress.UpdatedAt <= viewer.SyncedUtc)
            return;
        var isMoved = !viewer.Shows(page - viewer.PageOffset);
        if (isMoved && viewer.Volumes is { } set && set.Bundle.VolumeOf(page) is var volume && volume != set.Current
            && ShowViewerVolume(volume, page - set.Bundle.Volumes[volume].FirstPage))
            viewer = Viewer;
        else if (isMoved)
            viewer.FollowTo(page - viewer.PageOffset);
        (viewer.SyncedUtc, viewer.IsFollowing) = (progress.UpdatedAt, true);
        if (isMoved)
            StatusText = $"「{row.Title}」{VolumeText(viewer)}を、スマホで読んだ {page - viewer.PageOffset + 1} ページ目に合わせました";
    }

    private async Task FollowPlayerAsync(string? workId)
    {
        if (!CanFollow(out var player) || _playerWork is not { } row || IsLoose(row.Work))
            return;
        // フォルダーに並ぶ 1 曲ずつの作品なら、スマホで聴いた曲を探す
        WorkSummary At(int i) => _workAt?.Invoke(i) ?? row.Work;
        var tracks = Enumerable.Range(0, player.Items.Count);
        var work = workId is null ? At(player.Index) : tracks.Select(At).FirstOrDefault(w => w.Id == workId);
        if (work is null || await ReadProgressAsync(work) is not { } progress || !CanFollow(out var still) || !ReferenceEquals(still, player) || progress.UpdatedAt <= player.SyncedUtc)
            return;
        var index = tracks.FirstOrDefault(i => At(i).Id == work.Id && _resumeIndex(i) == (progress.Page ?? 0), -1);
        if (index < 0)
            return;
        var seconds = (progress.PositionMs ?? 0) / 1000.0;
        player.SyncedUtc = progress.UpdatedAt;
        player.FollowTo(index, seconds);
        StatusText = $"「{row.Title}」を、スマホで{(player.IsVideo ? "見た" : "聴いた")}所（{(player.HasManyItems ? $"{index + 1} 曲目の " : "")}{PlayerViewModel.Clock(seconds)}）に合わせました";
    }

    /// <summary>止めてある動画・音声だけを合わせる（流している間は、ここで見ている所が新しい）。</summary>
    private bool CanFollow([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out PlayerViewModel? player)
    {
        player = Player;
        return player is { IsLoading: false, Error: null } && (player.IsPaused || player.IsFinished);
    }

    private Task<WorkProgress?> ReadProgressAsync(WorkSummary work)
    {
        var saved = _progressSave;
        return Task.Run(() =>
        {
            WaitForSaves(saved);
            try
            {
                return _library.GetProgress(work);
            }
            catch (System.Data.Common.DbException)
            {
                return null; // 読めなくても、開いている画面はそのまま
            }
        });
    }
}
