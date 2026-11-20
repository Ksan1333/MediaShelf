using System.Windows;
using System.Windows.Media;
using MediaShelf.App.Services;

namespace MediaShelf.App.Views;

/// <summary>
/// 完全バックアップの確認（2026-11-20 ユーザー指摘「確認画面がわかりにくいので、移すとか写す（違い何？）とかを分かりやすく描いてほしい」）。
/// 組ごとに「バックアップ元 → バックアップ先」と、することごとの行を色と記号で出す。CanCancel が false なら「閉じる」だけ。
/// </summary>
public partial class MirrorConfirmDialog : Window
{
    public MirrorConfirmDialog(MirrorConfirmation confirmation)
    {
        InitializeComponent();
        Heading.Text = confirmation.Heading;
        Message.Text = confirmation.Message;
        PairList.ItemsSource = confirmation.Pairs.Select(p => new PairView(p, this)).ToList();
        OkButton.Content = confirmation.ConfirmText;
        if (!confirmation.CanCancel)
        {
            // 知らせるだけ: 「閉じる」だけを出し、Enter・Esc でも閉じる
            CancelButton.Visibility = Visibility.Collapsed;
            OkButton.IsDefault = true;
            OkButton.IsCancel = true;
        }
    }

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;

    /// <summary>することの記号（Segoe Fluent Icons）・丸の色・記号の色の資源の名前。</summary>
    internal static (string Glyph, string Fill, string GlyphBrush) LookOf(MirrorAction action) => action switch
    {
        MirrorAction.Copy => ("", "AccentBrush", "TextBrush"), // コピー
        MirrorAction.Move => ("", "SuccessBrush", "BgBrush"), // フォルダーへ移動
        MirrorAction.Replace => ("", "FolderBrush", "BgBrush"), // 入れ替え
        MirrorAction.Trash => ("", "DangerBrush", "TextBrush"), // ごみ箱
        MirrorAction.Folder => ("", "Accent2Brush", "BgBrush"), // 新しいフォルダー
        MirrorAction.Cleanup => ("", "Surface3Brush", "TextBrush"), // 消す
        MirrorAction.Unreadable => ("", "WarningBrush", "BgBrush"), // 注意
        _ => ("", "Surface3Brush", "TextBrush"), // そのまま（チェック）
    };

    /// <summary>画面に出す 1 組。</summary>
    private sealed class PairView(MirrorConfirmPair pair, FrameworkElement owner)
    {
        public string Source => pair.Source;

        public string Target => pair.Target;

        public string? Error => pair.Error is null ? null : $"行えません: {pair.Error}";

        public Visibility ErrorVisibility => pair.Error is null ? Visibility.Collapsed : Visibility.Visible;

        public IReadOnlyList<RowView> Rows { get; } = [.. pair.Rows.Select(r => new RowView(r, owner))];

        public IReadOnlyList<string> Warnings => pair.Warnings;

        public IReadOnlyList<string> Details => pair.Details;

        public string DetailsText => "1 件ずつ見る";

        public Visibility DetailsVisibility => pair.Details.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>画面に出す 1 行（色は資源から取る）。</summary>
    private sealed class RowView
    {
        public RowView(MirrorConfirmRow row, FrameworkElement owner)
        {
            var (glyph, fill, glyphBrush) = LookOf(row.Action);
            Glyph = glyph;
            Fill = (Brush)owner.FindResource(fill);
            GlyphBrush = (Brush)owner.FindResource(glyphBrush);
            // 「そのまま」は名前を控えめにする（何かをする行を目立たせる）
            LabelBrush = (Brush)owner.FindResource(row.Action is MirrorAction.Same ? "SubtleTextBrush" : "TextBrush");
            Label = row.Label;
            Count = row.Count;
            Amount = row.Amount;
            Explanation = row.Explanation;
        }

        public string Glyph { get; }

        public Brush Fill { get; }

        public Brush GlyphBrush { get; }

        public Brush LabelBrush { get; }

        public string Label { get; }

        public string Count { get; }

        public string? Amount { get; }

        public Visibility AmountVisibility => Amount is null ? Visibility.Collapsed : Visibility.Visible;

        public string Explanation { get; }
    }
}
