using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using AgentReview.Core;
using AgentReview.Core.Hotlist;

namespace AgentReview.Desktop;

/// <summary>
/// Edits the saved hotlist rule sets. Edits are kept as the raw text typed, so invalid values stay visible with their
/// errors until they're fixed, and only rules that validate are handed to the store.
/// </summary>
internal sealed class HotlistRulesEditor : UserControl
{
    internal sealed class TitleDraft(string text, HotlistTitleMatch match)
    {
        public string Text { get; set; } = text;

        public HotlistTitleMatch Match { get; set; } = match;
    }

    internal sealed class RuleSetDraft(HotlistRepositoryKey key, string repository, string eligibilityTeam,
        IEnumerable<string> mentionAuthorTeams, IEnumerable<TitleDraft> titles)
    {
        public HotlistRepositoryKey Key { get; } = key;

        public string Repository { get; } = repository;

        public string EligibilityTeam { get; set; } = eligibilityTeam;

        public List<string> MentionAuthorTeams { get; } = [.. mentionAuthorTeams];

        public List<TitleDraft> Titles { get; } = [.. titles];

        public static RuleSetDraft From(HotlistRuleSet ruleSet, string? repository = null) => new(ruleSet.Key,
            repository ?? ruleSet.Repository, ruleSet.EligibilityTeam.ToString(),
            ruleSet.MentionAuthorTeams.Select(team => team.ToString()),
            ruleSet.AutomatedTitles.Select(title => new TitleDraft(title.Text, title.Match)));
    }

    private static readonly string[] s_matchNames = ["Start of title", "Whole title"];

    private readonly HotlistRulesStore _store;
    private readonly List<RuleSetDraft> _drafts = [];
    private readonly Dictionary<(RuleSetDraft, string), SelectableTextBlock> _errorBlocks = [];
    private readonly StackPanel _ruleSets = new() { Spacing = 12 };
    private readonly ComboBox _addChoices = new() { MinWidth = 240, PlaceholderText = "Repository" };
    private readonly Button _add = new() { Content = "Add rule set" };
    private readonly Button _save = new() { Content = "Save", Classes = { "accent" } };
    private readonly SelectableTextBlock _status = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private IReadOnlyList<RepositoryRecord> _catalog = [];
    private List<RepositoryRecord> _eligible = [];
    private bool _dirty;
    private bool _valid = true;

    public HotlistRulesEditor(HotlistRulesStore store, IReadOnlyList<RepositoryRecord> catalog)
    {
        _store = store;
        _catalog = catalog;
        Avalonia.Automation.AutomationProperties.SetName(_addChoices, "Repository for new rule set");
        _add.Click += (_, _) => AddSelected();
        _save.Click += (_, _) => Save();
        Bind(_status, "Red");

        var load = store.Load();
        if (load.Rules is not { } rules)
        {
            LoadError = load.Error;
            _status.Text = load.Error;
            _status.IsVisible = true;
            Content = _status;
            return;
        }

        _drafts.AddRange(rules.RuleSets.Select(ruleSet => RuleSetDraft.From(ruleSet)));
        Content = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                _ruleSets,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _addChoices, _add } },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _save } },
                _status,
            },
        };
        Rebuild();
    }

    /// <summary>Why the saved rules couldn't be loaded; nothing can be edited or saved while it's set.</summary>
    public string? LoadError { get; }

    public bool IsDirty => _dirty;

    /// <summary>Whether every edit is valid, so the rules can be saved.</summary>
    public bool IsValid => _valid;

    internal IReadOnlyList<RuleSetDraft> Drafts => _drafts;

    /// <summary>The catalog repositories a rule set can be added for: GitHub.com ones without one.</summary>
    internal IReadOnlyList<RepositoryRecord> AddChoices => _eligible;

    internal ComboBox AddChoicesBox => _addChoices;

    internal Button AddButton => _add;

    internal Button SaveButton => _save;

    internal SelectableTextBlock Status => _status;

    /// <summary>Updates the repositories rule sets can be added for, keeping every edit.</summary>
    public void SetCatalog(IReadOnlyList<RepositoryRecord> catalog)
    {
        _catalog = catalog;
        if (LoadError is null)
            Rebuild();
    }

    /// <summary>Saves the edits, keeping them for another try when they're invalid or the save fails.</summary>
    public void Save()
    {
        if (LoadError is not null || !Validate(out var rules))
            return;

        try
        {
            _store.Save(rules!);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowStatus($"The hotlist rules couldn't be saved: {error.Message}", "Red");
            return;
        }

        _dirty = false;
        ShowStatus("Saved.", "Base04");
        UpdateCommands();
    }

    internal void Add(RepositoryRecord repository)
    {
        var key = new HotlistRepositoryKey(repository.Host!, repository.GitHubId!.Value);
        var name = $"{repository.Owner}/{repository.Name}";
        _drafts.Add(key == HotlistRuleSet.Roslyn.Key
            ? RuleSetDraft.From(HotlistRuleSet.Roslyn, name)
            : new(key, name, "", [], []));
        Changed(rebuild: true);
    }

    internal void Remove(RuleSetDraft draft)
    {
        _drafts.Remove(draft);
        Changed(rebuild: true);
    }

    /// <summary>The visible error for a field of a rule set, such as <c>AutomatedTitles[1]</c>.</summary>
    internal SelectableTextBlock? ErrorFor(RuleSetDraft draft, string field) =>
        _errorBlocks.TryGetValue((draft, field), out var block) && block.IsVisible ? block : null;

    internal Control CardFor(RuleSetDraft draft) => _ruleSets.Children.OfType<Control>().Single(card => card.Tag == draft);

    private void AddSelected()
    {
        if (_addChoices.SelectedIndex is var index and >= 0 && index < _eligible.Count)
            Add(_eligible[index]);
    }

    private void Changed(bool rebuild = false)
    {
        _dirty = true;
        _status.IsVisible = false;
        if (rebuild)
            Rebuild();
        else
            Validate(out _);
    }

    private bool Validate(out HotlistRules? rules)
    {
        foreach (var block in _errorBlocks.Values)
            block.IsVisible = false;

        var ruleSets = new List<HotlistRuleSet>();
        foreach (var draft in _drafts)
        {
            var ruleSet = HotlistRuleSet.Create(draft.Key.Host, draft.Key.Id, draft.Repository, draft.EligibilityTeam,
                draft.MentionAuthorTeams, draft.Titles.Select(title => new HotlistTitleEntry(title.Text, title.Match)),
                out var errors);
            foreach (var error in errors)
            {
                // Host, ID and name errors come from the repository itself rather than a field the user can edit.
                var field = _errorBlocks.ContainsKey((draft, error.Field)) ? error.Field : "Repository";
                var block = _errorBlocks[(draft, field)];
                block.Text = block.IsVisible ? block.Text + " " + error.Message : error.Message;
                block.IsVisible = true;
            }
            if (ruleSet is not null)
                ruleSets.Add(ruleSet);
        }

        rules = ruleSets.Count == _drafts.Count ? HotlistRules.Create(ruleSets, out _) : null;
        _valid = rules is not null;
        UpdateCommands();
        return _valid;
    }

    private void UpdateCommands()
    {
        _save.IsEnabled = _dirty && _valid;
        _add.IsEnabled = _eligible.Count > 0;
    }

    private void ShowStatus(string text, string brush)
    {
        _status.Text = text;
        _status.IsVisible = true;
        Bind(_status, brush);
    }

    private void Rebuild()
    {
        var configured = _drafts.Select(draft => draft.Key).ToHashSet();
        _eligible = [.. _catalog
            .Where(repository => string.Equals(repository.Host, HotlistRuleSet.GitHubHost, StringComparison.OrdinalIgnoreCase) &&
                repository is { GitHubId: > 0, Owner: not null, Name: not null } &&
                !configured.Contains(new(repository.Host!, repository.GitHubId.Value)))
            .DistinctBy(repository => repository.GitHubId)
            .OrderBy(repository => $"{repository.Owner}/{repository.Name}", StringComparer.OrdinalIgnoreCase)];
        _addChoices.ItemsSource = _eligible.Select(repository => $"{repository.Owner}/{repository.Name}").ToArray();
        _addChoices.SelectedIndex = _eligible.Count > 0 ? 0 : -1;

        var inCatalog = _catalog
            .Where(repository => repository.Host is not null && repository.GitHubId is not null)
            .Select(repository => new HotlistRepositoryKey(repository.Host!, repository.GitHubId!.Value))
            .ToHashSet();
        _errorBlocks.Clear();
        _ruleSets.Children.Clear();
        if (_drafts.Count == 0)
            _ruleSets.Children.Add(Text("No repositories have hotlist rules.", "Base04"));
        foreach (var draft in _drafts)
            _ruleSets.Children.Add(Card(draft, inCatalog.Contains(draft.Key)));
        Validate(out _);
    }

    private Control Card(RuleSetDraft draft, bool inCatalog)
    {
        var remove = new Button { Content = "Remove rule set", VerticalAlignment = VerticalAlignment.Top };
        remove.Click += (_, _) => Remove(draft);
        var header = new DockPanel { Children = { remove, Heading(draft.Repository) } };
        DockPanel.SetDock(remove, Dock.Right);
        var panel = new StackPanel { Spacing = 6, Children = { header } };
        if (!inCatalog)
            panel.Children.Add(Text("This repository isn't in the catalog. Its rules still apply.", "Base04"));
        panel.Children.Add(Error(draft, "Repository"));

        panel.Children.Add(Text("Eligibility team", "Base05"));
        panel.Children.Add(Field(draft.EligibilityTeam, "Eligibility team", text => draft.EligibilityTeam = text));
        panel.Children.Add(Error(draft, "EligibilityTeam"));

        panel.Children.Add(Text("Mention-author teams", "Base05"));
        for (var i = 0; i < draft.MentionAuthorTeams.Count; i++)
        {
            var index = i;
            panel.Children.Add(Row(Field(draft.MentionAuthorTeams[i], $"Mention-author team {i + 1}",
                text => draft.MentionAuthorTeams[index] = text), () => draft.MentionAuthorTeams.RemoveAt(index)));
            panel.Children.Add(Error(draft, $"MentionAuthorTeams[{i}]"));
        }
        panel.Children.Add(AddRow("Add team", () => draft.MentionAuthorTeams.Add("")));

        panel.Children.Add(Text("Automated update titles", "Base05"));
        for (var i = 0; i < draft.Titles.Count; i++)
        {
            var title = draft.Titles[i];
            var index = i;
            var match = new ComboBox { ItemsSource = s_matchNames, SelectedIndex = title.Match == HotlistTitleMatch.Whole ? 1 : 0, Width = 140 };
            Avalonia.Automation.AutomationProperties.SetName(match, $"Title {i + 1} match");
            match.SelectionChanged += (_, _) =>
            {
                title.Match = match.SelectedIndex == 1 ? HotlistTitleMatch.Whole : HotlistTitleMatch.Prefix;
                Changed();
            };
            var text = Field(title.Text, $"Title {i + 1}", value => title.Text = value);
            var row = new DockPanel { Children = { match, text } };
            DockPanel.SetDock(match, Dock.Left);
            match.Margin = new(0, 0, 8, 0);
            panel.Children.Add(Row(row, () => draft.Titles.RemoveAt(index)));
            panel.Children.Add(Error(draft, $"AutomatedTitles[{i}]"));
        }
        panel.Children.Add(AddRow("Add title", () => draft.Titles.Add(new("", HotlistTitleMatch.Prefix))));

        var card = new Border { Tag = draft, Padding = new(12), CornerRadius = new(6), BorderThickness = new(1), Child = panel };
        card.Bind(Border.BackgroundProperty, this.GetResourceObservable("Base01"));
        card.Bind(Border.BorderBrushProperty, this.GetResourceObservable("Base02"));
        return card;
    }

    private TextBox Field(string text, string name, Action<string> update)
    {
        var box = new TextBox { Text = text };
        Avalonia.Automation.AutomationProperties.SetName(box, name);
        // TextChanged is posted, so a save in the meantime would miss the edit.
        box.PropertyChanged += (_, args) =>
        {
            if (args.Property != TextBox.TextProperty)
                return;
            update(box.Text ?? "");
            Changed();
        };
        return box;
    }

    private Control Row(Control content, Action remove)
    {
        var button = new Button { Content = "Remove", Margin = new(8, 0, 0, 0) };
        button.Click += (_, _) =>
        {
            remove();
            Changed(rebuild: true);
        };
        var row = new DockPanel { Children = { button, content } };
        DockPanel.SetDock(button, Dock.Right);
        return row;
    }

    private Button AddRow(string label, Action add)
    {
        var button = new Button { Content = label };
        button.Click += (_, _) =>
        {
            add();
            Changed(rebuild: true);
        };
        return button;
    }

    private SelectableTextBlock Error(RuleSetDraft draft, string field)
    {
        var block = Text("", "Red");
        block.IsVisible = false;
        _errorBlocks[(draft, field)] = block;
        return block;
    }

    private SelectableTextBlock Heading(string text)
    {
        var block = Text(text, "Base06");
        block.FontWeight = FontWeight.SemiBold;
        return block;
    }

    private SelectableTextBlock Text(string text, string brush)
    {
        var block = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        Bind(block, brush);
        return block;
    }

    private void Bind(SelectableTextBlock block, string brush) =>
        block.Bind(SelectableTextBlock.ForegroundProperty, this.GetResourceObservable(brush));
}
