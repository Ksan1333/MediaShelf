namespace MediaShelf.App.ViewModels;

// バックアップの画面の読み込み。自動バックアップは 2026-11-10 にユーザー決定でなくした（ShellViewModel.Mirror.cs の完全バックアップだけが残る）。
public sealed partial class ShellViewModel
{
    private bool _backupRunning;

    /// <summary>バックアップの画面（v0.79.0。前の整理の画面のバックアップと中断した操作）。</summary>
    public bool IsBackupPage => SelectedNav?.IsBackup == true;

    /// <summary>バックアップの画面を開いたときに読む。</summary>
    private async Task LoadBackupsAsync()
    {
        // あとから始めた読み込みが先に済んだら、古い結果では上書きしない
        var load = Interlocked.Increment(ref _backupsLoad);
        var mirrors = await Task.Run(ReadMirrors);
        if (load == Volatile.Read(ref _backupsLoad))
            FillMirrors(mirrors);
    }

    private int _backupsLoad;

    /// <summary>同期で読む（画面書き出し・テスト用）。</summary>
    public void LoadBackups()
    {
        Interlocked.Increment(ref _backupsLoad);
        FillMirrors(ReadMirrors());
    }

    /// <summary>確認の画面に出す、1 つの種類の行の上限（多いと読めないので、残りは件数だけ）。</summary>
    private const int SyncListLimit = 40;

    private static void AddLines(List<string> details, IEnumerable<string> lines)
    {
        var list = lines.ToList();
        details.AddRange(list.Take(SyncListLimit));
        if (list.Count > SyncListLimit)
            details.Add($"　… ほか {list.Count - SyncListLimit:N0} 件");
    }
}
