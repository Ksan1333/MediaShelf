using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.Views;

/// <summary>
/// タグの編集。1 作品なら付けているタグを、複数の作品なら全部に付いているタグと一部に付いているタグを分けて出す。
/// </summary>
public partial class TagDialog : Window
{
    private const int SuggestionLimit = 30;
    private readonly ObservableCollection<string> _tags;
    private readonly ObservableCollection<string> _partial;
    private readonly IReadOnlyList<string> _candidates;
    private readonly IReadOnlyList<TagCount> _existing;

    public TagDialog(TagEditRequest request)
    {
        InitializeComponent();
        Heading.Text = request.Heading;
        _tags = new ObservableCollection<string>(request.Common);
        _partial = new ObservableCollection<string>(request.Partial);
        _candidates = request.Candidates;
        _existing = request.Existing;
        if (request.Partial.Count > 0)
            CurrentHeading.Text = "選んだ作品すべてに付いているタグ";
        CurrentList.ItemsSource = _tags;
        PartialList.ItemsSource = _partial;
        _tags.CollectionChanged += (_, _) => Refresh();
        _partial.CollectionChanged += (_, _) => Refresh();
        Refresh();
        Loaded += (_, _) => InputBox.Focus();
    }

    /// <summary>保存したときの結果（全部に付けるタグと、一部の作品に残すタグ）。</summary>
    public TagEditResult Result => new(_tags.ToList(), _partial.ToList());

    /// <summary>入力欄の文字列を追加する（区切りで複数）。使えない名前があれば追加せずに理由を出す。</summary>
    public bool AddInput(string input)
    {
        var names = TagNames.Split(input);
        foreach (var name in names)
        {
            if (TagNames.Validate(name) is { } error)
            {
                ShowError($"「{name}」: {error}");
                return false;
            }
        }
        foreach (var name in names)
            Add(name);
        ShowError(null);
        return true;
    }

    private void Add(string name)
    {
        var key = TagNames.Key(name);
        // 一部に付いていたタグは、全部に付けるタグへ移す
        foreach (var partial in _partial.Where(p => TagNames.Key(p) == key).ToList())
            _partial.Remove(partial);
        if (_tags.All(t => TagNames.Key(t) != key))
            _tags.Add(TagNames.Clean(name));
    }

    private void Refresh()
    {
        NoTags.Visibility = _tags.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PartialPanel.Visibility = _partial.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var have = _tags.Concat(_partial).Select(TagNames.Key).ToHashSet();
        var candidates = _candidates.Where(c => !have.Contains(TagNames.Key(c))).Distinct().ToList();
        CandidateList.ItemsSource = candidates;
        CandidatePanel.Visibility = candidates.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // 入力中は、入力を含む既存のタグを出す（表記の揺れも同じに扱う）
        var typed = TagNames.Key(InputBox.Text);
        var suggestions = _existing
            .Where(t => !have.Contains(TagNames.Key(t.Name)) && (typed.Length == 0 || TagNames.Key(t.Name).Contains(typed, StringComparison.Ordinal)))
            .Take(SuggestionLimit)
            .ToList();
        SuggestionList.ItemsSource = suggestions;
        SuggestionHeading.Text = typed.Length == 0 ? "よく使うタグ（クリックで追加）" : "入力に合うタグ（クリックで追加）";
        SuggestionPanel.Visibility = suggestions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowError(string? error)
    {
        ErrorText.Text = error ?? "";
        ErrorText.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnInputChanged(object sender, TextChangedEventArgs e) => Refresh();

    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        if (e.IsRepeat)
            return; // 足して空になった欄で、押し続けた Enter が窓を閉じないようにする
        // 入力があれば追加（ダイアログは閉じない）。空なら保存
        if (InputBox.Text.Trim().Length > 0)
        {
            if (AddInput(InputBox.Text))
                InputBox.Clear();
        }
        else
        {
            DialogResult = true;
        }
    }

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        if (AddInput(InputBox.Text))
            InputBox.Clear();
        InputBox.Focus();
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is string name)
            _tags.Remove(name);
    }

    private void OnPromote(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is string name)
            Add(name);
    }

    private void OnRemovePartial(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is string name)
            _partial.Remove(name);
    }

    private void OnSuggestion(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is string name)
            Add(name);
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        // 入力欄に残っている文字も保存する
        if (InputBox.Text.Trim().Length > 0 && !AddInput(InputBox.Text))
            return;
        DialogResult = true;
    }
}
