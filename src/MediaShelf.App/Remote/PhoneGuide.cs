using System.IO;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Remote.Shelf;

namespace MediaShelf.App.Remote;

/// <summary>PC が保存したお役立ち情報のファイルを、スマホから見るサーバーに渡す（サイトへは読みに行かない）。</summary>
internal sealed class PhoneGuide(string dataFolder) : IEventGuide
{
    private readonly EventGuideFiles _files = new(ShellViewModel.EventGuideFolder(dataFolder));

    public byte[]? Index() => _files.Load().Pages.Count > 0 ? Read(_files.IndexPath) : null;

    public byte[]? Page(string slug) => _files.PagePath(slug) is { } path ? Read(path) : null;

    public string? PictureFile(string name) => _files.PicturePath(name) is { } path && File.Exists(path) ? path : null;

    private static byte[]? Read(string path)
    {
        try { return File.Exists(path) ? File.ReadAllBytes(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; } // PC が書き換えている途中
    }
}
