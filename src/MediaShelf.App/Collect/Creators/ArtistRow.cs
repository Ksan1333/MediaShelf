using System.Windows;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect.Creators;

/// <summary>まだ登録していない人の、保存の記録から分かったアカウントと、保存した回数。</summary>
internal sealed record FoundAccount(string Source, string AccountId, int SavedCount, DateTimeOffset LastSavedAt);

/// <summary>
/// 作者別の 1 人。集めるに登録した作者と、ライブラリの「作者^名前」のフォルダーを名前でつないだもの（<see cref="ArtistLinks"/>）。
/// 保存先の「@tmp\名前」のフォルダーの、まだ登録していない人も同じ形で並べる（<see cref="ShellViewModel.IsTmpAuthorKey"/>）。
/// </summary>
internal sealed class ArtistRow(Artist artist, AuthorItem? local, FoundAccount? found = null) : CreatorFace(artist.Creator ?? Placeholder(artist.Name))
{
    public Artist Artist { get; } = artist;

    /// <summary>手元の作品（なければ null）。</summary>
    public AuthorItem? Local { get; } = local;

    /// <summary>保存の記録から分かったアカウント（登録した作者と、記録のない人は null）。</summary>
    public FoundAccount? Found { get; } = found;

    public string Key => Artist.Key;
    public string Name => Artist.Name;

    /// <summary>集めるに登録した作者（フォルダーだけの人は null）。</summary>
    public CreatorSummary? Data => Artist.Creator;

    public bool IsRegistered => Data is not null;
    public bool IsFavorite => Data?.Favorite == true;
    public int LocalCount => Local?.Count ?? 0;

    /// <summary>何度も保存しているのに、まだ登録していない人。</summary>
    public bool IsOftenSaved => !IsRegistered && Found is { SavedCount: >= CreatorBook.OftenSaved };

    /// <summary>名前の下の文（「画像 118・漫画 40」「7回保存・12月10日」）。</summary>
    public string SubText =>
        IsOftenSaved ? $"{Found!.SavedCount:N0}回保存・{DayText(Found.LastSavedAt.LocalDateTime)}"
        : Local is { } local ? local.MediaText
        : Data is { Accounts.Count: > 0 } c ? string.Join("・", c.Accounts.Select(a => CreatorAccounts.SiteName(a.Source)).Distinct())
        : "アカウントなし";

    /// <summary>サイドバーの一覧の、名前の下の文。幅が狭いので、メディアが 2 つ以上ある人は作品の数だけ（途中で切れると、後ろの件数が見えない）。</summary>
    public string ShortText => IsOftenSaved ? $"{Found!.SavedCount:N0}回保存" : Local is { Media.Count: > 1 } ? $"{LocalCount:N0}作品" : SubText;

    /// <summary>乗せたときの説明（名前・メディアごとの件数・最後に届いた日・タグなど）。</summary>
    public string Tip => CreatorTile.TipOf(this);

    /// <summary>登録してあるサイト（アカウントの順。同じサイトは 1 つ）。未登録の人は、保存の記録のサイト。</summary>
    public IReadOnlyList<string> Sites { get; } = found is not null ? [found.Source] : [.. (artist.Creator?.Accounts ?? []).Select(a => a.Source).Distinct()];

    /// <summary>最後に届いた日時（UTC。保存の記録と、手元の作品の新しいほう。分からなければ null）。</summary>
    public DateTime? LastArrived
    {
        get
        {
            var saved = (Data?.LastSavedAt ?? Found?.LastSavedAt)?.UtcDateTime;
            var local = Local is { LastArrived: var at } && at != default ? at : (DateTime?)null;
            return saved is null || local > saved ? local : saved;
        }
    }

    /// <summary>最後に見た日時（UTC。作者のページを開いた・作品を開いた。記録がなければ null）。</summary>
    public DateTime? SeenAt { get; internal set; }

    /// <summary>最後に動いた日時（作品が届いた・見た。分からなければ null）。</summary>
    public DateTime? ActiveAt => SeenAt is null || LastArrived > SeenAt ? LastArrived : SeenAt;

    /// <summary>「12月14日」（去年までは年も）。</summary>
    public static string DayText(DateTime local) => local.ToString(local.Year == DateTime.Now.Year ? "M月d日" : "yyyy年M月d日");

    /// <summary>カードの絵（手元の新しい作品。多くて 3 つ）。</summary>
    public IReadOnlyList<WorkRow> Covers => Local?.Covers ?? [];

    // サイドバーの一覧で使う
    public Visibility FavoriteVisibility => IsFavorite ? Visibility.Visible : Visibility.Collapsed;

    private static CreatorSummary Placeholder(string name) => new(0, name, null, null, false, [], [], 0, 0, DateTimeOffset.MinValue);
}
