using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-12: メディアの設定は行の下にその場で開く（前は窓）。テストでは偽の IDialogService.EditMedia を中身の代わりにして、
/// 画面と同じく BeginMediaEdit → 保存なら ApplyMediaEditAsync を呼ぶ。
/// </summary>
internal static class MediaEditing
{
    public static async Task EditAsync(ShellViewModel shell, IDialogService dialogs, MediaRow row)
    {
        if (shell.BeginMediaEdit(row) is not { } session)
            return;
        if (dialogs.EditMedia(session.Heading, session.Initial, session.Defaults, session.Validate, session.Options) is { } request)
            await shell.ApplyMediaEditAsync(session, request);
    }
}
