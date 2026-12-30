namespace MediaShelf.App.Collect;

/// <summary>
/// ページの、開いた元の場所。帯に「〇〇に戻る」を出すための記録（作者別などの画面から開いたときは <see cref="CollectView"/> が、
/// ほかのサイトのリンクから開いたときは <see cref="SitePage"/> が持つ）。上の段の「戻る」はサイトの中だけを戻り、元の画面へは移らない（2026-12-30 ユーザー希望）。
/// </summary>
public sealed class ReturnPoint
{
    Action? onReturn;

    /// <summary>戻り先があるか（「〇〇に戻る」ボタンを出す）。</summary>
    public bool Armed => onReturn != null;

    /// <summary>戻り先の名前（ボタンの文字に使う）。</summary>
    public string Label { get; private set; } = "";

    /// <summary>戻り先が変わったとき（ボタンの表示を変えるため）。</summary>
    public event Action? Changed;

    /// <summary>これから開くページの戻り先を決める（ページを開く前に呼ぶ）。</summary>
    public void Arm(string label, Action onReturn)
    {
        this.onReturn = onReturn;
        Label = label;
        Changed?.Invoke();
    }

    /// <summary>戻り先を忘れる（ほかの方法でページを開いたときや、画面を離れたとき）。</summary>
    public void Clear()
    {
        if (onReturn is null) return;
        onReturn = null;
        Changed?.Invoke();
    }

    /// <summary>「〇〇に戻る」ボタンを押したとき。どのページにいても元の画面に戻す。</summary>
    public void ReturnNow()
    {
        var back = onReturn;
        Clear();
        back?.Invoke();
    }
}
