using System.Text.Json;
using Avalonia.Controls;
using AgentReview.Core;
using AgentReview.Desktop.Editor;

namespace AgentReview.Desktop;

public sealed partial class ReviewWindow
{
    private CancellationTokenSource? _transcriptLoad;
    private bool _showingChat;
    private bool _showingIssue;
    private CopilotSession? _shownSession;

    private async Task OpenSessionAsync(CopilotSession session)
    {
        ReserveNavigation();
        CancelTranscript();
        using var load = new CancellationTokenSource();
        _transcriptLoad = load;
        _shownSession = session;
        ChatTitle.Text = $"Chat / {session.Title}";
        Chat.SetBlocks([]);
        ChatHint.Text = _startingChats.ContainsKey(session.Id)
            ? "Chat opened in your terminal. Refresh sessions after Copilot finishes starting."
            : "Loading transcript...";
        ChatHint.IsVisible = true;
        ShowDocument(chat: true);
        SelectItemTab(session);
        Chat.Focus();
        if (_startingChats.ContainsKey(session.Id))
        {
            _transcriptLoad = null;
            return;
        }
        try
        {
            var blocks = await Task.Run(async () =>
            {
                var entries = await _sessionCatalog.ReadTranscriptAsync(session, load.Token);
                return DocumentComposition.Transcript(entries, load.Token);
            }, load.Token);
            if (_transcriptLoad == load)
            {
                Chat.SetBlocks(blocks);
                ChatHint.IsVisible = blocks.Count == 0;
                ChatHint.Text = "This session has no transcript entries to display.";
            }
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            if (_transcriptLoad == load)
            {
                ChatHint.Text = $"Couldn't load the local transcript: {OneLine(error.Message)}";
            }
        }
        finally
        {
            if (_transcriptLoad == load)
            {
                _transcriptLoad = null;
            }
        }
    }

    private void CancelTranscript()
    {
        var previous = _transcriptLoad;
        _transcriptLoad = null;
        previous?.Cancel();
    }

    private void ShowDocument(bool chat)
    {
        _showingIssue = false;
        _showingChat = chat;
        UpdateDocumentPane();
    }

    /// <summary>Whether the pull request or file is the current item, rather than a chat or issue.</summary>
    private bool DocumentShown => !_showingChat && !_showingIssue;

    /// <summary>
    /// Gives the chat and issue panes tabs while they have something loaded, points the header at the current item,
    /// and, when <paramref name="activate"/>, shows that item's pane.
    /// </summary>
    private void UpdateDocumentPane(bool activate = true)
    {
        ChatPane.IsVisible = _shownSession is not null;
        IssuePane.IsVisible = _shownIssue is not null;
        DiffTitleArea.IsVisible = DocumentShown;
        ChatTitle.IsVisible = _showingChat;
        IssueTitle.IsVisible = _showingIssue;
        if (activate)
            Dock.Activate(_showingIssue ? Panes.Issue : _showingChat ? Panes.Chat : Panes.Document);
        RecordCurrentVisit();
        UpdateHeaderControls();
        UpdateDiffViewBar();
        UpdateItemMenuButton();
        UpdatePullRequestView();
    }

    /// <summary>The current item: the pull request, chat, or issue focused or opened last.</summary>
    private object? ShownItem => _showingIssue && _shownIssue is { } issue ? issue
        : _showingChat ? _shownSession
        : _shownReview?.Request;

    private void UpdateItemMenuButton() => ItemMenuButton.IsVisible = ShownItem is { } item
        && (DescribeItem(item) is not null || TargetMenuView(item) is not null);

    private void OpenItemMenu(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (ShownItem is not { } item || ItemMenuEntries(item) is not { Count: > 0 } entries)
        {
            return;
        }

        var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var entry in entries)
        {
            menu.Items.Add(entry);
        }

        menu.Open(ItemMenuButton);
    }
}
