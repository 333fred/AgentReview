using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using CopilotWorkspaces.Core;
using CopilotWorkspaces.Desktop.Editor;

namespace CopilotWorkspaces.Desktop;

public sealed partial class ReviewWindow
{
    private CancellationTokenSource? _transcriptLoad;
    private bool _showingChat;

    private async void SessionTapped(object? sender, TappedEventArgs args)
    {
        if (args.Source is Visual visual
            && visual.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null)
        {
            await OpenSelectedSessionAsync();
        }
    }

    private async Task OpenSelectedSessionAsync()
    {
        if (Sessions.SelectedItem is not CopilotSession session)
        {
            return;
        }

        CancelTranscript();
        using var load = new CancellationTokenSource();
        _transcriptLoad = load;
        ChatTitle.Text = $"Chat / {session.Title}";
        Chat.SetBlocks([]);
        ChatHint.Text = "Loading transcript...";
        ChatHint.IsVisible = true;
        ShowDocument(chat: true);
        Chat.Focus();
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
        _showingChat = chat;
        PrototypeToggle.IsChecked = false;
        UpdateDocumentPane();
    }

    private void UpdateDocumentPane()
    {
        var lab = PrototypeToggle.IsChecked == true;
        Prototype.IsVisible = lab;
        DiffPane.IsVisible = !lab && !_showingChat;
        UpdateHeaderControls();
        ChatPane.IsVisible = !lab && _showingChat;
        DiffTitle.IsVisible = !_showingChat;
        ChatTitle.IsVisible = _showingChat;
        UpdatePullRequestView();
    }
}
