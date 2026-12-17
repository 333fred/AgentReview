using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CopilotWorkspaces.Core;

namespace CopilotWorkspaces.Desktop.Editor;

public sealed partial class EditorPrototype : UserControl
{
    private readonly WorkspaceFiles _files = new();
    private List<SurfaceBlock> _conversation = [];
    private readonly Dictionary<string, DraftBlock> _comments = new(WorkspaceStore.PathComparer);
    private readonly Dictionary<string, ProseBlock> _notes = new(WorkspaceStore.PathComparer);
    private DraftBlock _prompt = new("MESSAGE DRAFT / kept in this window; never sent");
    private readonly Dictionary<string, (List<SurfaceBlock> Messages, DraftBlock Prompt)> _chats =
        new(WorkspaceStore.PathComparer);
    private readonly DispatcherTimer _stream = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly DispatcherTimer _metrics = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private IReadOnlyList<string> _paths = [];
    private CancellationTokenSource? _listLoad;
    private CancellationTokenSource? _fileLoad;
    private string? _root;
    private string? _path;
    private CodeBlock? _code;
    private CodeBlock? _excerpt;
    private DiffBlock? _diff;
    private DiffBlock? _diffExcerpt;
    private ProseBlock? _diffError;
    private DraftBlock? _comment;
    private ProseBlock? _response;
    private string[] _tokens = [];
    private int _tokenIndex;
    private bool _changingFiles;
    private string _mode = "Mixed";

    public EditorPrototype()
    {
        InitializeComponent();
        Surface.StatusChanged += message => LabStatus.Text = message;
        Surface.DraftSubmitted += KeepDraft;
        _stream.Tick += StreamTick;
        _metrics.Tick += (_, _) => Metrics.Text =
            $"{Surface.RenderedLines} visible lines / {Surface.CachedLines} cached";
        _conversation.Add(new ProseBlock("LOCAL DEMO / no agent connection",
            "Code, diffs, review notes and conversations share this viewport. Drag to select text or press V and j/k to select lines, "
            + "copy with y or Ctrl+C, and collapse a block by clicking its header or pressing Space. "
            + "Enter or i focuses an editable draft; Escape returns to document navigation. "
            + "Stream demo produces local sample output while you browse. Neovim and AHP are not connected."));
        RebuildView();
    }

    public string? WorkspaceRoot => _root;
    public void FocusDocument() => Surface.Focus();

    public async Task OpenWorkspaceAsync(string root, bool refresh = false)
    {
        if (!refresh && WorkspaceStore.PathComparer.Equals(root, _root))
        {
            return;
        }

        _listLoad?.Cancel();
        _fileLoad?.Cancel();
        StopStream();
        if (!WorkspaceStore.PathComparer.Equals(root, _root))
        {
            if (_root is not null)
            {
                _chats[_root] = (_conversation, _prompt);
            }

            if (_chats.TryGetValue(root, out var chat))
            {
                (_conversation, _prompt) = chat;
            }
            else
            {
                _conversation = [new ProseBlock("LOCAL DEMO / no agent connection",
                    "This is a workspace-local composition experiment. Use Stream demo to exercise incremental "
                    + "updates while browsing code and diffs. Drafts and notes live only in this window; "
                    + "nothing is posted or saved. Neovim and AHP are not connected.")];
                _prompt = new("MESSAGE DRAFT / kept in this window; never sent");
            }
        }

        _root = root;
        _path = null;
        _code = _excerpt = null;
        _diff = _diffExcerpt = null;
        _diffError = null;
        _comment = null;
        _changingFiles = true;
        FileList.ItemsSource = null;
        _changingFiles = false;
        _paths = [];
        RebuildView();
        using var load = new CancellationTokenSource();
        _listLoad = load;
        FileLoading.IsIndeterminate = true;
        FileLoading.Opacity = 1;
        LabStatus.Text = "Reading workspace files...";
        try
        {
            var paths = await Task.Run(() => _files.ListAsync(root, load.Token), load.Token);
            if (_listLoad != load)
            {
                return;
            }

            _paths = paths;
            ApplyFileFilter();
            FileCount.Text = $"FILES / {paths.Count:N0}";
            LabStatus.Text = paths.Count == 0 ? "No files in this checkout." : "Choose a workspace file.";
            var initial = paths.FirstOrDefault(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                ?? paths.FirstOrDefault();
            if (initial is not null && FileList.ItemsSource is IEnumerable<string> visible && visible.Contains(initial))
            {
                FileList.SelectedItem = initial;
            }
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException)
        {
            if (_listLoad == load)
            {
                LabStatus.Text = $"Couldn't list workspace files: {error.Message}";
            }
        }
        finally
        {
            if (_listLoad == load)
            {
                _listLoad = null;
                UpdateLoading();
            }
        }
    }

    private async void SelectFile(object? sender, SelectionChangedEventArgs e)
    {
        if (_changingFiles || FileList.SelectedItem is not string path || _root is not { } root)
        {
            return;
        }

        _fileLoad?.Cancel();
        using var load = new CancellationTokenSource();
        _fileLoad = load;
        FileLoading.IsIndeterminate = true;
        FileLoading.Opacity = 1;
        LabStatus.Text = $"Opening {path}...";
        try
        {
            var prepared = await Task.Run(async () =>
            {
                var file = await _files.OpenAsync(root, path, load.Token);
                var code = new CodeBlock(file.Path, file.Text);
                var diff = new DiffBlock($"{file.Path} / working tree vs HEAD", DiffProjection.Split(file.Changes, load.Token));
                return (Code: code, Diff: diff, file.DiffError);
            }, load.Token);
            if (_fileLoad != load)
            {
                return;
            }

            _path = path;
            _code = prepared.Code;
            _excerpt = _code.Excerpt(24);
            _diff = prepared.Diff;
            _diffError = prepared.DiffError is { } error
                ? new ProseBlock("DIFF UNAVAILABLE", error) : null;
            _diffExcerpt = new($"{_diff.Title} / first {Math.Min(14, _diff.Lines.Count)} rows",
                _diff.Lines.Take(14).ToArray());
            var key = CommentKey();
            if (!_comments.TryGetValue(key, out _comment))
            {
                _comment = new($"REVIEW DRAFT / {path} / window-local only");
                _comments.Add(key, _comment);
            }

            RebuildView();
            LabStatus.Text = $"{path} / {_code.RowCount:N0} lines / read-only"
                + (_diffError is null ? "" : " / diff unavailable; see Diff view");
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is CommandException or IOException or UnauthorizedAccessException)
        {
            if (_fileLoad == load)
            {
                LabStatus.Text = $"Couldn't open {path}: {error.Message}";
            }
        }
        finally
        {
            if (_fileLoad == load)
            {
                _fileLoad = null;
                UpdateLoading();
            }
        }
    }

    private void FilterFiles(object? sender, TextChangedEventArgs args) => ApplyFileFilter();

    private void ApplyFileFilter()
    {
        if (FileList is null)
        {
            return;
        }

        var selected = FileList.SelectedItem;
        var filter = FileFilter.Text?.Trim() ?? "";
        var paths = string.IsNullOrEmpty(filter) ? _paths
            : _paths.Where(path => path.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        _changingFiles = true;
        FileList.ItemsSource = paths;
        FileList.SelectedItem = selected is string path && paths.Contains(path) ? selected : null;
        _changingFiles = false;
    }

    private void ChangeMode(object? sender, RoutedEventArgs args)
    {
        if (sender is ToggleButton { Content: string mode })
        {
            _mode = mode;
            MixedMode.IsChecked = mode == "Mixed";
            CodeMode.IsChecked = mode == "Code";
            DiffMode.IsChecked = mode == "Diff";
            ChatMode.IsChecked = mode == "Chat";
            RebuildView();
            Surface.Focus();
        }
    }

    private void RebuildView(bool preservePosition = false)
    {
        var blocks = new List<SurfaceBlock>();
        if (_mode is "Mixed" or "Code" && _code is not null)
        {
            blocks.Add(_mode == "Mixed" ? _excerpt! : _code);
        }

        if (_mode is "Mixed" or "Diff" && _diff is not null)
        {
            blocks.Add(_diffError is not null ? _diffError : _mode == "Mixed" ? _diffExcerpt! : _diff);
            if (_notes.TryGetValue(CommentKey(), out var note))
            {
                blocks.Add(note);
            }

            if (_comment is not null)
            {
                blocks.Add(_comment);
            }
        }

        if (_mode is "Mixed" or "Chat")
        {
            blocks.AddRange(_conversation);
            blocks.Add(_prompt);
        }

        if (blocks.Count == 0)
        {
            blocks.Add(new ProseBlock("WORKSPACE", "Select a text file from the explorer to open this view."));
        }

        Surface.SetBlocks(blocks, preservePosition);
    }

    private void KeepDraft(DraftBlock draft, string text)
    {
        if (draft == _prompt)
        {
            _conversation.Add(new ProseBlock("YOUR LOCAL MESSAGE / not sent", text));
            draft.Document.Text = "";
            RebuildView(preservePosition: true);
            LabStatus.Text = "Message kept in this window only. No agent is connected.";
        }
        else
        {
            _notes[CommentKey()] = new ProseBlock("LOCAL REVIEW NOTE / not posted", text);
            RebuildView(preservePosition: true);
            LabStatus.Text = "Review note kept in this window only. Nothing was posted or written to the checkout.";
        }
    }

    private void StreamDemo(object? sender, RoutedEventArgs args)
    {
        if (_stream.IsEnabled)
        {
            StopStream();
            LabStatus.Text = "Local demo stream stopped.";
            return;
        }

        _response = new("SIMULATED AGENT / local streaming demonstration", "");
        _conversation.Add(_response);
        _tokens = ("This is simulated output, not a response from Copilot. "
            + "The purpose is to exercise incremental layout while you continue scrolling, selecting code, "
            + "resizing a review draft, or switching between the code, diff and conversation views.\n\n"
            + "Only the changing message is invalidated as these words arrive. Existing source documents and "
            + "review drafts retain their identity. When you scroll away from the bottom, streaming should not "
            + "pull you back; expanding a block should keep the content above your viewport anchored.\n\n"
            + "Try the full Code view with a large workspace file, then return to Mixed. "
            + "The line and cache counters report viewport work, rather than total document size. "
            + "This prototype does not save files, post reviews, or send messages to an agent.").Split(' ');
        _tokenIndex = 0;
        if (_mode is "Code" or "Diff")
        {
            _mode = "Mixed";
            MixedMode.IsChecked = true;
            CodeMode.IsChecked = DiffMode.IsChecked = ChatMode.IsChecked = false;
        }

        RebuildView(preservePosition: true);
        Surface.ScrollToBlock(_response);
        StreamButton.Content = "Stop demo";
        _stream.Start();
        LabStatus.Text = "Streaming local sample output. Keep browsing while it arrives.";
    }

    private void StreamTick(object? sender, EventArgs args)
    {
        if (_response is null)
        {
            return;
        }

        var follow = Surface.IsAtEnd;
        var end = Math.Min(_tokens.Length, _tokenIndex + 2);
        var text = string.Join(' ', _tokens[_tokenIndex..end]) + (end < _tokens.Length ? " " : "");
        _response.Document.Insert(_response.Document.TextLength, text);
        _tokenIndex = end;
        Surface.ContentChanged(_response, follow);
        if (_tokenIndex == _tokens.Length)
        {
            StopStream();
            LabStatus.Text = "Local demo complete. j/k move / V select / Space fold / Enter edit draft / Esc return / ,? keys.";
        }
    }

    private void StopStream()
    {
        _stream.Stop();
        StreamButton.Content = "Stream demo";
    }

    private void ToggleFiles(object? sender, RoutedEventArgs args) =>
        FilePane.IsVisible = FilesToggle.IsChecked == true;

    private async void RefreshFiles(object? sender, RoutedEventArgs args)
    {
        if (_root is { } root)
        {
            await OpenWorkspaceAsync(root, refresh: true);
        }
    }

    private string CommentKey() => $"{_root}\0{_path}";

    private void UpdateLoading()
    {
        var loading = _listLoad is not null || _fileLoad is not null;
        FileLoading.IsIndeterminate = loading;
        FileLoading.Opacity = loading ? 1 : 0;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _metrics.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _listLoad?.Cancel();
        _fileLoad?.Cancel();
        StopStream();
        _metrics.Stop();
        base.OnDetachedFromVisualTree(e);
    }
}
