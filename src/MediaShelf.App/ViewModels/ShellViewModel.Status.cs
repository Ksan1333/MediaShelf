using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 画面下の状態欄（v0.54.0）。走査・AI のタグ・訳・展開など、同時に進む作業は 1 つずつ別の欄に出す。
/// 以前は進み具合をすべて 1 つの StatusText に書いていたので、2 つ同時に進むと文が交互に入れ替わってちかちかしていた
/// （2026-11-04 ユーザー指摘「画面下のメッセージが複数あるとき、ちかちかする」）。
/// StatusText は終わった・失敗したなどの知らせだけに使う。
/// </summary>
public partial class ShellViewModel
{
    /// <summary>進んでいる作業（始めた順。終わると消える）。</summary>
    public ObservableCollection<StatusActivity> Activities { get; } = [];

    /// <summary>進んでいる作業の欄を出す。終わったら EndActivity で消す。</summary>
    internal StatusActivity BeginActivity(string text)
    {
        var activity = new StatusActivity(text);
        Activities.Add(activity);
        return activity;
    }

    private void EndActivity(StatusActivity activity)
    {
        activity.IsDone = true;
        Activities.Remove(activity);
    }
}

/// <summary>状態欄の 1 つの作業。文は同じ欄の中で書き換える（ほかの作業の文と入れ替わらない）。</summary>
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

    private double? _percent;

    /// <summary>0〜100 の進み具合（v1.3.0。バーを出す）。分からない作業は null。</summary>
    public double? Percent
    {
        get => _percent;
        set
        {
            if (!IsDone && SetProperty(ref _percent, value))
                OnPropertyChanged(nameof(HasPercent));
        }
    }

    public bool HasPercent => _percent is not null;
}
