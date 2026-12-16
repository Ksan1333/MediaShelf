using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 進んでいる作業（v0.54.0）。走査・AI のタグ・バックアップ・重複・展開など、同時に進む作業は 1 つずつ別の欄に出す。
/// 以前は進み具合をすべて 1 つの StatusText に書いていたので、2 つ同時に進むと文が交互に入れ替わってちかちかしていた
/// （2026-11-04 ユーザー指摘「画面下のメッセージが複数あるとき、ちかちかする」）。
/// v1.12.0（2026-11-10 ユーザー希望「各種操作をしている間はアプリの右下にダイアログを出して進捗を表示して」）: 状態欄の小さな札をやめ、
/// アプリの右下のパネルに作業ごとの進み具合（バー・割合・詳しい内容・中止）を出す。操作の邪魔をしないよう、ほかの画面はそのまま使える。
/// StatusText は終わった・失敗したなどの知らせだけに使う。
/// </summary>
public partial class ShellViewModel
{
    /// <summary>進んでいる作業（始めた順。終わると消える）。</summary>
    public ObservableCollection<StatusActivity> Activities { get; } = [];

    /// <summary>右下のパネルを出すか（作業が 1 つ以上）。</summary>
    public bool HasActivities => Activities.Count > 0;

    /// <summary>進んでいる作業の欄を出す。終わったら EndActivity で消す。cancel は「中止」のボタン（止められない作業は null）、open は「開く」のボタン（その作業の画面へ移る。なければ null）。</summary>
    public StatusActivity BeginActivity(string text, ICommand? cancel = null, ICommand? open = null, string? openTip = null)
    {
        var activity = new StatusActivity(text) { Cancel = cancel, Open = open, OpenTip = openTip };
        Activities.Add(activity);
        OnPropertyChanged(nameof(HasActivities));
        return activity;
    }

    public void EndActivity(StatusActivity activity)
    {
        activity.IsDone = true;
        Activities.Remove(activity);
        OnPropertyChanged(nameof(HasActivities));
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
        get => _detail;
        set
        {
            if (!IsDone && SetProperty(ref _detail, value ?? ""))
                OnPropertyChanged(nameof(HasDetail));
        }
    }

    public bool HasDetail => _detail.Length > 0;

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

    /// <summary>割合が分からない間は、バーを動かし続ける。</summary>
    public bool IsIndeterminate => _percent is null;

    /// <summary>「45%」（切り捨て。100% は終わったときだけ見えるように）。</summary>
    public string PercentText => _percent is { } p ? $"{Math.Floor(p):0}%" : "";

    /// <summary>「中止」のボタン（止められない作業は null）。</summary>
    public ICommand? Cancel { get; init; }

    public bool CanCancel => Cancel is not null;

    /// <summary>「開く」のボタン（その作業の画面へ移る。なければ null）。</summary>
    public ICommand? Open { get; init; }

    public string? OpenTip { get; init; }

    public bool CanOpen => Open is not null;
}
