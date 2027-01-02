using System.Data.Common;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Create;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Creating;

namespace MediaShelf.App.ViewModels;

/// <summary>ビューア・動画の上の帯の★ 1 つ。</summary>
public sealed record RatingStar(int Value, bool IsOn, string Name, string ToolTip);

// ---- ビューア・動画で★を付ける（2026-12-16 ユーザー希望「ビュワーでも作品を評価できるようにしてほしい」）----
// 上の帯の右端の★を押すか、1〜5 のキーで、見ている作品（ActionWork）に付ける。同じ★をもう一度押すか 0 で外す。
// ライブラリの作品は作品の DB、生成したものは生成の記録（生成結果の★と同じもの。★6 まで）に書き、両方にあるものは両方に書く。
// ライブラリの外の参考画像は、生成結果と同じく「お気に入り」の★ 1 つ。どちらにもないファイルには付けられない（★を出さない）。
// 2026-11-27 に一覧からなくした評価（札・並べ替え・絞り込み・右クリック）は、戻していない。
// 2026-12-19 から、ライブラリの作品の★は設定（ShowRatings）で入れたときだけ。生成したものの★は、いつも出す。
public sealed partial class ShellViewModel
{
    /// <summary>見ている作品の★（上の帯。付けられないものなら空）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRateViewed))]
    public partial IReadOnlyList<RatingStar> ViewedStars { get; private set; } = [];

    public bool CanRateViewed => ViewedStars.Count > 0;

    /// <summary>見ている作品の★の数（付けていなければ 0）。</summary>
    public int ViewedRating { get; private set; }

    /// <summary>★を書く先。Image・Clip・Ref は生成の記録、Work はライブラリの作品。</summary>
    private sealed record RatingPlace(WorkSummary? Work, KilnImage? Image, KilnClip? Clip, KilnRef? Ref)
    {
        public int Max => Image is not null ? KilnImage.God : Clip is not null || Work is not null ? 5 : Ref is not null ? 1 : 0;

        public int Rating => Image?.Rating ?? Clip?.Rating ?? Work?.Rating ?? (Ref?.FavoriteAt is not null ? 1 : 0);

        public bool IsMade => Image is not null || Clip is not null || Ref is not null;
    }

    /// <summary>見ている生成した画像を採用しているか（除外したものは false、生成した画像でなければ null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExcludeViewed), nameof(ExcludeViewedText))]
    public partial bool? ViewedAdopted { get; private set; }

    public bool CanExcludeViewed => ViewedAdopted is not null;

    public string ExcludeViewedText => ViewedAdopted == false ? "採用に戻す" : "除外";

    /// <summary>
    /// 見ている生成した画像を除外して、次の画像へ送る（X）。除外したものを見ているときは、採用に戻す
    /// （2027-01-02 ユーザー「ビュワーで除外できない」）。ファイルは残るので、確かめない。
    /// </summary>
    [RelayCommand]
    private async Task ToggleViewedAdoptedAsync()
    {
        if (ActionWork is not { } row || ViewedAdopted is not { } adopted || Create is not { IsReady: true } hub || FullPathOf(row) is not { } path)
            return;
        try
        {
            if (await Task.Run(() => hub.Store.Find(path).Image is { } image && hub.Store.SetVerdict(image.Id, adopted ? "bisque" : "fired")) is false)
                return;
        }
        catch (DbException e)
        {
            StatusText = "除外を保存できませんでした: " + e.Message;
            return;
        }
        StatusText = adopted ? $"「{row.DisplayName}」を除外しました（生成結果の「除外」から戻せます）" : $"「{row.DisplayName}」を採用に戻しました";
        hub.RaiseResults();
        if (adopted && IsViewerOpen && ActionWork?.Work.Id == row.Work.Id)
        {
            var said = StatusText;
            if (_viewerWork is null && Viewer is { } viewer)
                viewer.Next(); // 画像は 1 枚が 1 ページ
            else
                await OpenVolumeAsync(1);
            StatusText = said;
        }
        RefreshViewedRating();
    }

    private int _viewedRatingLoad;
    private Task _viewedRatingTask = Task.CompletedTask;
    private readonly SemaphoreSlim _ratingWrite = new(1);

    /// <summary>付けて、まだ書き終わっていない★（作品の ID → 付けた数）。</summary>
    private readonly Dictionary<string, (int Rating, int Token)> _ratingPending = new(StringComparer.Ordinal);

    private int _ratingPendingVersion;

    /// <summary>★の読み込みが終わるまで待つ（テスト用）。</summary>
    public Task WhenViewedRatingLoaded() => _viewedRatingTask;

    /// <summary>見ている作品が変わった: ★を出し直す。生成の記録は裏で読み、読めるまでは前の★を残す（送るたびにちらつかせない）。</summary>
    private void RefreshViewedRating()
    {
        var load = ++_viewedRatingLoad;
        if (ActionWork is not { } row)
        {
            ViewedAdopted = null;
            ShowViewedStars(0, 0);
            return;
        }
        var work = IsLoose(row.Work) ? null : row.Work;
        var path = row.Work.Unit == WorkUnit.File && Create is { IsReady: true } ? FullPathOf(row) : null;
        if (path is null)
        {
            var place = new RatingPlace(work, null, null, null);
            ViewedAdopted = null;
            ShowViewedStars(StarsOf(place), RatingShown(row.Work.Id, place.Rating));
            return;
        }
        _viewedRatingTask = LoadViewedRatingAsync(row.Work.Id, work, path, Create!, load);
    }

    private async Task LoadViewedRatingAsync(string id, WorkSummary? work, string path, CreateHub hub, int load)
    {
        // 続けて送っているときは、もう見ていないものを読まない
        var place = await Task.Run(() => load == Volatile.Read(ref _viewedRatingLoad) ? PlaceOf(work, path, hub) : null);
        if (place is null || load != _viewedRatingLoad)
            return;
        ViewedAdopted = place.Image?.Adopted;
        ShowViewedStars(StarsOf(place), RatingShown(id, place.Rating));
    }

    /// <summary>出す★の数。作品の★を使わない設定なら、生成したものだけに出す。</summary>
    private int StarsOf(RatingPlace place) => CanRate(place) ? place.Max : 0;

    private bool CanRate(RatingPlace place) => ShowRatings || place.IsMade;

    /// <summary>★を書く先を調べる。DB を読むので、裏で呼ぶ。</summary>
    private static RatingPlace PlaceOf(WorkSummary? work, string? path, CreateHub? hub)
    {
        if (path is null || hub is not { IsReady: true })
            return new(work, null, null, null);
        try
        {
            var (image, reference, clip) = hub.Store.Find(path);
            return new(work, image, clip, work is null ? reference : null);
        }
        catch (DbException)
        {
            return new(work, null, null, null);
        }
    }

    private int RatingShown(string id, int saved) => _ratingPending.TryGetValue(id, out var pending) ? pending.Rating : saved;

    private void ShowViewedStars(int max, int rating)
    {
        if (ViewedStars.Count == max && ViewedRating == rating && (max != 1 || rating is 0 or 1))
            return;
        ViewedRating = rating;
        ViewedStars = max == 1
            ? [new(1, rating > 0, "お気に入り", rating > 0 ? "お気に入りから外す（0 キー）" : "お気に入り（1 キー）")]
            : [.. Enumerable.Range(1, max).Select(n => new RatingStar(n, n <= rating, $"★{n}",
                n == rating ? $"★{n} を外す（0 キー）" : n == KilnImage.God ? "★6（いちばん良いもの。6 キー）" : $"★{n} を付ける（{n} キー）"))];
    }

    /// <summary>★を押した: その数を付ける。今の数と同じ★なら外す。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task PressStarAsync(RatingStar? star) => star is null ? Task.CompletedTask : RateViewedAsync(star.Value == ViewedRating ? 0 : star.Value);

    /// <summary>見ている作品に★を付ける（0 で外す。1〜6 のキー）。保存と一覧の読み直しを待たずに、見た目を先に変える。</summary>
    public async Task RateViewedAsync(int rating)
    {
        if (ActionWork is not { } row)
            return;
        var (id, title, hub) = (row.Work.Id, row.DisplayName, Create);
        var work = IsLoose(row.Work) ? null : row.Work;
        var path = row.Work.Unit == WorkUnit.File ? FullPathOf(row) : null;
        var token = ++_ratingPendingVersion;
        if (CanRateViewed)
        {
            rating = Math.Clamp(rating, 0, ViewedStars.Count);
            _ratingPending[id] = (rating, token);
            ShowViewedStars(ViewedStars.Count, rating);
        }
        await _ratingWrite.WaitAsync(); // 続けて押したときは、押した順に書く
        try
        {
            var place = await Task.Run(() =>
            {
                var found = PlaceOf(work, path, hub);
                if (CanRate(found))
                    WriteRating(found, Math.Clamp(rating, 0, found.Max), hub);
                return found;
            });
            if (!CanRate(place))
                return; // ★を出していないので、数字のキーでも何もしない
            if (place.Max == 0)
            {
                StatusText = "ライブラリに入っていないファイルには、評価を付けられません";
                return;
            }
            rating = Math.Clamp(rating, 0, place.Max);
            StatusText = place.Max == 1
                ? rating > 0 ? $"「{title}」をお気に入りに追加しました" : $"「{title}」をお気に入りから外しました"
                : rating > 0 ? $"「{title}」を★{rating.ToString(CultureInfo.InvariantCulture)}にしました" : $"「{title}」の評価を外しました";
            if (place.IsMade)
                hub!.RaiseResults();
            if (place.Work is not null)
                await RefreshWorksAsync([id]);
            if (place.Image is { } rated && hub is not null)
                GoodPrompts.Rated(hub, [rated.Id], rating);
        }
        catch (DbException e)
        {
            StatusText = "評価を保存できませんでした: " + e.Message;
        }
        finally
        {
            _ratingWrite.Release();
            if (_ratingPending.TryGetValue(id, out var pending) && pending.Token == token)
                _ratingPending.Remove(id);
            RefreshViewedRating();
        }
    }

    private void WriteRating(RatingPlace place, int rating, CreateHub? hub)
    {
        if (place.Image is { } image)
            hub!.Store.SetRating(image.Id, rating);
        else if (place.Clip is { } clip)
            hub!.Store.SetClipRating(clip.Id, rating);
        else if (place.Ref is { } reference)
            hub!.Store.SetRefFavorite([reference.Id], rating > 0);
        if (place.Work is { } work)
            _library.SetRating([work], Math.Min(5, rating)); // 作品の★は 5 まで（「ライブラリに入れる」と同じ）
    }
}
