namespace MediaShelf.Core.Model;

/// <summary>巻を 1 つずつの zip で入れた作品のフォルダー（ADR 0024）の目印。走査（Scanning）とまとめる処理（Organizing）の両方が見る。</summary>
public static class VolumeFolder
{
    /// <summary>フォルダーの中に置く隠しファイルの名前。</summary>
    public const string MarkerName = ".mediashelf-volumes";
}
