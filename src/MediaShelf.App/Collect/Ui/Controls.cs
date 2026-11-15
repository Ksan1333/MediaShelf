using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;

namespace MediaShelf.App.Collect.Ui;

// MediaPick の画面で使っていた WPF-UI の部品の代わり（統合の段階3。2026-11-11）。
// 移した画面のコードをそのまま使えるよう、同じ名前・同じプロパティにする。見た目は MediaShelf のテーマ（CollectTheme.xaml）。

/// <summary>ボタンの見え方。</summary>
public enum ControlAppearance { Primary, Secondary, Transparent, Caution, Danger, Info, Success, Light, Dark }

/// <summary>InfoBar の種類。</summary>
public enum InfoBarSeverity { Informational, Success, Warning, Error }

/// <summary>移した画面で使うアイコン。Segoe Fluent Icons の文字に置き換えて描く。</summary>
public enum SymbolRegular
{
    Empty,
    Add24, ArrowClockwise24, ArrowDownload16, ArrowDownload24, ArrowHookUpLeft24, ArrowLeft24, ArrowRepeatAll24, ArrowRight24,
    ArrowSync16, ArrowSync24, ArrowUndo16, Broom24, CheckboxChecked24, CheckboxUnchecked24, Checkmark16, Checkmark24, CheckmarkCircle24, ChevronLeft24,
    ChevronRight24, ClipboardPaste24, Delete24, Dismiss16, Dismiss24, Document24, DocumentArrowUp20, DocumentSearch24,
    DocumentTable24, ErrorCircle24, Folder24, FolderOpen24, Globe24, Grid24, History24, Home24, Image24, LockClosed16, Open16,
    Open24, Pause24, PersonAdd24, Play24, SearchVisual24, TextBulletListLtr24, VideoClip24, Link24, Rename24, Settings24,
    // アーティストの画面（段階4）
    Star24, StarFilled24, Edit24, Search24, PersonSync24, People24,
}

/// <summary>アイコン（Segoe Fluent Icons の 1 文字）。</summary>
public class SymbolIcon : TextBlock
{
    public static readonly DependencyProperty SymbolProperty = DependencyProperty.Register(nameof(Symbol), typeof(SymbolRegular), typeof(SymbolIcon),
        new PropertyMetadata(SymbolRegular.Empty, (d, _) => ((SymbolIcon)d).Text = GlyphOf(((SymbolIcon)d).Symbol)));

    public SymbolIcon()
    {
        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        FontSize = 15;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Center;
    }

    public SymbolIcon(SymbolRegular symbol) : this() => Symbol = symbol;

    public SymbolRegular Symbol
    {
        get => (SymbolRegular)GetValue(SymbolProperty);
        set => SetValue(SymbolProperty, value);
    }

    /// <summary>アイコンの文字。</summary>
    public static string GlyphOf(SymbolRegular symbol) => symbol switch
    {
        SymbolRegular.Add24 => "",
        SymbolRegular.ArrowClockwise24 => "",
        SymbolRegular.ArrowDownload16 or SymbolRegular.ArrowDownload24 => "",
        SymbolRegular.ArrowHookUpLeft24 => "",
        SymbolRegular.ArrowLeft24 => "",
        SymbolRegular.ArrowRight24 => "",
        SymbolRegular.ArrowRepeatAll24 => "",
        SymbolRegular.ArrowSync16 or SymbolRegular.ArrowSync24 => "",
        SymbolRegular.Broom24 => "",
        SymbolRegular.CheckboxChecked24 => "",
        SymbolRegular.CheckboxUnchecked24 => "",
        SymbolRegular.Checkmark16 or SymbolRegular.Checkmark24 => "",
        SymbolRegular.ArrowUndo16 => "",
        SymbolRegular.CheckmarkCircle24 => "",
        SymbolRegular.ChevronLeft24 => "",
        SymbolRegular.ChevronRight24 => "",
        SymbolRegular.ClipboardPaste24 => "",
        SymbolRegular.Delete24 => "",
        SymbolRegular.Dismiss16 or SymbolRegular.Dismiss24 => "",
        SymbolRegular.Document24 => "",
        SymbolRegular.DocumentArrowUp20 => "",
        SymbolRegular.DocumentSearch24 => "",
        SymbolRegular.DocumentTable24 => "",
        SymbolRegular.ErrorCircle24 => "",
        SymbolRegular.Folder24 => "",
        SymbolRegular.FolderOpen24 => "",
        SymbolRegular.Globe24 => "",
        SymbolRegular.Grid24 => "",
        SymbolRegular.History24 => "",
        SymbolRegular.Home24 => "",
        SymbolRegular.Image24 => "",
        SymbolRegular.LockClosed16 => "",
        SymbolRegular.Open16 or SymbolRegular.Open24 => "",
        SymbolRegular.Pause24 => "",
        SymbolRegular.PersonAdd24 => "",
        SymbolRegular.Play24 => "",
        SymbolRegular.SearchVisual24 => "",
        SymbolRegular.TextBulletListLtr24 => "",
        SymbolRegular.VideoClip24 => "",
        SymbolRegular.Link24 => "",
        SymbolRegular.Rename24 => "",
        SymbolRegular.Settings24 => "",
        SymbolRegular.Star24 => "",
        SymbolRegular.StarFilled24 => "",
        SymbolRegular.Edit24 => "",
        SymbolRegular.Search24 => "",
        SymbolRegular.PersonSync24 => "",
        SymbolRegular.People24 => "",
        _ => "",
    };
}

/// <summary>XAML の「{ui:SymbolIcon Folder24}」。</summary>
[MarkupExtensionReturnType(typeof(SymbolIcon))]
public sealed class SymbolIconExtension : MarkupExtension
{
    public SymbolIconExtension() { }

    public SymbolIconExtension(SymbolRegular symbol) => Symbol = symbol;

    [ConstructorArgument("symbol")]
    public SymbolRegular Symbol { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider) => new SymbolIcon(Symbol);
}

/// <summary>アイコンと文字のボタン。Appearance で主操作（青）・ふつう（灰）・枠なし・注意（黄）を選ぶ。</summary>
public class Button : System.Windows.Controls.Button
{
    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(nameof(Icon), typeof(object), typeof(Button));

    public static readonly DependencyProperty AppearanceProperty = DependencyProperty.Register(nameof(Appearance), typeof(ControlAppearance), typeof(Button),
        new PropertyMetadata(ControlAppearance.Secondary));

    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(nameof(CornerRadius), typeof(CornerRadius), typeof(Button),
        new PropertyMetadata(new CornerRadius(16)));


    public object? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public ControlAppearance Appearance
    {
        get => (ControlAppearance)GetValue(AppearanceProperty);
        set => SetValue(AppearanceProperty, value);
    }

    public CornerRadius CornerRadius
    {
        get => (CornerRadius)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }
}

/// <summary>案内の文字（PlaceholderText）が出せる入力欄。</summary>
public class TextBox : System.Windows.Controls.TextBox
{
    public static readonly DependencyProperty PlaceholderTextProperty = DependencyProperty.Register(nameof(PlaceholderText), typeof(string), typeof(TextBox));

    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(nameof(Icon), typeof(object), typeof(TextBox));

    public static readonly DependencyProperty ClearButtonEnabledProperty = DependencyProperty.Register(nameof(ClearButtonEnabled), typeof(bool), typeof(TextBox));


    public string? PlaceholderText
    {
        get => (string?)GetValue(PlaceholderTextProperty);
        set => SetValue(PlaceholderTextProperty, value);
    }

    public object? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public bool ClearButtonEnabled
    {
        get => (bool)GetValue(ClearButtonEnabledProperty);
        set => SetValue(ClearButtonEnabledProperty, value);
    }
}

/// <summary>伏せ字の入力欄（YouTube の API キー）。中身は <see cref="Password"/>。</summary>
public class PasswordBox : TextBox
{

    public string Password
    {
        get => Text;
        set => Text = value;
    }
}

/// <summary>オン・オフのスイッチ。</summary>
public class ToggleSwitch : CheckBox
{
}

/// <summary>回る進み具合（終わりの分からない処理）。</summary>
public class ProgressRing : ProgressBar
{
}

/// <summary>結果を知らせる帯（題・文・種類）。IsOpen で出し入れし、IsClosable なら × で閉じられる。</summary>
public class InfoBar : ContentControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(InfoBar));

    public static readonly DependencyProperty MessageProperty = DependencyProperty.Register(nameof(Message), typeof(string), typeof(InfoBar));

    public static readonly DependencyProperty SeverityProperty = DependencyProperty.Register(nameof(Severity), typeof(InfoBarSeverity), typeof(InfoBar),
        new PropertyMetadata(InfoBarSeverity.Informational));

    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(nameof(IsOpen), typeof(bool), typeof(InfoBar),
        new PropertyMetadata(false, (d, e) => ((InfoBar)d).Visibility = (bool)e.NewValue ? Visibility.Visible : Visibility.Collapsed));

    public static readonly DependencyProperty IsClosableProperty = DependencyProperty.Register(nameof(IsClosable), typeof(bool), typeof(InfoBar),
        new PropertyMetadata(true));


    public InfoBar() => Visibility = Visibility.Collapsed;

    public string? Title { get => (string?)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    public string? Message { get => (string?)GetValue(MessageProperty); set => SetValue(MessageProperty, value); }

    public InfoBarSeverity Severity { get => (InfoBarSeverity)GetValue(SeverityProperty); set => SetValue(SeverityProperty, value); }

    public bool IsOpen { get => (bool)GetValue(IsOpenProperty); set => SetValue(IsOpenProperty, value); }

    public bool IsClosable { get => (bool)GetValue(IsClosableProperty); set => SetValue(IsClosableProperty, value); }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_Close") is System.Windows.Controls.Button close)
            close.Click += (_, _) => IsOpen = false;
    }
}
