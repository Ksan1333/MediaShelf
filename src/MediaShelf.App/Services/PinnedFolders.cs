using MediaShelf.Platform;

namespace MediaShelf.App.Services;

/// <summary>サイドバーの「お気に入り」の元（エクスプローラーのピン留め）。テスト・見本の画面では架空のもの。</summary>
public interface IPinnedFolders
{
    /// <summary>読む（裏のスレッドで呼ぶ）。読めなければ null。</summary>
    IReadOnlyList<PinnedFolder>? Read();

    /// <summary>付ける・外す（裏のスレッドで呼ぶ）。できたら true。</summary>
    bool Set(string path, bool pinned);
}

public sealed class ExplorerPinnedFolders : IPinnedFolders
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public IReadOnlyList<PinnedFolder>? Read() => QuickAccess.Read(Timeout);

    public bool Set(string path, bool pinned) => QuickAccess.Set(path, pinned, Timeout);
}
