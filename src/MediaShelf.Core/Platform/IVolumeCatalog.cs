using System.Diagnostics.CodeAnalysis;

namespace MediaShelf.Core.Platform;

/// <summary>
/// ボリューム。VolumeId はドライブ文字ではなくボリューム GUID（小文字）で、文字が変わっても同じ値になる（§3）。
/// MountPath は現在のマウント先（例 <c>E:\</c>）。
/// </summary>
public sealed record VolumeInfo(string VolumeId, uint SerialNumber, string Label, string MountPath);

public interface IVolumeCatalog
{
    /// <summary>現在接続されているボリューム。</summary>
    IReadOnlyList<VolumeInfo> GetMountedVolumes();

    /// <summary>フルパスが属するボリュームと、マウント先からの相対パスを返す。</summary>
    bool TryLocate(string fullPath, [NotNullWhen(true)] out VolumeInfo? volume, out string relativePath);
}
