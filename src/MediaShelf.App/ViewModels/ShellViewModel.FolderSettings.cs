using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Games;
using MediaShelf.Playback;

namespace MediaShelf.App.ViewModels;

/// <summary>年齢区分とフォルダーの設定（§5.1 / §5.9）。</summary>
public sealed partial class ShellViewModel
{
    // ---- 年齢区分・フォルダー設定（§5.1 / §5.9） ----

    /// <summary>右クリックの「年齢区分」。value は inherit（フォルダーに従う）/ unrated / general / r15 / r18。対象は右クリックで選んだ作品。</summary>
    [RelayCommand]
    private async Task SetWorkAgeRatingAsync(string? value)
    {
        if (value is null || TargetsOf(null) is not { Count: > 0 } targets)
            return;
        AgeRating? rating = value == "inherit" ? null : EnumText.Parse<AgeRating>(value);
        var works = targets.Select(t => t.Work).ToList();
        await Task.Run(() => _library.SetWorkAgeRatings(works, rating));
        var label = targets.Count > 1 ? $"{targets.Count:N0} 件" : $"「{targets[0].Title}」";
        StatusText = rating is { } r
            ? $"{label}の年齢区分を{AgeLabels.For(r)}にしました"
            : $"{label}の年齢区分を、フォルダーの設定に従うようにしました";
        await RefreshWorksAsync(works.Select(w => w.Id).ToHashSet());
    }

    /// <summary>フォルダーの右クリックの「扱い」。value は inherit（親に従う）/ organize（整理対象）/ keep（保管）。</summary>
    [RelayCommand]
    private Task SetFolderHandlingAsync(string? value) => value is null ? Task.CompletedTask
        : UpdateFolderSettingAsync(
            s => s with { Handling = value == "inherit" ? null : EnumText.Parse<FolderHandling>(value) },
            value switch { "keep" => "保管にしました（名前の変更・削除をしません）", "organize" => "整理対象にしました", _ => "扱いを親フォルダーに従うようにしました" });

    /// <summary>フォルダーの右クリックの「既定の年齢区分」。value は inherit / unrated / general / r15 / r18。</summary>
    [RelayCommand]
    private Task SetFolderAgeRatingAsync(string? value) => value is null ? Task.CompletedTask
        : UpdateFolderSettingAsync(
            s => s with { AgeRating = value == "inherit" ? null : EnumText.Parse<AgeRating>(value) },
            value == "inherit" ? "既定の年齢区分を親フォルダーに従うようにしました"
                : $"既定の年齢区分を{AgeLabels.For(EnumText.Parse<AgeRating>(value))}にしました（中の作品に受け継がれます）");

    /// <summary>
    /// フォルダーの右クリックの「音楽フォルダーにする / やめる」（v0.25.0）。中の音声を 1 曲ずつの作品にする（受け継ぐ）。
    /// 作品の分け方が変わるので、設定のあと走査して反映する（ファイルには触れない）。
    /// </summary>
    [RelayCommand]
    private async Task SetFolderMusicAsync(string? value)
    {
        if (value is null || IsScanning)
            return;
        var music = value == "on";
        if (SelectedItem is FolderItem { SettingLocation.RootId: { } musicRoot })
            MarkRescan([musicRoot]);
        await UpdateFolderSettingAsync(s => s with { IsMusic = music ? true : null },
            music ? "音楽フォルダーにしました（中の音声を 1 曲ずつの作品にします）" : "音楽フォルダーをやめました");
        var message = StatusText;
        await ScanAllCommand.ExecuteAsync(null);
        StatusText = $"{message}。走査して反映しました";
    }

    /// <summary>
    /// フォルダーの右クリックの「巻を 1 つの zip にまとめる」（2026-12-01。ADR 0015。2026-12-01 ユーザー希望「同じ種類だけど巻が違うものが別のrarとしてばらばらになっているが、
    /// 走査するたびに1つのファイルにまとめることは可能か？」）。付けたら、続けて走査してまとめる（元の書庫はごみ箱へ）。
    /// </summary>
    [RelayCommand]
    private async Task ToggleFolderMergeVolumesAsync()
    {
        if (IsScanning || SelectedItem is not FolderItem folder)
            return;
        var on = !folder.IsMergeVolumesOwn;
        if (on && !_dialogs.Confirm($"「{folder.Title}」の巻をフォルダーにまとめますか？",
                "走査のたびに、このフォルダーのすぐ下にある同じシリーズの書庫（例: 作品名_v01.rar・作品名_v02-03.rar）を、フォルダー「作品名」にまとめます（一覧では 1 つの作品になります）。",
                [
                    "1 巻を 1 つの zip にします（rar などは zip に詰め替えます。画像は作り直しません。名前が重なったら「(1)」を付けます）",
                    "詰め替えた巻は、読み直して確かめてから、元の書庫をごみ箱へ移します（ごみ箱に入らないシリーズはまとめません）",
                    "元の書庫の作品のタグ・続きから・しおりは、まとめた作品には引き継ぎません",
                    "前に 1 つの zip にまとめた漫画は、PC を使っていないときに 1 つずつフォルダーの形に変えます（タグ・続きからは残ります）",
                    "巻の名前の変更・削除は、ビューアのサイドバーの巻を右クリックしてできます",
                    "このあとすぐ走査してまとめます（大きいフォルダーは時間がかかります）",
                ], "まとめる"))
            return;
        await UpdateFolderSettingAsync(s => s with { MergeVolumes = on ? true : null },
            on ? "巻をフォルダーにまとめるようにしました" : "巻をまとめるのをやめました（まとめた漫画はそのままです）");
        if (!on)
            return;
        var message = StatusText;
        await ScanAllCommand.ExecuteAsync(null);
        StatusText = $"{message}。{StatusText}";
    }

    /// <summary>右クリックで選んだフォルダーに直接付けた設定を変える（DB は裏で書く）。</summary>
    private async Task UpdateFolderSettingAsync(Func<FolderSetting, FolderSetting> change, string message)
    {
        if (SelectedItem is not FolderItem { SettingLocation: { RootId: { } rootId } setting } folder)
            return;
        var path = setting.Path;
        await Task.Run(() =>
        {
            var own = _library.GetFolderPolicies().Own(rootId, path) ?? new FolderSetting(rootId, path, null, null);
            _library.SetFolderSetting(change(own));
        });
        StatusText = $"「{folder.Title}」: {message}";
        // 2026-11-17: そのフォルダーの作品とフォルダーの設定だけを読み直す（前はライブラリ全体を読み直していた）
        await MergeAsync(new WorksChange { Folders = [(rootId, [path])], Policies = true });
        SelectedItem = Items.OfType<FolderItem>().FirstOrDefault(f => f.Location == folder.Location);
    }
}
