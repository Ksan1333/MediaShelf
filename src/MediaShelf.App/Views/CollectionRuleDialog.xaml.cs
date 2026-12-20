using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Views;

/// <summary>条件で作るコレクションの条件を決める。打つのが止まったら、合う作品の数を裏で数える。</summary>
public partial class CollectionRuleDialog : Window
{
    private const int HintLimit = 8;
    private static readonly (AgeRating Age, string Name)[] Ages = [(AgeRating.General, "全年齢"), (AgeRating.R15, "R15"), (AgeRating.R18, "R18"), (AgeRating.Unrated, "未設定")];

    private readonly CollectionRuleRequest _request;
    private readonly DispatcherTimer _later;
    private int _version;

    public CollectionRuleDialog(CollectionRuleRequest request)
    {
        _request = request;
        _later = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Recount(), Dispatcher) { IsEnabled = false };
        InitializeComponent();
        Heading.Text = request.Heading;
        var rule = request.Rule;
        foreach (var (id, name) in request.Media)
            MediaBoxes.Children.Add(Check(name, id, rule?.MediaIds.Contains(id) == true));
        foreach (var (age, name) in Ages)
            AgeBoxes.Children.Add(Check(name, age.ToString(), rule?.AgeRatings?.Contains(age.ToString(), StringComparer.OrdinalIgnoreCase) == true));
        NameBox.Text = request.Name;
        TagBox.Text = string.Join("、", rule?.Tags ?? []);
        AuthorBox.Text = string.Join("、", rule?.Authors ?? []);
        PeriodBox.Text = rule is null or { From: null, To: null } ? "" : $"{rule.From:yyyy/M/d} - {rule.To:yyyy/M/d}";
        OnChanged(this, null);
        Loaded += (_, _) => NameBox.Focus();
        Closed += (_, _) => _later.Stop();
    }

    public string CollectionName => NameBox.Text.Trim();

    public CollectionRule Rule { get; private set; } = new([], [], []);

    private CheckBox Check(string name, string id, bool on)
    {
        var box = new CheckBox { Content = name, Tag = id, IsChecked = on, Margin = new Thickness(0, 0, 16, 6) };
        box.Checked += OnChanged;
        box.Unchecked += OnChanged;
        return box;
    }

    private static List<string> Words(string text) =>
        [.. text.Split(['、', ',', '，'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase)];

    private static List<string> On(Panel boxes) => [.. boxes.Children.OfType<CheckBox>().Where(b => b.IsChecked == true).Select(b => (string)b.Tag)];

    private void OnChanged(object sender, RoutedEventArgs? e)
    {
        var periodOk = ShellViewModel.TryPeriod(PeriodBox.Text, out var period);
        var ages = On(AgeBoxes);
        Rule = new(Words(TagBox.Text), On(MediaBoxes), Words(AuthorBox.Text), period.From, period.To, _request.Rule?.MinRating ?? 0, ages.Count is 0 or 4 ? null : ages);
        var isEmpty = Rule is { Tags.Count: 0, MediaIds.Count: 0, Authors.Count: 0, From: null, To: null, MinRating: 0, AgeRatings: null };
        TagHints.ItemsSource = Hints(TagBox.Text, _request.Tags);
        AuthorHints.ItemsSource = Hints(AuthorBox.Text, _request.Authors);
        OkButton.IsEnabled = periodOk && !isEmpty && _request.CheckName(NameBox.Text) is null;
        _version++;
        _later.Stop();
        if (!periodOk)
            CountText.Text = "期間は「2024/7/1 - 2024/7/31」のように書いてください";
        else if (isEmpty)
            CountText.Text = "条件を 1 つ以上決めてください";
        else
        {
            CountText.Text = "数えています…";
            _later.Start();
        }
    }

    private async void Recount()
    {
        _later.Stop();
        var (version, rule) = (_version, Rule);
        var count = await Task.Run(() => _request.Count(rule));
        if (version == _version)
            CountText.Text = $"今は {count:N0} 件が合います";
    }

    /// <summary>打っている途中の言葉を含む候補。</summary>
    private static List<string> Hints(string text, IReadOnlyList<string> all)
    {
        var typed = TagNames.Key(text[(text.LastIndexOfAny(['、', ',', '，']) + 1)..]);
        return typed.Length == 0 ? [] : [.. all.Where(a => TagNames.Key(a) is var key && key != typed && key.Contains(typed, StringComparison.Ordinal)).Take(HintLimit)];
    }

    private void OnTagHint(object sender, RoutedEventArgs e) => Use(TagBox, sender);

    private void OnAuthorHint(object sender, RoutedEventArgs e) => Use(AuthorBox, sender);

    private static void Use(TextBox box, object sender)
    {
        if (sender is not Button { Tag: string word })
            return;
        box.Text = box.Text[..(box.Text.LastIndexOfAny(['、', ',', '，']) + 1)] + word;
        box.CaretIndex = box.Text.Length;
        box.Focus();
    }

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;
}
