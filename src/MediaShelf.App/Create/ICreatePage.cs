using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Create;

/// <summary>作るの画面 1 つ。検索欄とアイコンは、窓の最上段とパンくずの右に置く（ほかの画面と同じ場所）。</summary>
public interface ICreatePage
{
    /// <summary>最上段に置く検索欄（なければ null）。</summary>
    TextBox? Search => null;

    /// <summary>パンくずの右に置くアイコン（なければ null）。</summary>
    FrameworkElement? Tools => null;

    /// <summary>画面に出した（前と変わったところを読み直す）。</summary>
    void OnShown();

    /// <summary>画面を離れた。</summary>
    void OnHidden() { }

    /// <summary>窓を閉じた。共有の部品（CreateHub）の知らせを受けるのをやめる。</summary>
    void Close() { }
}
