using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using AgentReview.Core.Search;
using AgentReview.Desktop.Editor;
using AgentReview.Desktop.Input;

namespace AgentReview.Desktop.Palette;

/// <summary>
/// A centered go-to-anything picker in the style of Snacks: a live fuzzy-filtered list on the left and a preview of the
/// selected row on the right. Sources can be combined and toggled while it's open.
/// </summary>
internal sealed class GoToPalette : Border, IKeySink
{
    internal static readonly (GoToSources Source, string Label, string Key)[] SourceKeys =
    [
        (GoToSources.Tabs, "Tabs", "b"),
        (GoToSources.Files, "Files", "f"),
        (GoToSources.PullRequests, "Pull requests", "p"),
        (GoToSources.Issues, "Issues", "i"),
        (GoToSources.DocumentSymbols, "Document symbols", "m"),
        (GoToSources.Symbols, "Workspace symbols", "s"),
    ];

    /// <summary>Every source the palette gathers from, including those it has no chip for.</summary>
    private static readonly GoToSources[] s_searched = [.. SourceKeys.Select(entry => entry.Source), GoToSources.Results];

    private const int Limit = 200;

    private readonly Border _card;
    private readonly TextBox _query;
    private readonly TextBlock _count;
    private readonly Dictionary<GoToSources, ToggleButton> _chips = [];
    private readonly WrapPanel _chipPanel;
    private readonly ListBox _results;
    private readonly SelectableTextBlock _empty;
    private readonly SelectableTextBlock _previewTitle;
    private readonly DocumentSurface _code;
    private readonly ScrollViewer _rich;
    private readonly DispatcherTimer _previewDelay;
    private IGoToProvider? _provider;
    private GoToSources _sources;
    private Action? _restoreFocus;
    private CancellationTokenSource? _rank;
    private CancellationTokenSource? _preview;
    private FuzzyQuery _shownQuery = FuzzyQuery.Empty;
    private FuzzyQuery _lastQuery = FuzzyQuery.Empty;
    private List<GoToItem>? _lastMatches;
    private int _version;
    private int _lastVersion = -1;
    private bool _updatingChips;
    private GoToPlacement? _openWhenRanked;
    private string? _rankedText;

    public GoToPalette()
    {
        IsVisible = false;
        Background = new SolidColorBrush(Color.FromArgb(0x70, 0x10, 0x12, 0x16));
        Focusable = false;

        _query = new TextBox
        {
            Classes = { "goToQuery" },
            FontSize = 15,
            Padding = new(4, 6),
            VerticalContentAlignment = VerticalAlignment.Center,
            PlaceholderText = "Go to anything",
        };
        Avalonia.Automation.AutomationProperties.SetName(_query, "Go to anything");
        _query.TextChanged += (_, _) => Refilter();
        _count = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Foreground = Resource("Base03") };
        var prompt = new TextBlock
        {
            Text = "›",
            FontSize = 20,
            Foreground = Resource("Blue"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new(4, 0, 2, 2),
        };
        var queryRow = new Grid { ColumnDefinitions = new("Auto,*,Auto"), Margin = new(12, 6, 14, 0) };
        queryRow.Children.Add(prompt);
        Grid.SetColumn(_query, 1);
        queryRow.Children.Add(_query);
        Grid.SetColumn(_count, 2);
        queryRow.Children.Add(_count);

        var chips = _chipPanel = new WrapPanel { Margin = new(14, 4, 14, 8), ItemSpacing = 6, LineSpacing = 4 };
        foreach (var (source, label, key) in SourceKeys)
        {
            var chip = new ToggleButton
            {
                Content = new TextBlock
                {
                    Inlines =
                    [
                        new Run(label),
                        new Run($"  M-{key}") { Foreground = Resource("Base03"), FontSize = 11 },
                    ],
                },
                Padding = new(9, 3),
                FontSize = 12,
                CornerRadius = new(10),
                Focusable = false,
            };
            ToolTip.SetTip(chip, $"Search {label.ToLowerInvariant()} (Alt+{char.ToUpperInvariant(key[0])})");
            chip.IsCheckedChanged += (_, _) =>
            {
                if (!_updatingChips)
                    SetSources(chip.IsChecked == true ? _sources | source : _sources & ~source);
            };
            _chips[source] = chip;
            chips.Children.Add(chip);
        }

        _results = new ListBox
        {
            Classes = { "goTo" },
            ItemTemplate = new FuncDataTemplate<GoToItem>((item, _) => item is null ? null : Row(item), supportsRecycling: false),
            Focusable = false,
        };
        Avalonia.Automation.AutomationProperties.SetName(_results, "Results");
        ScrollViewer.SetHorizontalScrollBarVisibility(_results, ScrollBarVisibility.Disabled);
        _results.SelectionChanged += (_, _) => SchedulePreview();
        _results.DoubleTapped += async (_, _) => await OpenSelectedAsync(GoToPlacement.Here);
        _empty = new SelectableTextBlock
        {
            Foreground = Resource("Base03"),
            Margin = new(14, 10),
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
        };
        var list = new Panel { Children = { _results, _empty } };

        _previewTitle = new SelectableTextBlock
        {
            Foreground = Resource("Base04"),
            FontSize = 12,
            Margin = new(14, 8, 14, 6),
            TextTrimming = TextTrimming.PrefixCharacterEllipsis,
        };
        _code = new DocumentSurface { IsVisible = false, Focusable = false };
        _rich = new ScrollViewer
        {
            IsVisible = false,
            Padding = new(16, 4, 16, 16),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var previewBody = new Panel { Children = { new ScrollViewer { Content = _code }, _rich } };
        var preview = new DockPanel
        {
            Background = Resource("Base00"),
            Children = { _previewTitle, previewBody },
        };
        DockPanel.SetDock(_previewTitle, Dock.Top);

        var split = new Grid { ColumnDefinitions = new("2*,1,3*") };
        split.Children.Add(list);
        var divider = new Border { Background = Resource("Line") };
        Grid.SetColumn(divider, 1);
        split.Children.Add(divider);
        Grid.SetColumn(preview, 2);
        split.Children.Add(preview);

        var footer = new TextBlock
        {
            Text = "Enter open   C-Enter open beside   Esc close   C-n/C-p move   C-d/C-u scroll preview   M-key toggle a source",
            Foreground = Resource("Base03"),
            FontSize = 11,
            Margin = new(14, 6),
        };
        var rule = new Border { Height = 1, Background = Resource("Line") };
        var footerRule = new Border { Height = 1, Background = Resource("Line") };
        var layout = new Grid { RowDefinitions = new("Auto,Auto,Auto,*,Auto,Auto") };
        layout.Children.Add(queryRow);
        Grid.SetRow(chips, 1);
        layout.Children.Add(chips);
        Grid.SetRow(rule, 2);
        layout.Children.Add(rule);
        Grid.SetRow(split, 3);
        layout.Children.Add(split);
        Grid.SetRow(footerRule, 4);
        layout.Children.Add(footerRule);
        Grid.SetRow(footer, 5);
        layout.Children.Add(footer);

        _card = new Border
        {
            Classes = { "card" },
            Background = Resource("Float"),
            BorderBrush = Resource("Base02"),
            BorderThickness = new(1),
            CornerRadius = new(10),
            ClipToBounds = true,
            BoxShadow = BoxShadows.Parse("0 12 40 0 #80000000"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = layout,
        };
        Child = _card;
        PointerPressed += (_, args) =>
        {
            if (args.Source == this)
            {
                Close(restoreFocus: true);
                args.Handled = true;
            }
        };

        _previewDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _previewDelay.Tick += async (_, _) =>
        {
            _previewDelay.Stop();
            await ShowPreviewAsync();
        };
    }

    public bool IsOpen => IsVisible;

    public GoToSources Sources => _sources;

    internal TextBox Query => _query;

    internal ListBox Results => _results;

    internal DocumentSurface CodePreview => _code;

    internal ScrollViewer RichPreview => _rich;

    internal string PreviewTitle => _previewTitle.Text ?? "";

    internal string EmptyText => _empty.IsVisible ? _empty.Text ?? "" : "";

    /// <summary>Raised after a search finishes and its results are shown, for tests.</summary>
    internal event Action? ResultsShown;

    /// <summary>Raised after the preview pane shows the selected row, for tests.</summary>
    internal event Action? PreviewShown;

    /// <param name="restoreFocus">Puts focus back where it was when the palette closes without opening anything.</param>
    /// <param name="placeholder">What the query box says it searches, such as the references being listed.</param>
    public void Open(IGoToProvider provider, GoToSources sources, Action? restoreFocus, string placeholder = "Go to anything")
    {
        _query.PlaceholderText = placeholder;
        Avalonia.Automation.AutomationProperties.SetName(_query, placeholder);
        if (_provider is not null)
            _provider.Changed -= SourceChanged;
        _provider = provider;
        _provider.Changed += SourceChanged;
        _restoreFocus = restoreFocus;
        _sources = sources;
        UpdateChips();
        // A fixed list, such as references, can't be combined with other sources.
        _chipPanel.IsVisible = sources != GoToSources.Results;
        _query.Text = "";
        _lastMatches = null;
        _openWhenRanked = null;
        _rankedText = null;
        _version++;
        _code.SetBlocks([]);
        _code.IsVisible = _rich.IsVisible = false;
        _previewTitle.Text = "";
        IsVisible = true;
        Refilter();
        _query.Focus(NavigationMethod.Pointer);
        Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible)
                _query.Focus(NavigationMethod.Pointer);
        }, DispatcherPriority.Loaded);
    }

    public void Close(bool restoreFocus)
    {
        if (!IsVisible)
            return;

        IsVisible = false;
        _rank?.Cancel();
        _rank = null;
        _openWhenRanked = null;
        _preview?.Cancel();
        _previewDelay.Stop();
        if (_provider is not null)
            _provider.Changed -= SourceChanged;
        _provider = null;
        _results.ItemsSource = null;
        _lastMatches = null;
        _code.SetBlocks([]);
        _rich.Content = null;
        var restore = _restoreFocus;
        _restoreFocus = null;
        if (restoreFocus)
            restore?.Invoke();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        TopLevel.GetTopLevel(this)?.AddHandler(GotFocusEvent, KeepFocus, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        TopLevel.GetTopLevel(this)?.RemoveHandler(GotFocusEvent, KeepFocus);
        base.OnDetachedFromVisualTree(e);
    }

    // Background work (a load finishing, a pane shortcut) can move focus behind the overlay; take it back.
    private void KeepFocus(object? sender, FocusChangedEventArgs e)
    {
        if (IsVisible && e.Source is Visual visual && !Avalonia.VisualTree.VisualExtensions.IsVisualAncestorOf(this, visual))
            Dispatcher.UIThread.Post(() =>
            {
                if (IsVisible)
                    _query.Focus(NavigationMethod.Pointer);
            });
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _card.Width = Math.Max(360, Math.Min(1180, availableSize.Width * 0.86));
        _card.Height = Math.Max(260, Math.Min(720, availableSize.Height * 0.8));
        return base.MeasureOverride(availableSize);
    }

    bool IKeySink.IsKeySinkActive => IsVisible;

    KeyMode IKeySink.Mode => KeyMode.Insert;

    bool IKeySink.IsPending => false;

    bool IKeySink.IsModal => true;

    bool IKeySink.HandleKey(string key)
    {
        switch (key)
        {
            case "<Esc>" or "<C-c>":
                Close(restoreFocus: true);
                return true;
            case "<CR>" or "<C-CR>" or "<C-S-CR>":
                // Ctrl opens files in a new editor beside the current one: to the right, or with Shift, below.
                var placement = key switch { "<C-CR>" => GoToPlacement.Right, "<C-S-CR>" => GoToPlacement.Below, _ => GoToPlacement.Here };
                // Results from an earlier query may still be shown; open once the current one is ranked.
                if (_rank is null && _query.Text == _rankedText)
                {
                    _ = OpenSelectedAsync(placement);
                }
                else
                {
                    _openWhenRanked = placement;
                    if (_rank is null)
                        Refilter();
                }
                return true;
            case "<C-n>" or "<C-j>" or "<Down>":
                Move(1);
                return true;
            case "<C-p>" or "<C-k>" or "<Up>":
                Move(-1);
                return true;
            case "<PageDown>":
                Move(10);
                return true;
            case "<PageUp>":
                Move(-10);
                return true;
            case "<C-d>":
                ScrollPreview(0.5);
                return true;
            case "<C-u>":
                ScrollPreview(-0.5);
                return true;
        }

        foreach (var (source, _, letter) in SourceKeys)
        {
            if (key == $"<M-{letter}>")
            {
                SetSources(_sources ^ source);
                return true;
            }
        }

        return false;
    }

    private void SetSources(GoToSources sources)
    {
        if (sources == _sources)
            return;

        _sources = sources;
        _lastMatches = null;
        _version++;
        UpdateChips();
        Refilter();
    }

    private void UpdateChips()
    {
        _updatingChips = true;
        foreach (var (source, chip) in _chips)
            chip.IsChecked = _sources.HasFlag(source);
        _updatingChips = false;
    }

    private void SourceChanged(GoToSources source)
    {
        if (!_sources.HasFlag(source))
            return;

        _version++;
        Refilter();
    }

    private void Move(int delta)
    {
        if (_results.ItemCount == 0)
            return;

        var index = Math.Clamp(Math.Max(_results.SelectedIndex, 0) + (_results.SelectedIndex < 0 ? 0 : delta), 0,
            _results.ItemCount - 1);
        _results.SelectedIndex = index;
        _results.ScrollIntoView(index);
    }

    private void ScrollPreview(double pages)
    {
        if (_code.IsVisible)
            _code.Offset += new Vector(0, _code.Viewport.Height * pages);
        else if (_rich.IsVisible)
            _rich.Offset += new Vector(0, _rich.Viewport.Height * pages);
    }

    private async Task OpenSelectedAsync(GoToPlacement placement)
    {
        if (_provider is not { } provider || _results.SelectedItem is not GoToItem item)
            return;

        Close(restoreFocus: false);
        await provider.OpenAsync(item, placement);
    }

    /// <summary>
    /// Ranks the chosen sources against the query on a background thread. Typing that extends the query searches only the
    /// previous matches, as long as no source has changed since.
    /// </summary>
    private void Refilter()
    {
        if (_provider is not { } provider || !IsVisible)
            return;

        _rank?.Cancel();
        var cancellation = new CancellationTokenSource();
        _rank = cancellation;
        var text = _query.Text;
        if (text != _rankedText)
            provider.QueryChanged(text ?? "", _sources);
        var query = FuzzyQuery.Parse(text);
        var leading = provider.QueryItems(text ?? "", _sources);
        var version = _version;
        IReadOnlyList<GoToItem> candidates = _lastMatches is { } previous && _lastVersion == version && query.Narrows(_lastQuery)
            ? previous
            : [.. s_searched.Where(source => _sources.HasFlag(source)).SelectMany(provider.Items)];
        var total = s_searched.Where(source => _sources.HasFlag(source)).Sum(source => provider.Items(source).Count);
        _ = Task.Run(() =>
        {
            var matches = new List<GoToItem>();
            var ranked = FuzzyMatcher.Rank(candidates, item => item.Text, query, Limit, cancellation.Token, matches);
            return (ranked, matches);
        }, cancellation.Token).ContinueWith(task =>
        {
            if (_rank != cancellation || !task.IsCompletedSuccessfully || !IsVisible)
                return;

            _rank = null;
            _rankedText = text;
            var (ranked, matches) = task.Result;
            _lastQuery = query;
            _lastMatches = matches;
            _lastVersion = version;
            ShowResults(leading.Count == 0 ? ranked : [.. leading, .. ranked], matches.Count, total);
            // TextChanged can still be queued when Enter compares the live text with the last rank.
            if (_openWhenRanked is { } placement && _rank is null && text == _query.Text)
            {
                _openWhenRanked = null;
                _ = OpenSelectedAsync(placement);
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void ShowResults(IReadOnlyList<GoToItem> ranked, int matched, int total)
    {
        var selected = _results.SelectedItem as GoToItem;
        _shownQuery = _lastQuery;
        _results.ItemsSource = ranked;
        _count.Text = total == 0 ? "" : $"{matched:N0}/{total:N0}";
        var keep = selected is not null && _shownQuery.IsEmpty ? IndexOf(ranked, selected) : -1;
        _results.SelectedIndex = ranked.Count == 0 ? -1 : Math.Max(keep, 0);
        if (_results.SelectedIndex >= 0)
            _results.ScrollIntoView(_results.SelectedIndex);
        var notes = s_searched.Where(source => _sources.HasFlag(source))
            .Select(source => _provider?.Status(source)).OfType<string>().ToArray();
        _empty.IsVisible = ranked.Count == 0;
        _empty.Text = _sources == GoToSources.None ? "Choose a source to search."
            : ranked.Count != 0 ? ""
            : string.Join("\n", (total > 0 || !_shownQuery.IsEmpty ? ["No matches."] : Array.Empty<string>()).Concat(notes))
                is { Length: > 0 } text ? text : "Nothing to search here yet.";
        if (ranked.Count == 0)
            ClearPreview();
        ResultsShown?.Invoke();
    }

    private static int IndexOf(IReadOnlyList<GoToItem> items, GoToItem item)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (Equals(items[i], item))
                return i;
        }

        return -1;
    }

    private void SchedulePreview()
    {
        _previewDelay.Stop();
        _previewDelay.Start();
    }

    private void ClearPreview()
    {
        _preview?.Cancel();
        _previewTitle.Text = "";
        _code.IsVisible = _rich.IsVisible = false;
        _code.SetBlocks([]);
        _rich.Content = null;
    }

    private async Task ShowPreviewAsync()
    {
        _preview?.Cancel();
        if (_provider is not { } provider || _results.SelectedItem is not GoToItem item)
            return;

        using var cancellation = new CancellationTokenSource();
        _preview = cancellation;
        GoToPreview? preview;
        try
        {
            preview = await provider.PreviewAsync(item, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            if (_preview == cancellation)
                _preview = null;
        }

        if (cancellation.IsCancellationRequested || !IsVisible || !ReferenceEquals(_results.SelectedItem, item))
            return;

        switch (preview)
        {
            case GoToCodePreview code:
                _previewTitle.Text = code.Title;
                _previewTitle.IsVisible = false;
                _rich.IsVisible = false;
                _rich.Content = null;
                var block = new CodeBlock(code.Title, code.Text) { LanguagePath = code.Title };
                _code.SetBlocks([block]);
                _code.IsVisible = true;
                if (code.Line is { } line)
                {
                    _code.CenterRow(block, line, mark: true);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_code.Blocks.Count == 1 && _code.Blocks[0] == block)
                            _code.CenterRow(block, line, mark: true);
                    }, DispatcherPriority.Loaded);
                }
                break;
            case GoToControlPreview rich:
                _previewTitle.Text = rich.Title;
                _previewTitle.IsVisible = true;
                _code.IsVisible = false;
                _code.SetBlocks([]);
                _rich.Content = rich.Content();
                _rich.Offset = default;
                _rich.IsVisible = true;
                break;
            default:
                ClearPreview();
                break;
        }

        PreviewShown?.Invoke();
    }

    private Control Row(GoToItem item)
    {
        var text = new TextBlock
        {
            TextTrimming = item.Source == GoToSources.Files ? TextTrimming.PrefixCharacterEllipsis : TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var positions = new List<int>();
        if (!_shownQuery.IsEmpty && item.Source != GoToSources.None)
            FuzzyMatcher.TryMatch(_shownQuery, item.Text, out _, positions);
        positions.Sort();
        var highlight = Resource("Yellow");
        var start = 0;
        var inlines = new InlineCollection();
        for (var i = 0; i < positions.Count; i++)
        {
            var position = positions[i];
            if (position < start)
                continue;
            if (position > start)
                inlines.Add(new Run(item.Text[start..position]));
            var end = position + 1;
            while (i + 1 < positions.Count && positions[i + 1] == end)
            {
                end++;
                i++;
            }

            inlines.Add(new Run(item.Text[position..end]) { Foreground = highlight, FontWeight = FontWeight.SemiBold });
            start = end;
        }

        if (start < item.Text.Length)
            inlines.Add(new Run(item.Text[start..]));
        text.Inlines = inlines;

        var detail = new TextBlock
        {
            Text = item.Detail,
            Classes = { "goToDetail" },
            FontSize = 11.5,
            Margin = new(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 220,
        };
        var row = new Grid { ColumnDefinitions = new("22,*,Auto") };
        row.Children.Add(Icon(item.Icon));
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        Grid.SetColumn(detail, 2);
        row.Children.Add(detail);
        Avalonia.Automation.AutomationProperties.SetName(row, item.Detail.Length > 0 ? $"{item.Text}, {item.Detail}" : item.Text);
        return row;
    }

    private static Control Icon(GoToIcon icon)
    {
        var brush = Resource(icon.Brush);
        if (icon.Geometry is { } geometry && Application.Current?.FindResource(geometry) is Geometry data)
        {
            return new Avalonia.Controls.Shapes.Path
            {
                Data = data,
                Stroke = brush,
                StrokeThickness = 1.4,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round,
                Width = 14,
                Height = 14,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
        }

        return new TextBlock
        {
            Text = icon.Glyph ?? "",
            Foreground = brush,
            FontFamily = Application.Current?.FindResource("CodeFont") as FontFamily ?? FontFamily.Default,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private static IBrush Resource(string key) =>
        Application.Current?.FindResource(key) as IBrush ?? Brushes.Gray;
}
