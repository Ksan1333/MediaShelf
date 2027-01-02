using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.Core.Jobs;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 「裏の作業」。同時に進む作業は 1 つずつ別の欄に出す（1 つの文に書くと、2 つの作業の文が交互に入れ替わってちかちかする）。
/// </summary>
public sealed class ActivitiesViewModel : ObservableObject
{
    /// <summary>進んでいる作業（始めた順。終わると消える）。</summary>
    public ObservableCollection<StatusActivity> Items { get; } = [];

    /// <summary>パネルを出すか（作業が 1 つ以上）。</summary>
    public bool HasItems => Items.Count > 0;

    /// <summary>進んでいる作業の欄を出す。終わったら End で消す。cancel は「中止」のボタン（止められない作業は null）、open は「開く」のボタン（その作業の画面へ移る。なければ null）。</summary>
    public StatusActivity Begin(string text, ICommand? cancel = null, ICommand? open = null, string? openTip = null, string openText = "開く")
    {
        var activity = new StatusActivity(text) { Cancel = cancel, Open = open, OpenTip = openTip, OpenText = openText };
        Add(activity);
        return activity;
    }

    /// <summary>サイトでの調べものの欄を出す（<see cref="LookupActivity"/>）。</summary>
    internal StatusActivity BeginLookup(string text, ICommand? open, string? openTip)
    {
        var activity = new StatusActivity(text) { IsLookup = true, Open = open, OpenTip = openTip, OpenText = "設定" };
        Add(activity);
        return activity;
    }

    private void Add(StatusActivity activity)
    {
        activity.PropertyChanged += OnActivityChanged;
        Items.Add(activity);
        OnPropertyChanged(nameof(HasItems));
    }

    public void End(StatusActivity activity)
    {
        activity.IsDone = true;
        activity.PropertyChanged -= OnActivityChanged;
        Items.Remove(activity);
        OnPropertyChanged(nameof(HasItems));
    }

    /// <summary>作業の割合か種類が変わった（1 行にまとめた文を書き直す）。</summary>
    internal event Action? Progressed;

    private void OnActivityChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName is nameof(StatusActivity.Percent) or nameof(StatusActivity.IsQueued))
            Progressed?.Invoke();
    }
}

/// <summary>1 つの作業。文は同じ欄の中で書き換える（ほかの作業の文と入れ替わらない）。</summary>
public sealed partial class StatusActivity(string text) : ObservableObject
{
    private string _text = text;

    /// <summary>終わったあとに遅れて届いた進み具合は書かない。</summary>
    public bool IsDone { get; set; }

    public string Text
    {
        get => _text;
        set
        {
            if (!IsDone)
                SetProperty(ref _text, value);
        }
    }

    private string _detail = "";

    /// <summary>2 行目（件数・大きさ・残り時間など。なければ空）。</summary>
    public string Detail
    {
        get => _waiting ?? _detail;
        set
        {
            if (!IsDone && SetProperty(ref _detail, value ?? ""))
                OnPropertyChanged(nameof(HasDetail));
        }
    }

    public bool HasDetail => Detail.Length > 0;

    private string? _waiting;

    /// <summary>裏の作業の列で待っている・休んでいる理由（ある間は、件数などの代わりに出す）。</summary>
    public string? Waiting
    {
        get => _waiting;
        set
        {
            if (IsDone || !SetProperty(ref _waiting, value))
                return;
            OnPropertyChanged(nameof(Detail));
            OnPropertyChanged(nameof(HasDetail));
        }
    }

    private double? _percent;

    /// <summary>0〜100 の進み具合（v1.3.0。バーを出す）。分からない作業は null（バーは動き続ける）。</summary>
    public double? Percent
    {
        get => _percent;
        set
        {
            if (!IsDone && SetProperty(ref _percent, value is { } v ? Math.Clamp(v, 0, 100) : null))
            {
                OnPropertyChanged(nameof(HasPercent));
                OnPropertyChanged(nameof(IsIndeterminate));
                OnPropertyChanged(nameof(PercentText));
            }
        }
    }

    public bool HasPercent => _percent is not null;

    /// <summary>今のファイルの進み具合（0〜100。負の数は分からない。null は出さない）。</summary>
    public double? FilePercent { get; private set; }

    /// <summary>いくつものファイルを扱っている（<see cref="Percent"/> は、その全体の進み具合）。</summary>
    public bool IsMany { get; private set; }

    /// <summary>棒が 2 本の間は、割合を棒の右に出す。</summary>
    public bool ShowsPercentText => !IsMany || FilePercent is null || _percent is null;

    /// <summary>進み具合を書く。many はいくつものファイルを扱うか、file は今のファイルの割合。</summary>
    public void Show(double? percent, double? file, bool many)
    {
        if (IsDone)
            return;
        Percent = percent;
        if ((FilePercent, IsMany) != (file, many))
        {
            (FilePercent, IsMany) = (file, many);
            OnPropertyChanged(nameof(FilePercent));
            OnPropertyChanged(nameof(IsMany));
        }
        OnPropertyChanged(nameof(ShowsPercentText));
    }

    /// <summary>割合が分からない間は、バーを動かし続ける。</summary>
    public bool IsIndeterminate => _percent is null;

    /// <summary>「45%」（切り捨て。100% は終わったときだけ見えるように）。</summary>
    public string PercentText => _percent is { } p ? $"{Math.Floor(p):0}%" : "";

    /// <summary>裏の作業の列に乗っている作業（乗っていなければ null）。</summary>
    public BackgroundJob? Job
    {
        get;
        set
        {
            field = value;
            OnPropertyChanged(nameof(IsQueued));
        }
    }

    public bool IsQueued => Job is not null;

    /// <summary>作業ではなく知らせ（バーを出さず、「中止」は「閉じる」にする）。</summary>
    public bool IsNotice
    {
        get;
        set
        {
            field = value;
            OnPropertyChanged(string.Empty);
        }
    }

    /// <summary>
    /// 持っている作品・作者のことを、サイトで 1 件ずつ調べているだけ（<see cref="LookupActivity"/>）。何時間も続くので、掃除などの「ほかの作業の間は始めない」には数えない。
    /// </summary>
    public bool IsLookup { get; init; }

    public bool ShowsBar => !IsNotice;

    public string CancelText => IsNotice ? "閉じる" : "中止";

    public string CancelTip => IsNotice ? "この知らせを閉じる" : "この作業を止める";

    /// <summary>「中止」のボタン（止められない作業は null）。</summary>
    public ICommand? Cancel { get; init; }

    public bool CanCancel => Cancel is not null;

    /// <summary>「開く」のボタン（その作業の画面へ移る。なければ null）。</summary>
    public ICommand? Open { get; init; }

    public string? OpenTip { get; init; }

    public string OpenText { get; init; } = "開く";

    public bool CanOpen => Open is not null;
}
