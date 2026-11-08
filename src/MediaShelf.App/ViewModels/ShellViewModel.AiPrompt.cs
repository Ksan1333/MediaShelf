using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Reading;

namespace MediaShelf.App.ViewModels;

// AI 生成画像のプロンプトを読む（v0.56.0。設計 §4・D11。メディアの「AI 生成画像のプロンプトを読む」にチェックしたときだけ）
public sealed partial class ShellViewModel
{
    /// <summary>
    /// プロンプトを読める作品か: PNG の 1 枚の作品で、「AI 生成画像のプロンプトを読む」にチェックしたメディアに入っているもの。
    /// </summary>
    public bool CanShowAiPrompt(WorkSummary work) =>
        work.Unit == WorkUnit.File && AiPromptReader.CanRead(work.SourcePath)
        && _matchers.Any(m => m.Media.ReadAiPrompt && m.Contains(work));

    /// <summary>右クリックの「AI 生成の情報を見る…」を出すか（作品 1 つを選んでいて、読める作品のとき）。</summary>
    public bool CanShowAiPromptMenu => TargetsOf(null) is [{ } only] && CanShowAiPrompt(only.Work);

    /// <summary>ビューアの帯の「プロンプト」を出すか（見ている作品が読める作品のとき）。</summary>
    public bool CanShowActionAiPrompt => ActionSingle is { } row && CanShowAiPrompt(row.Work);

    /// <summary>作品の生成情報（プロンプト・ネガティブ・設定）を読んで画面に出す。ファイルは読むだけで変えない。</summary>
    [RelayCommand]
    private async Task ShowAiPromptAsync(WorkRow? row)
    {
        if (!TryResolvePath(ref row, out var path))
            return;
        AiPromptInfo? info;
        try
        {
            info = await Task.Run(() => AiPromptReader.Read(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = $"「{row.Title}」を読めませんでした: {ex.Message}";
            return;
        }
        if (info is null)
        {
            StatusText = $"「{row.Title}」には AI 生成の情報（プロンプト）が見つかりませんでした";
            return;
        }
        _dialogs.ShowAiPrompt($"「{row.Title}」の生成の情報", info, text => _clipboard.SetText(text));
    }
}
