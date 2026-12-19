namespace MediaShelf.Core.Catalog;

/// <summary>条件で作るコレクションの条件。どれも空なら絞らない。中は、どれか 1 つに合えばよい（タグだけは、すべて付いているもの）。</summary>
public sealed record CollectionRule(
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> MediaIds,
    IReadOnlyList<string> Authors,
    DateOnly? From = null,
    DateOnly? To = null,
    int MinRating = 0,
    IReadOnlyList<string>? AgeRatings = null);

/// <summary>コレクション（目的でまとめたもの）。Rule が null なら手で作ったもの。</summary>
public sealed record CollectionSummary(
    string Id, string Name, string Description, string? Cover, DateOnly? From, DateOnly? To, CollectionRule? Rule, bool IsLocked, int Count, DateTime UsedUtc);

/// <summary>中身の 1 つ。作品（WorkId）か、ライブラリの外のファイル（VolumeGuid と Path）。</summary>
public sealed record CollectionItem(string Id, string CollectionId, string? WorkId, string? VolumeGuid, string? Path, int Position, string Note, DateTime AddedUtc);

/// <summary>見た記録の種類。</summary>
public enum ViewKind { Read, Watch, Listen, Play }

/// <param name="Pages">見たページ数（本だけ）。</param>
/// <param name="Finished">最後のページまで行った。</param>
/// <param name="Phone">スマホで見た。</param>
public sealed record ViewEvent(string WorkId, DateTime StartedUtc, int Seconds, ViewKind Kind, int Pages = 0, bool Finished = false, bool Phone = false);

/// <summary>開いたことのある作品（続きからの位置と、最後に開いた日時）。Finished は、最後に読んだときに最後のページまで行った。</summary>
public sealed record OpenedWork(string WorkId, int? Page, long? PositionMs, DateTime OpenedUtc, bool Finished = false);
