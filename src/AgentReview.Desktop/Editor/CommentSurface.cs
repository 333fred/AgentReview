using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AgentReview.Core;
using AgentReview.Core.Editing;
using AgentReview.Core.Text;

namespace AgentReview.Desktop.Editor;

/// <summary>One GitHub post: an issue or PR body, a conversation comment, a review, or a review comment.</summary>
/// <param name="Subject">The reactable node, or null when GitHub doesn't accept reactions on it.</param>
/// <param name="Editable">The comment node the viewer may edit and delete.</param>
/// <param name="SuggestionBase">The lines a review comment's suggested changes replace, when known.</param>
internal sealed record CommentCardModel(string Heading, string? Body, string? Subject,
    IReadOnlyList<ReactionState> Reactions, string? Editable = null, string? Badge = null, bool Pending = false,
    IReadOnlyList<string>? SuggestionBase = null);

/// <summary>A button in a comment composer. <paramref name="Submit"/> receives the draft text.</summary>
internal sealed record ComposerAction(string Label, Func<string, Task> Submit, bool Accent = false,
    bool AllowEmpty = false, string? Tip = null, bool Writes = true);

/// <summary>Draft text and writes shared by all comment surfaces in a window. Only used on the UI thread.</summary>
internal sealed class CommentDrafts
{
    private readonly Dictionary<string, TaskCompletionSource<string?>> _writes = new(StringComparer.Ordinal);

    public Dictionary<string, string> Text { get; } = new(StringComparer.Ordinal);

    public Task<string?>? PendingWrite(string key) => _writes.GetValueOrDefault(key)?.Task;

    public Task<string?> BeginWrite(string key)
    {
        var write = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _writes.Add(key, write);
        return write.Task;
    }

    public void EndWrite(string key, string? failure)
    {
        var write = _writes[key];
        _writes.Remove(key);
        write.SetResult(failure);
    }
}

/// <summary>
/// Builds comment cards and composers shared by issues, PR conversations, and review threads. A successful write clears
/// its draft and then calls <see cref="Refresh"/>; a failed one is reported and keeps the user's text so they can retry.
/// </summary>
/// <param name="work">The work of the window the surface is in, which its writes and refreshes count toward.</param>
internal sealed class CommentSurface(Action<string> report, CommentDrafts drafts, BackgroundWork? work = null)
{
    public Func<string, string, bool, Task>? React { get; init; }
    public Func<string, string, Task>? Edit { get; init; }
    public Func<string, Task>? Delete { get; init; }
    public Func<string, Func<Task>?>? ResolveLink { get; init; }
    public List<MarkdownCodeFence>? Fences { get; init; }
    public Func<Task>? Refresh { get; init; }

    public Action<string> Report { get; } = report;

    public Border Card(CommentCardModel model, params Control[] footer)
    {
        var header = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
        var heading = Text(model.Heading);
        heading.FontWeight = FontWeight.SemiBold;
        header.Children.Add(heading);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(tools, 1);
        header.Children.Add(tools);
        if (model.Badge is { } badge)
        {
            tools.Children.Add(new Border
            {
                Classes = { "comment-badge" },
                Child = new TextBlock { Text = badge, FontSize = 11, FontWeight = FontWeight.SemiBold },
            });
            if (model.Pending)
                ((Border)tools.Children[^1]).Classes.Add("pending");
        }

        var body = new StackPanel { Spacing = 10 };
        var rendered = MarkdownContent.Render(string.IsNullOrWhiteSpace(model.Body) ? "No text provided." : model.Body,
            ResolveLink, Fences, model.SuggestionBase);
        body.Children.Add(rendered);
        if (model.Editable is { } editable && Edit is { } edit && Delete is { } delete)
        {
            var editButton = Tool("Edit", "Edit this comment");
            var deleteButton = Tool("Delete", "Delete this comment");
            editButton.Click += (_, _) => BeginEdit();
            deleteButton.Click += async (_, _) =>
            {
                // Deleting is permanent on GitHub, so the first click only arms it.
                if (deleteButton.Tag is null)
                {
                    deleteButton.Tag = true;
                    deleteButton.Content = "Confirm delete";
                    deleteButton.Classes.Add("danger");
                    return;
                }

                await Run(deleteButton, () => delete(editable));
            };
            tools.Children.Add(editButton);
            tools.Children.Add(deleteButton);

            void BeginEdit()
            {
                var key = $"edit:{editable}";
                if (!drafts.Text.ContainsKey(key))
                    drafts.Text[key] = model.Body ?? "";
                editButton.IsEnabled = false;
                var index = body.Children.IndexOf(rendered);
                Control? composer = null;
                composer = Composer(key, "Edit comment", [
                    new("Save", async text =>
                    {
                        await edit(editable, text);
                    }, Accent: true),
                    new("Cancel", _ =>
                    {
                        drafts.Text.Remove(key);
                        body.Children.Remove(composer!);
                        body.Children.Insert(index, rendered);
                        editButton.IsEnabled = true;
                        return Task.CompletedTask;
                    }, AllowEmpty: true, Writes: false),
                ], suggestion: model.SuggestionBase);
                body.Children.RemoveAt(index);
                body.Children.Insert(index, composer);
                var editor = composer.FindDescendantOfType<DraftEditor>();
                Avalonia.Threading.Dispatcher.UIThread.Post(() => editor?.Focus(), Avalonia.Threading.DispatcherPriority.Loaded);
            }

            // A refresh rebuilds the card; reopen an edit that was in progress.
            if (drafts.Text.ContainsKey($"edit:{editable}"))
                BeginEdit();
        }

        if (model.Subject is { } subject && React is not null)
            body.Children.Add(Reactions(subject, model.Reactions));
        else if (model.Reactions.Any(reaction => reaction.Count > 0))
            body.Children.Add(Muted(string.Join(" · ", model.Reactions.Where(reaction => reaction.Count > 0)
                .Select(reaction => $"{ReactionState.Emoji(reaction.Content)} {reaction.Count}")), 12));

        foreach (var control in footer)
            body.Children.Add(control);

        var card = new Border
        {
            Classes = { "issue-post" },
            Child = new StackPanel
            {
                Children =
                {
                    new Border { Classes = { "issue-post-header" }, Child = header },
                    new Border { Classes = { "issue-post-body" }, Child = body },
                },
            },
        };
        if (model.Pending)
            card.Classes.Add("pending");
        return card;
    }

    /// <summary>GitHub-style reaction pills: existing reactions toggle the viewer's own, and a picker adds new ones.</summary>
    public WrapPanel Reactions(string subject, IReadOnlyList<ReactionState> reactions)
    {
        var panel = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        foreach (var reaction in reactions.Where(reaction => reaction.Count > 0))
        {
            var pill = new ToggleButton
            {
                Classes = { "reaction" },
                Content = $"{ReactionState.Emoji(reaction.Content)} {reaction.Count.ToString(CultureInfo.CurrentCulture)}",
                IsChecked = reaction.ViewerHasReacted,
            };
            ToolTip.SetTip(pill, reaction.ViewerHasReacted ? "Remove your reaction" : "Add this reaction");
            pill.Click += async (_, _) =>
            {
                // The pill reflects GitHub's state, which the refresh after the write brings back.
                pill.IsChecked = reaction.ViewerHasReacted;
                await Run(pill, () => React!(subject, reaction.Content, !reaction.ViewerHasReacted));
            };
            panel.Children.Add(pill);
        }

        var picker = new WrapPanel { ItemSpacing = 4, LineSpacing = 4, MaxWidth = 220 };
        var add = new Button { Classes = { "reaction", "addReaction" }, Content = "☺ +" };
        ToolTip.SetTip(add, "Add a reaction");
        var flyout = new Flyout { Content = picker, Placement = PlacementMode.TopEdgeAlignedLeft };
        add.Flyout = flyout;
        foreach (var content in ReactionState.All)
        {
            var existing = reactions.FirstOrDefault(reaction => reaction.Content == content);
            var choice = new Button { Classes = { "reaction" }, Content = ReactionState.Emoji(content) };
            ToolTip.SetTip(choice, existing?.ViewerHasReacted == true ? "Remove your reaction" : "React");
            choice.Click += async (_, _) =>
            {
                flyout.Hide();
                await Run(add, () => React!(subject, content, existing?.ViewerHasReacted != true));
            };
            picker.Children.Add(choice);
        }

        panel.Children.Add(add);
        return panel;
    }

    /// <summary>
    /// A Vim editor with actions. It opens in Insert mode; Ctrl+S or Ctrl+Enter runs the first action, and Esc in
    /// Normal mode runs a Cancel action or returns focus to the pane. A successful action clears the draft; a failed
    /// one keeps it and shows why. With <paramref name="suggestion"/>, the lines a review comment applies to, a button
    /// inserts a GitHub suggested change that starts from them.
    /// </summary>
    public StackPanel Composer(string key, string placeholder, IReadOnlyList<ComposerAction> actions, string? note = null,
        IReadOnlyList<string>? suggestion = null)
    {
        var document = new VersionedDocument(DraftText());
        var box = new DraftEditor(document)
        {
            Placeholder = placeholder,
            GrowsWithContent = true,
            MinHeight = 72,
            MaxHeight = 320,
            Tag = key,
        };
        box.Select(document.TextLength, document.TextLength);
        box.StatusChanged += Report;
        Avalonia.Automation.AutomationProperties.SetName(box, placeholder);
        document.Changed += change =>
        {
            // A composer a refresh replaced can still finish a late edit, such as a clipboard put; it no longer owns the draft.
            if (!box.IsAttachedToVisualTree() || box.IsReadOnly)
                return;
            var text = change.Snapshot.Text.Text;
            if (text.Length == 0)
                drafts.Text.Remove(key);
            else
                drafts.Text[key] = text;
        };
        var frame = new Border { Classes = { "composer-editor" }, Child = box };
        var progress = Muted("Posting…", 12);
        progress.IsVisible = false;
        var error = new SelectableTextBlock { Classes = { "composer-error" }, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var buttons = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        var panel = new StackPanel { Classes = { "composer" }, Spacing = 8 };
        var all = new List<Button>();
        foreach (var action in actions)
        {
            var button = new Button { Content = action.Label };
            if (action.Accent)
                button.Classes.Add("accent");
            if (action.Tip is { } tip)
                ToolTip.SetTip(button, tip);
            button.Click += async (_, _) => await Submit(action);
            all.Add(button);
            buttons.Children.Add(button);
        }

        box.KeyOverride = key =>
        {
            if (key is "<C-CR>" or "<C-s>" && actions.Count > 0)
            {
                Start(Submit(actions[0]));
                return true;
            }

            if (key == "<C-g>" && suggestion is not null)
            {
                InsertSuggestion();
                return true;
            }

            return false;
        };
        box.EscapeInNormal = async () =>
        {
            if (actions.FirstOrDefault(action => action is { Writes: false, AllowEmpty: true }) is { } cancel)
                await Submit(cancel);
            else
                FocusPane(box);
        };
        // :w sends like Ctrl+S. :q closes like Esc, which discards the draft, so it needs ! when there's text.
        box.CommandHandler = command =>
        {
            switch (command.Name)
            {
                case "write" or "wq" or "xit" when command.Argument.Length > 0:
                    Report("A comment can't be written to a file. Use :w alone to send it.");
                    return true;
                case "write" or "wq" or "xit" when actions.Count > 0:
                    Start(Submit(actions[0]));
                    return true;
                case "quit" when !command.Bang && !string.IsNullOrWhiteSpace(box.Text):
                    Report("The draft has text. Use :q! to discard it, or :w to send it.");
                    return true;
                case "quit":
                    box.EscapeInNormal?.Invoke();
                    return true;
                default:
                    return false;
            }
        };
        if (note is not null)
            panel.Children.Add(Muted(note, 12));
        if (suggestion is not null)
        {
            var suggest = new Button { Classes = { "ghost", "cardTool" }, Content = "± Suggest change", HorizontalAlignment = HorizontalAlignment.Left };
            ToolTip.SetTip(suggest, "Insert a suggested change for these lines (Ctrl+G)");
            suggest.Click += (_, _) => InsertSuggestion();
            panel.Children.Add(suggest);
            all.Add(suggest);
        }

        panel.Children.Add(frame);
        panel.Children.Add(progress);
        panel.Children.Add(error);
        panel.Children.Add(buttons);
        if (drafts.PendingWrite(key) is { } write)
            Start(ObserveWriteAsync(write));
        return panel;

        string DraftText() => drafts.Text.GetValueOrDefault(key, "");

        void SetWriting(bool writing)
        {
            foreach (var button in all)
                button.IsEnabled = !writing;
            box.IsReadOnly = writing;
            progress.IsVisible = writing;
            if (writing)
                error.IsVisible = false;
        }

        async Task ObserveWriteAsync(Task<string?> write)
        {
            SetWriting(true);
            var failure = await write;
            SetWriting(false);
            if (failure is not null)
                ShowError(failure);
            else
            {
                var text = DraftText();
                if (box.Text != text)
                    box.Text = text;
                box.StartInsert();
            }
        }

        void InsertSuggestion()
        {
            if (box.IsReadOnly)
                return;

            var text = box.Text;
            var caret = Math.Clamp(box.CaretIndex, 0, text.Length);
            var before = caret == 0 || text[caret - 1] == '\n' ? "" : "\n";
            var block = $"{before}```suggestion\n{string.Join('\n', suggestion!)}\n```\n";
            // Leave the caret on the suggested lines' first line, ready to edit them.
            box.Insert(caret, block, caret + before.Length + "```suggestion\n".Length);
            box.Focus();
        }

        void Start(Task submit)
        {
            if (work is null)
                _ = submit;
            else
                work.Track(submit);
        }

        async Task Submit(ComposerAction action)
        {
            using var busy = work?.Begin();
            // Keyboard shortcuts bypass the buttons, and refresh can rebuild this composer before it finishes.
            if (box.IsReadOnly || drafts.PendingWrite(key) is not null)
                return;
            var text = box.Text;
            if (!action.AllowEmpty && string.IsNullOrWhiteSpace(text))
            {
                ShowError("Write something first.");
                return;
            }

            string? message = null;
            Start(ObserveWriteAsync(drafts.BeginWrite(key)));
            try
            {
                try
                {
                    await action.Submit(text);
                }
                catch (Exception failure) when (IsExpected(failure))
                {
                    message = Describe(failure);
                    return;
                }

                drafts.Text.Remove(key);
                if (action.Writes && Refresh is not null)
                {
                    var hadFocus = box.IsKeyboardFocusWithin;
                    var root = TopLevel.GetTopLevel(box);
                    await Refresh();
                    // The refresh rebuilds the pane; keep typing in the composer that replaced this one.
                    if (hadFocus && root is not null && !box.IsAttachedToVisualTree())
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (root.FocusManager?.GetFocusedElement() is null or ScrollViewer or TopLevel
                                && root.GetVisualDescendants().OfType<DraftEditor>().FirstOrDefault(editor => Equals(editor.Tag, key)) is { } replacement)
                                replacement.Focus();
                        }, DispatcherPriority.Loaded);
                    }
                }
            }
            finally
            {
                drafts.EndWrite(key, message);
            }
        }

        void ShowError(string message)
        {
            error.Text = message;
            error.IsVisible = true;
        }
    }

    /// <summary>Leaves a composer for the scrolling pane around it, where the pane's keys work again.</summary>
    private static void FocusPane(Control composer)
    {
        if (composer.GetVisualAncestors().OfType<DocumentSurface>().FirstOrDefault() is { } surface)
            surface.Focus();
        else if (composer.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault() is { } pane)
        {
            pane.Focusable = true;
            pane.Focus();
        }
    }

    /// <summary>Runs a write from <paramref name="source"/>, disabling it meanwhile, then refreshes or reports a failure.</summary>
    public async Task Run(Control source, Func<Task> action)
    {
        using var busy = work?.Begin();
        source.IsEnabled = false;
        try
        {
            await action();
        }
        catch (Exception failure) when (IsExpected(failure))
        {
            Report(Describe(failure));
            return;
        }
        finally
        {
            source.IsEnabled = true;
        }

        if (Refresh is not null)
            await Refresh();
    }

    public static bool IsExpected(Exception error) => error is CommandException or IOException or JsonException
        or UnauthorizedAccessException or ArgumentException or InvalidOperationException;

    public static string Describe(Exception error) => error is GitHubAuthException
        ? "GitHub sign-in expired. Renew it and try again; your text is kept."
        : error.Message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? error.Message;

    public static SelectableTextBlock Text(string text, double size = 13) =>
        new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };

    public static SelectableTextBlock Muted(string text, double size = 13)
    {
        var block = Text(text, size);
        block.Bind(SelectableTextBlock.ForegroundProperty, new DynamicResourceExtension("Base04"));
        return block;
    }

    private static Button Tool(string label, string tip)
    {
        var button = new Button { Classes = { "ghost", "cardTool" }, Content = label };
        ToolTip.SetTip(button, tip);
        return button;
    }
}
