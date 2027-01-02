using System.Diagnostics;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 持っている作品・作者のことをサイトで 1 件ずつ調べている間、「裏の作業」に件数と残り時間を出す
/// （2027-01-02 ユーザー「裏の作業で動いてるものが見れない」: 前は何時間続いても、どこにも出していなかった）。
/// 調べるものがなければ出さない。1 回りの終わりに Dispose で消す。画面のスレッドで使う。
/// </summary>
internal sealed class LookupActivity(ShellViewModel shell, string text) : IDisposable
{
    private readonly Stopwatch _time = new();
    private StatusActivity? _activity;
    private int _total;

    /// <summary>残りの件数を伝える（途中で増えてもよい）。</summary>
    public void Left(int left)
    {
        if (left <= 0)
        {
            Dispose();
            return;
        }
        if (_activity is null)
        {
            _activity = shell.Running.BeginLookup(text, shell.OpenLookupSettingsCommand, "作品の情報を自動で調べる設定を開きます（そこで止められます）");
            _time.Restart();
            _total = left;
        }
        _total = Math.Max(_total, left);
        var done = _total - left;
        _activity.Detail = $"{done:N0} / {_total:N0} 件" + (done >= 3 ? $"・残り {ShellViewModel.FormatRemaining(_time.Elapsed / done * left)}" : "");
        _activity.Percent = 100.0 * done / _total;
    }

    public void Dispose()
    {
        if (_activity is { } activity)
            shell.EndActivity(activity);
        _activity = null;
    }
}
