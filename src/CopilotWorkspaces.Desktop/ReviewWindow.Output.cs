using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CopilotWorkspaces.Core;
using CopilotWorkspaces.Desktop.Editor;

namespace CopilotWorkspaces.Desktop;

public sealed partial class ReviewWindow
{
    private const double MinimumOutputHeight = 80;

    private readonly DispatcherTimer _outputRefresh = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private OutputChannel? _outputChannel;
    private CodeBlock? _outputBlock;
    private int _outputDirty;
    private bool _outputClosed;

    private void InitializeOutput()
    {
        _outputRefresh.Tick += (_, _) =>
        {
            _outputRefresh.Stop();
            RefreshOutput();
        };
        OutputChannels.Shared.ChannelAdded += OutputChannelAdded;
        foreach (var channel in OutputChannels.Shared.Channels)
            AddOutputChannel(channel);
        WorkspacePage.SizeChanged += (_, _) => ClampOutputHeight(OutputPane.Height);
        Closed += (_, _) =>
        {
            _outputClosed = true;
            _outputRefresh.Stop();
            OutputChannels.Shared.ChannelAdded -= OutputChannelAdded;
            if (_outputChannel is { } channel)
                channel.Changed -= OutputWritten;
        };
    }

    private void OutputChannelAdded(OutputChannel channel) => Dispatcher.UIThread.Post(() => AddOutputChannel(channel));

    private void AddOutputChannel(OutputChannel channel)
    {
        if (_outputClosed || OutputChannelPicker.Items.Contains(channel.Name))
            return;

        OutputChannelPicker.Items.Add(channel.Name);
        if (OutputChannelPicker.SelectedIndex < 0)
            OutputChannelPicker.SelectedItem = channel.Name;
    }

    private void OutputChannelChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_outputChannel is { } previous)
            previous.Changed -= OutputWritten;
        _outputChannel = OutputChannelPicker.SelectedItem is string name ? OutputChannels.Shared.Get(name) : null;
        if (_outputChannel is { } channel && !_outputClosed)
            channel.Changed += OutputWritten;
        _outputBlock = null;
        RefreshOutput();
    }

    private void OutputWritten(OutputChannel channel)
    {
        if (Interlocked.Exchange(ref _outputDirty, 1) == 0)
            Dispatcher.UIThread.Post(() =>
            {
                if (!_outputClosed)
                    _outputRefresh.Start();
            });
    }

    private void RefreshOutput()
    {
        Interlocked.Exchange(ref _outputDirty, 0);
        if (!OutputPane.IsVisible)
            return;

        // Rebuilding would lose the cursor and selection of someone reading back, so wait until they return to the end.
        if (_outputBlock is { } previous && OutputView.CursorPosition.Row < previous.RowCount - 1)
        {
            Interlocked.Exchange(ref _outputDirty, 1);
            _outputRefresh.Start();
            return;
        }

        var lines = _outputChannel?.Lines ?? [];
        OutputHint.IsVisible = lines.Count == 0;
        _outputBlock = new CodeBlock(_outputChannel?.Name ?? "Output", string.Join('\n', lines));
        OutputView.SetBlocks([_outputBlock], preservePosition: OutputView.IsKeyboardFocusWithin);
        OutputView.RestoreCursor((0, _outputBlock.RowCount - 1));
    }

    private bool ToggleOutput()
    {
        if (!IsWorkspaceShown)
            return false;

        if (OutputPane.IsVisible)
        {
            CloseOutput(null, null);
            return true;
        }

        ShowOutput();
        return true;
    }

    private void ShowOutput()
    {
        if (!OutputPane.IsVisible)
        {
            OutputPane.IsVisible = true;
            _outputBlock = null;
            RefreshOutput();
        }

        Dispatcher.UIThread.Post(() => OutputView.Focus(NavigationMethod.Directional), DispatcherPriority.Loaded);
    }

    private void CloseOutput(object? sender, RoutedEventArgs? e)
    {
        var hadFocus = CurrentPane() == Pane.Output;
        OutputPane.IsVisible = false;
        _outputBlock = null;
        OutputView.SetBlocks([]);
        if (hadFocus)
            FocusPane(Pane.Document);
    }

    private void ClearOutput(object? sender, RoutedEventArgs e)
    {
        _outputBlock = null;
        _outputChannel?.Clear();
    }

    private void ResizeOutputPane(object? sender, VectorEventArgs e) => ClampOutputHeight(OutputPane.Height - e.Vector.Y);

    /// <summary>Keeps room for the header, the status bar, and a usable document above the pane.</summary>
    private void ClampOutputHeight(double height)
    {
        var available = WorkspacePage.Bounds.Height - 240;
        OutputPane.Height = Math.Clamp(height, MinimumOutputHeight, Math.Max(MinimumOutputHeight, available));
    }
}
