using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AgentReview.Desktop.Input;

namespace AgentReview.Desktop.Palette;

/// <summary>
/// A small centered prompt that owns the keyboard while open, like Neovim's <c>vim.ui.select</c>: a title and either a
/// list of choices or a control such as a composer.
/// </summary>
internal sealed class SelectPrompt : Border, IKeySink
{
    private readonly Border _card;
    private readonly TextBlock _title;
    private readonly ListBox _choices;
    private readonly ContentControl _content;
    private readonly TextBlock _footer;
    private TaskCompletionSource<int?>? _choice;
    private Action? _restoreFocus;
    private bool _shutDown;

    public SelectPrompt()
    {
        IsVisible = false;
        Background = new SolidColorBrush(Color.FromArgb(0x70, 0x10, 0x12, 0x16));
        _title = new TextBlock { FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new(16, 14, 16, 8) };
        _choices = new ListBox { Classes = { "goTo" }, Margin = new(8, 0, 8, 8) };
        Avalonia.Automation.AutomationProperties.SetName(_choices, "Choices");
        _choices.DoubleTapped += (_, _) => Choose();
        _content = new ContentControl { Margin = new(16, 0, 16, 12), IsVisible = false };
        _footer = new TextBlock { FontSize = 11, Margin = new(16, 6, 16, 10) };
        _footer.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Base03"));
        var layout = new StackPanel { Children = { _title, _choices, _content, _footer } };
        _card = new Border
        {
            Classes = { "card" },
            BorderThickness = new(1),
            CornerRadius = new(10),
            ClipToBounds = true,
            BoxShadow = BoxShadows.Parse("0 12 40 0 #80000000"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = layout,
        };
        _card.Bind(Border.BackgroundProperty, this.GetResourceObservable("Float"));
        _card.Bind(Border.BorderBrushProperty, this.GetResourceObservable("Base02"));
        Child = _card;
        PointerPressed += (_, args) =>
        {
            if (args.Source == this)
            {
                Close();
                args.Handled = true;
            }
        };
    }

    public bool IsOpen => IsVisible;

    internal string Title => _title.Text ?? "";

    internal ListBox Choices => _choices;

    /// <summary>Asks the user to pick one of <paramref name="choices"/>; null when they cancel.</summary>
    public Task<int?> SelectAsync(string title, IReadOnlyList<string> choices, Action? restoreFocus)
    {
        if (_shutDown)
            return Task.FromResult<int?>(null);

        Close();
        _choice = new();
        _restoreFocus = restoreFocus;
        _title.Text = title;
        _choices.ItemsSource = choices;
        _choices.SelectedIndex = 0;
        _choices.IsVisible = true;
        _content.Content = null;
        _content.IsVisible = false;
        _footer.Text = "Enter choose   Esc cancel   j/k move";
        Show(() => (_choices.ContainerFromIndex(0) as Control ?? _choices).Focus(NavigationMethod.Directional));
        return _choice.Task;
    }

    /// <summary>Shows <paramref name="content"/>, such as a composer, until <see cref="Close"/>.</summary>
    public void ShowContent(string title, Control content, string footer, Action? restoreFocus)
    {
        if (_shutDown)
            return;

        Close();
        _restoreFocus = restoreFocus;
        _title.Text = title;
        _choices.ItemsSource = null;
        _choices.IsVisible = false;
        _content.Content = content;
        _content.IsVisible = true;
        _footer.Text = footer;
        Show(() =>
        {
            if (content.GetSelfAndVisualDescendants().OfType<InputElement>().FirstOrDefault(element => element.Focusable) is { } first)
                first.Focus();
        });
    }

    /// <summary>Closes any open prompt and rejects later prompts once the owning window has closed.</summary>
    public void Shutdown()
    {
        _shutDown = true;
        Close();
    }

    /// <summary>Closes the prompt, cancelling a pending choice, and puts focus back where it was.</summary>
    public void Close()
    {
        if (!IsVisible && _choice is null)
            return;

        IsVisible = false;
        _content.Content = null;
        _choices.ItemsSource = null;
        var choice = _choice;
        _choice = null;
        var restore = _restoreFocus;
        _restoreFocus = null;
        if (!_shutDown)
            restore?.Invoke();
        choice?.TrySetResult(null);
    }

    private void Show(Action focus)
    {
        IsVisible = true;
        focus();
        Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible)
                focus();
        }, DispatcherPriority.Loaded);
    }

    private void Choose()
    {
        if (_choice is not { } choice || _choices.SelectedIndex < 0)
            return;

        var index = _choices.SelectedIndex;
        _choice = null;
        Close();
        choice.TrySetResult(index);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _card.Width = Math.Max(320, Math.Min(_content.IsVisible ? 720 : 460, availableSize.Width * 0.8));
        return base.MeasureOverride(availableSize);
    }

    bool IKeySink.IsKeySinkActive => IsVisible;

    // Insert mode sees every key first, so digits and letters aren't taken as counts or mappings.
    KeyMode IKeySink.Mode => KeyMode.Insert;

    bool IKeySink.IsPending => false;

    bool IKeySink.IsModal => true;

    bool IKeySink.HandleKey(string key)
    {
        switch (key)
        {
            case "<Esc>" or "<C-c>":
                Close();
                return true;
            case "<CR>" when _choice is not null:
                Choose();
                return true;
            case "j" or "<C-n>" or "<C-j>" or "<Down>" when _choice is not null:
                Move(1);
                return true;
            case "k" or "<C-p>" or "<C-k>" or "<Up>" when _choice is not null:
                Move(-1);
                return true;
        }

        return _choice is not null;
    }

    private void Move(int delta)
    {
        if (_choices.ItemCount == 0)
            return;

        _choices.SelectedIndex = Math.Clamp(_choices.SelectedIndex + delta, 0, _choices.ItemCount - 1);
        _choices.ScrollIntoView(_choices.SelectedIndex);
        (_choices.ContainerFromIndex(_choices.SelectedIndex) as Control)?.Focus(NavigationMethod.Directional);
    }
}
