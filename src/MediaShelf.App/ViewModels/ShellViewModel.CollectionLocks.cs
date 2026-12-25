using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Platform;

namespace MediaShelf.App.ViewModels;

// 鍵付きのコレクション（docs/design/features/collections.md の C）。MediaShelf の中で隠すだけで、暗号化はしない。
// 鍵を開けている間は、中の作品が一覧・検索にも出る（スマホには出さない）。
public partial class ShellViewModel
{
    /// <summary>操作がないと鍵を閉じるまでの分（0 は、アプリを閉じるまで）。</summary>
    public static IReadOnlyList<int> LockMinuteChoices { get; } = [10, 30, 0];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LockMinutesText))]
    public partial int LockMinutes { get; set; } = 10;

    partial void OnLockMinutesChanged(int value) => SaveSettings();

    public string LockMinutesText => LockMinuteText(LockMinutes);

    internal static string LockMinuteText(int minutes) => minutes <= 0 ? "MediaShelf を閉じるまで" : $"{minutes} 分操作がないと閉じる";

    /// <summary>設定の「切り替える」: 次の選び方にする。</summary>
    [RelayCommand]
    private void NextLockMinutes() => LockMinutes = LockMinuteChoices[(LockMinuteChoices.ToList().IndexOf(LockMinutes) + 1) % LockMinuteChoices.Count];

    /// <summary>鍵がかかっているコレクションの名前を、一覧で伏せる。</summary>
    [ObservableProperty]
    public partial bool HideLockedNames { get; set; } = true;

    partial void OnHideLockedNamesChanged(bool value)
    {
        SaveSettings();
        RefreshCollections();
    }

    /// <summary>開けている鍵がある（上の段に「鍵を開けています（閉じる）」を出す）。</summary>
    public bool HasOpenedLock => _library.OpenedLocks.Count > 0;

    /// <summary>鍵をかけたとき、スマホ用に作った絵も消す（App が入れる。テストでは何もしない）。</summary>
    internal Action<IReadOnlyList<string>>? ForgetPhonePictures { get; set; }

    private int _pinFails;
    private DateTime _pinWaitUntil;

    /// <summary>PIN を聞いて開ける。開いたら true。</summary>
    private async Task<bool> AskPinAsync(CollectionSummary one)
    {
        async Task<string?> Check(string pin)
        {
            var wait = _pinWaitUntil - _library.UtcNow();
            if (wait > TimeSpan.Zero)
                return $"5 回間違えたので、あと {Math.Ceiling(wait.TotalSeconds):0} 秒待ってください";
            if (await Task.Run(() => _library.OpenLock(one.Id, pin)))
            {
                _pinFails = 0;
                return null;
            }
            if (++_pinFails % 5 == 0)
            {
                _pinWaitUntil = _library.UtcNow().AddMinutes(1);
                return "PIN が違います。5 回間違えたので、1 分待ってください";
            }
            return "PIN が違います";
        }
        var close = LockMinutes <= 0 ? "MediaShelf を閉じると、また鍵がかかります" : $"{LockMinutes} 分操作がないと、また鍵がかかります";
        var answer = _dialogs.AskPin(new("鍵付きのコレクションを開く", "PIN を入れてください。開いている間は、中の作品が一覧や検索にも出ます。", "開く", false, Check,
            [close + "（設定で変えられます）。", "MediaShelf の中で隠すだけです。ファイルは暗号化しません。"]));
        if (answer == PinAnswer.Forgot)
        {
            await ForgotPinAsync(one);
            return false;
        }
        if (answer != PinAnswer.Ok)
            return false;
        await ApplyLocksAsync();
        RefreshCollectionsEverywhere();
        StatusText = "鍵を開けました。上の段の「鍵を開けています」を押すと閉じます";
        return true;
    }

    /// <summary>カード・見出しの「鍵をかける…」「PIN を変える…」。</summary>
    [RelayCommand]
    private async Task LockCollectionAsync(string? id)
    {
        if (await ReadOpenCollectionAsync(id) is not { } one)
            return;
        async Task<string?> Save(string pin)
        {
            await Task.Run(() => _library.LockCollection(one.Id, pin));
            return null;
        }
        if (_dialogs.AskPin(new(one.IsLocked ? "PIN を変える" : $"「{one.Name}」に鍵をかける", "4〜8 桁の数字か、長い合言葉を決めてください。鍵をかけると、中の作品を一覧・検索・おすすめ・スマホに出しません。",
                one.IsLocked ? "変える" : "鍵をかける", true, Save,
                ["MediaShelf の中で隠すだけです。ファイルは暗号化しません。エクスプローラーでは見えます。",
                    "人に画面を見られたときの目隠しです。4 桁の PIN は、データのファイルを持ち出されると短い時間で破られます。",
                    "Windows の「最近使ったファイル」には、ファイルの名前が残ることがあります。"])) != PinAnswer.Ok)
            return;
        var (before, roots) = (_allWorks, _roots);
        if (OpenCollectionId == one.Id)
            CloseCollectionView();
        await ApplyLocksAsync(forget: true);
        if (ForgetPhonePictures is { } forget)
        {
            _ = Task.Run(() =>
            {
                var locked = _library.LockedWorks();
                forget([.. _library.LockedPaths(), .. before.Where(locked).Select(w => _library.FullPathOf(w, roots)).OfType<string>()]);
            });
        }
        RefreshCollectionsEverywhere();
        StatusText = $"「{one.Name}」に鍵をかけました。中の作品は、PIN を入れるまでどこにも出ません";
    }

    /// <summary>「鍵を外す」（開いているときだけ）。</summary>
    [RelayCommand]
    private async Task RemoveCollectionLockAsync(string? id)
    {
        if (await ReadOpenCollectionAsync(id) is not { IsLocked: true } one)
            return;
        await Task.Run(() => _library.RemoveCollectionLock(one.Id));
        await ApplyLocksAsync();
        RefreshCollectionsEverywhere();
        StatusText = $"「{one.Name}」の鍵を外しました";
    }

    /// <summary>PIN を忘れた：Windows のユーザーを確かめてから、鍵を外す。</summary>
    private async Task ForgotPinAsync(CollectionSummary one)
    {
        if (await _dialogs.VerifyWindowsUserAsync("鍵付きのコレクションの鍵を外します") is { } error)
        {
            StatusText = error;
            return;
        }
        await Task.Run(() => _library.RemoveCollectionLock(one.Id));
        _pinFails = 0;
        await ApplyLocksAsync();
        RefreshCollectionsEverywhere();
        StatusText = $"「{one.Name}」の鍵を外しました。もう一度かけるには、「…」の「鍵をかける…」を使います";
    }

    /// <summary>「鍵を開けています」を押した・しばらく操作がない: 全部閉じる。</summary>
    [RelayCommand]
    private async Task CloseLocksAsync()
    {
        if (!_library.CloseLocks())
            return;
        foreach (var shell in Group?.Shells ?? [this])
        {
            if (shell is { IsCollectionView: true, CollectionPage.HasLock: true })
                shell.CloseCollectionView();
        }
        await ApplyLocksAsync(forget: true);
        RefreshCollectionsEverywhere();
        StatusText = "鍵を閉じました";
    }

    /// <summary>App が 2 秒ごとに呼ぶ。決めた時間だけ操作がなければ閉じる。</summary>
    internal void CloseLocksWhenAway(TimeSpan idle)
    {
        if (LockMinutes > 0 && idle >= TimeSpan.FromMinutes(LockMinutes) && HasOpenedLock)
            CloseLocksCommand.Execute(null);
    }

    /// <summary>鍵をかけた・開けた・閉じた・外したあと: 隠す作品を一覧から外し、出す作品を戻す。forget なら、隠した作品の絵のキャッシュも消す。</summary>
    private async Task ApplyLocksAsync(bool forget = false)
    {
        var works = _allWorks;
        var (ids, hidden) = await Task.Run(() =>
        {
            var locked = _library.LockedWorks();
            var now = works.Where(locked).ToList();
            return (now.Select(w => w.Id).Concat(_library.HiddenWorks).Distinct(StringComparer.Ordinal).ToList(), now);
        });
        if (ids.Count > 0)
            await MergeWorksAsync(ids);
        if (forget && hidden.Count > 0 && _thumbnails is { } thumbnails)
            await Task.Run(() => thumbnails.Forget(hidden));
        foreach (var shell in Group?.Shells ?? [this])
        {
            shell._phoneAuthors = default; // PC では開けたままでも、スマホには出さない作品が変わった
            shell.OnPropertyChanged(nameof(HasOpenedLock));
            shell._folderCovers.Clear(); // 隠した作品の絵を、フォルダーのカードに残さない
            shell.ReadPlaceNames();
            if (shell.IsFolderMode)
                shell.ReloadDiskForLocks();
            shell.SearchContentsAgain();
            shell.RefreshRecommend();
            shell.RefreshStats();
            shell.LibrarySetup.Forget(); // 隠した作品を「はじめの準備」のカードに残さない
            shell.RefreshLibrarySetup();
        }
    }

    private void ReloadDiskForLocks()
    {
        _diskPath = null; // 同じフォルダーでも読み直す
        ApplyFilter();
    }
}
