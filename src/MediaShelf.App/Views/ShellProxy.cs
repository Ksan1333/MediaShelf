using System.Windows;

namespace MediaShelf.App.Views;

/// <summary>
/// 画面全体の ViewModel（ShellView の DataContext）を資源から渡す中継（v1.4.2。2026-11-07 ユーザー「画面の要素の表示が遅い」）。
/// カードのテンプレートで {Binding DataContext.X, RelativeSource={RelativeSource AncestorType=UserControl}} とすると、
/// カードを並べるたびに束ねごとに見た目の木を上へたどっていた（グループのカード 40 枚で約 80ms）。
/// 資源に置いた Freezable は持ち主の DataContext を受け継ぐので、{Binding Data.X, Source={StaticResource Shell}} で木をたどらずに読める。
/// </summary>
public sealed class ShellProxy : Freezable
{
    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(
        nameof(Data), typeof(object), typeof(ShellProxy), new PropertyMetadata(null));

    public object? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    protected override Freezable CreateInstanceCore() => new ShellProxy();
}
