using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Views;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- ★評価・色ラベル（2026-11-22 ユーザー希望「整理の 7: ★評価・色ラベル」）----
// 作品に ★1〜5 と色ラベル（赤・橙・黄・緑・青・紫・灰）を付ける。右クリックの「評価」「色ラベル」と Ctrl+0〜5（評価）で付け、
// カードの左下に札、リストに「評価」「ラベル」列を出す。上の絞り込みの「評価」で ★N 以上・色ラベルで絞り、並べ替えに「評価」を足した。
// お気に入りと同じく作品の DB に持ち（ファイルは変えない）、名前の変更・移動・まとめ方の変更でも引き継ぐ。
public sealed partial class ShellViewModel
{
    /// <summary>絞り込みの「★N 以上」（0 は絞らない）。</summary>
    [ObservableProperty]
    public partial int MinRating { get; set; }

    /// <summary>絞り込みで出す色ラベル（空なら絞らない。複数ならどれか）。</summary>
    private readonly HashSet<ColorLabel> _colorFilter = [];

    public bool IsRatingFiltered => MinRating > 0 || _colorFilter.Count > 0;

    /// <summary>上の「評価」ボタンの文字。</summary>
    public string RatingFilterLabel
    {
        get
        {
            var parts = new List<string>();
            if (MinRating > 0)
                parts.Add($"★{MinRating} 以上");
            if (_colorFilter.Count > 0)
                parts.Add(string.Join("・", ColorLabelVisuals.All.Where(_colorFilter.Contains).Select(ColorLabelVisuals.NameOf)));
            return string.Join("、", parts); // 絞り込んでいなければ空（ボタンは星だけ）
        }
    }

    public string MinRatingKey => MinRating.ToString(CultureInfo.InvariantCulture);

    public bool IsColorFilterRed => _colorFilter.Contains(ColorLabel.Red);
    public bool IsColorFilterOrange => _colorFilter.Contains(ColorLabel.Orange);
    public bool IsColorFilterYellow => _colorFilter.Contains(ColorLabel.Yellow);
    public bool IsColorFilterGreen => _colorFilter.Contains(ColorLabel.Green);
    public bool IsColorFilterBlue => _colorFilter.Contains(ColorLabel.Blue);
    public bool IsColorFilterPurple => _colorFilter.Contains(ColorLabel.Purple);
    public bool IsColorFilterGray => _colorFilter.Contains(ColorLabel.Gray);

    partial void OnMinRatingChanged(int value) => OnFiltersChanged();

    [RelayCommand]
    private void SetMinRating(string? value) =>
        MinRating = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 0, 5) : 0;

    /// <summary>絞り込みの色ラベルを入れる・外す（value は "red" など）。</summary>
    [RelayCommand]
    private void ToggleColorFilter(string? value)
    {
        if (value is null)
            return;
        var label = EnumText.Parse<ColorLabel>(value);
        if (!_colorFilter.Remove(label))
            _colorFilter.Add(label);
        OnFiltersChanged();
    }

    private void ClearRatingFilters()
    {
        _colorFilter.Clear();
        MinRating = 0;
    }

    private void NotifyRatingFilterState()
    {
        OnPropertyChanged(nameof(IsRatingFiltered));
        OnPropertyChanged(nameof(RatingFilterLabel));
        OnPropertyChanged(nameof(MinRatingKey));
        OnPropertyChanged(nameof(IsColorFilterRed));
        OnPropertyChanged(nameof(IsColorFilterOrange));
        OnPropertyChanged(nameof(IsColorFilterYellow));
        OnPropertyChanged(nameof(IsColorFilterGreen));
        OnPropertyChanged(nameof(IsColorFilterBlue));
        OnPropertyChanged(nameof(IsColorFilterPurple));
        OnPropertyChanged(nameof(IsColorFilterGray));
    }

    /// <summary>右クリックの「評価」と Ctrl+0〜5。value は "0"（外す）〜"5"。複数選択中は選んだ作品すべて。</summary>
    [RelayCommand]
    private async Task SetRatingAsync(string? value)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rating) || TargetsOf(null) is not { Count: > 0 } targets)
            return;
        rating = Math.Clamp(rating, 0, 5);
        var works = targets.Select(t => t.Work).ToList();
        await Task.Run(() => _library.SetRating(works, rating));
        var label = targets.Count > 1 ? $"{targets.Count:N0} 件" : $"「{targets[0].Title}」";
        StatusText = rating > 0 ? $"{label}を★{rating}にしました" : $"{label}の評価を外しました";
        await RefreshWorksAsync(works.Select(w => w.Id).ToHashSet());
    }

    /// <summary>右クリックの「色ラベル」。value は "none"（外す）・"red" など。複数選択中は選んだ作品すべて。</summary>
    [RelayCommand]
    private async Task SetColorLabelAsync(string? value)
    {
        if (value is null || TargetsOf(null) is not { Count: > 0 } targets)
            return;
        var color = EnumText.Parse<ColorLabel>(value);
        var works = targets.Select(t => t.Work).ToList();
        await Task.Run(() => _library.SetColorLabel(works, color));
        var label = targets.Count > 1 ? $"{targets.Count:N0} 件" : $"「{targets[0].Title}」";
        StatusText = color != ColorLabel.None
            ? $"{label}に色ラベル「{ColorLabelVisuals.NameOf(color)}」を付けました"
            : $"{label}の色ラベルを外しました";
        await RefreshWorksAsync(works.Select(w => w.Id).ToHashSet());
    }
}
