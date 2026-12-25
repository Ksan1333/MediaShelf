using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>「できあがり」のカードの 1 段（横に並ぶ分。見えている段だけを作る）。</summary>
public sealed record SetupCardLine(IReadOnlyList<SetupCard> Cards);

/// <summary>はじめの準備（試し）。中身は <see cref="LibrarySetupViewModel"/>。</summary>
public partial class LibrarySetupPage : UserControl
{
    public static readonly DependencyProperty CardWidthProperty = DependencyProperty.Register(nameof(CardWidth), typeof(double), typeof(LibrarySetupPage), new PropertyMetadata(180.0));

    public static readonly DependencyProperty ArtHeightProperty = DependencyProperty.Register(nameof(ArtHeight), typeof(double), typeof(LibrarySetupPage), new PropertyMetadata(110.0));

    private const double LeastCardWidth = 150;
    private const double Gap = 12;
    private const double Ratio = .66;

    private LibrarySetupViewModel? _setup;
    private int _columns;

    public LibrarySetupPage()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Watch();
        Loaded += (_, _) => Watch();
    }

    public double CardWidth { get => (double)GetValue(CardWidthProperty); private set => SetValue(CardWidthProperty, value); }

    public double ArtHeight { get => (double)GetValue(ArtHeightProperty); private set => SetValue(ArtHeightProperty, value); }

    private void Watch()
    {
        var setup = (DataContext as ShellViewModel)?.LibrarySetup;
        if (ReferenceEquals(setup, _setup))
            return;
        if (_setup is not null)
            _setup.PropertyChanged -= OnSetupChanged;
        _setup = setup;
        if (setup is not null)
            setup.PropertyChanged += OnSetupChanged;
        Arrange();
    }

    private void OnSetupChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LibrarySetupViewModel.Cards))
            Arrange();
        else if (e.PropertyName == nameof(LibrarySetupViewModel.Step))
            StepScroll.ScrollToTop();
        else if (e.PropertyName == nameof(LibrarySetupViewModel.LinesTitle) && LineList.Items.Count > 0)
            LineList.ScrollIntoView(LineList.Items[0]);
        else if (e.PropertyName == nameof(LibrarySetupViewModel.SplitTitle))
            SplitScroll.ScrollToTop();
    }

    /// <summary>フォルダー 1 つの意味か種類・分かれたものの入れ先・作品 1 つの分かれ方を選ぶメニュー（押したときに作る）。</summary>
    private void OnChooseOne(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var menu = new ContextMenu { Style = (Style)FindResource("DarkContextMenu"), PlacementTarget = button, Placement = PlacementMode.Bottom };
        foreach (var way in ((ISetupChoice)button.DataContext).Ways)
            menu.Items.Add(new MenuItem { Header = way.Label, ToolTip = way.Help, IsChecked = way.IsSelected, Command = way.Choose });
        menu.IsOpen = true;
    }

    private void OnEdgeLeft(object sender, RoutedEventArgs e)
    {
        var box = (System.Windows.Controls.TextBox)sender;
        box.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource(); // 打ってすぐ離れても、打った数を使う
        (box.DataContext as SetupSplitRow)?.RestoreEdge();
    }

    private void OnCardsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = Math.Max(LeastCardWidth, CardList.ActualWidth - SystemParameters.VerticalScrollBarWidth - 4);
        var columns = Math.Max(1, (int)((width + Gap) / (LeastCardWidth + Gap)));
        CardWidth = Math.Floor((width + Gap) / columns - Gap);
        ArtHeight = Math.Round(CardWidth * Ratio);
        if (columns == _columns)
            return;
        _columns = columns;
        Arrange();
    }

    private void Arrange() => CardList.ItemsSource = _setup is null || _columns == 0 ? null : _setup.Cards.Chunk(_columns).Select(c => new SetupCardLine(c)).ToList();
}
