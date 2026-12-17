using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Themes;

namespace MediaShelf.App.ViewModels;

/// <summary>設定の「画面の色」（テーマ・色の組・背景の画像）。選ぶと、開いている画面の色がその場で替わる。</summary>
public sealed partial class ShellViewModel
{
    private static Look Look => Palette.Chosen;

    public AppTheme Theme => Look.Theme;

    public string SkinId => Look.Skin;

    public IReadOnlyList<Skin> Skins => Skin.All;

    public bool HasBackgroundPicture => Look.Picture is not null;

    public PictureStrength BackgroundStrength => Look.Strength;

    [RelayCommand]
    private void SetTheme(AppTheme theme) => ChangeLook(Look with { Theme = theme });

    [RelayCommand]
    private void SetSkin(string? id) => ChangeLook(Look with { Skin = Skin.Of(id).Id });

    [RelayCommand(CanExecute = nameof(HasBackgroundPicture))]
    private void SetBackgroundStrength(PictureStrength strength) => ChangeLook(Look with { Strength = strength });

    /// <summary>背景にする画像を選ぶ。選んだ画像は小さくしてデータのフォルダーに写すので、元を動かしても消えない。</summary>
    [RelayCommand]
    private async Task PickBackgroundPictureAsync()
    {
        if (_dataDirectory is not { } folder || _dialogs.SelectPicture("窓の背景にする画像を選ぶ") is not { } path)
            return;
        string? made;
        try
        {
            made = await Task.Run(() => BackgroundPicture.Import(path, folder));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            StatusText = $"この画像は背景にできません（{e.Message}）";
            return;
        }
        var before = Look.Picture;
        ChangeLook(Look with { Picture = made });
        BackgroundPicture.Remove(folder, before);
    }

    [RelayCommand(CanExecute = nameof(HasBackgroundPicture))]
    private void ClearBackgroundPicture()
    {
        var before = Look.Picture;
        ChangeLook(Look with { Picture = null });
        if (_dataDirectory is { } folder)
            BackgroundPicture.Remove(folder, before);
    }

    private void ChangeLook(Look look)
    {
        if (look == Look)
            return;
        Palette.Change(look);
        OnPropertyChanged(nameof(Theme));
        OnPropertyChanged(nameof(SkinId));
        OnPropertyChanged(nameof(HasBackgroundPicture));
        OnPropertyChanged(nameof(BackgroundStrength));
        SetBackgroundStrengthCommand.NotifyCanExecuteChanged();
        ClearBackgroundPictureCommand.NotifyCanExecuteChanged();
        SaveSettings();
    }
}
