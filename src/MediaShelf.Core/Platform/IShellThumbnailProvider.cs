namespace MediaShelf.Core.Platform;

/// <summary>32bpp BGRA（アルファ乗算済み）の画素列。</summary>
public sealed record RawImage(int Width, int Height, byte[] Pixels);

/// <summary>Windows のサムネイル・アイコンを取得する。ファイルは実行しない。失敗時は null。</summary>
public interface IShellThumbnailProvider
{
    RawImage? GetThumbnail(string fullPath, int size, bool iconOnly);
}
