using System.Net;
using System.Text.Json.Nodes;
using AgentReview.Core;
using AgentReview.Core.Hotlist;
using AgentReview.Core.Notifications;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    /// <summary>A comment by m, of the mention team but not the eligibility team, mentioning the viewer, octo.</summary>
    private const string TeamMention =
        """{"author":{"login":"m"},"bodyHTML":"<p><a class=\"user-mention notranslate\" href=\"https://github.com/octo\">@octo</a> why?</p>"}""";

    private static string MentionedPr(int number) =>
        $$"""{"id":"PR_{{number}}","state":"OPEN","title":"t","bodyHTML":"","author":{"login":"author"},"reviews":{{HotlistConnection()}},"comments":{{HotlistConnection(TeamMention)}},"timelineItems":{{HotlistConnection()}},"reviewThreads":{{HotlistConnection()}}}""";

    /// <summary>A GraphQL answer for rules with a mention team: the eligibility team has a and b, the mention team m.</summary>
    private static HttpResponseMessage TwoTeamAnswer(string prs, string errors = "")
    {
        static string Team(string members) => """{"team":{"id":"T","members":""" + HotlistConnection(members) + "}}";
        return FakeNotificationsApi.Json("""{"data":{"r0":{"databaseId":901,""" + prs + "},\"t0\":" + Team("""{"login":"a"},{"login":"b"}""")
            + ",\"t1\":" + Team("""{"login":"m"}""") + "}" + errors + "}");
    }

    /// <summary>Writes version 1 rules for else/renamed by hand, as builds before the rules moved to Settings saved them.</summary>
    private static string WriteVersion1Rules(string database, string team, bool mentions)
    {
        var path = Path.ChangeExtension(database, ".hotlist-rules.json");
        File.WriteAllText(path, $$"""
            {
              "version": 1,
              "ruleSets": [
                {
                  "host": "github.com",
                  "repositoryId": 901,
                  "repository": "else/renamed",
                  "eligibilityTeam": "{{team}}",
                  "mentionAuthorTeams": [{{(mentions ? "\"org/mentors\"" : "")}}],
                  "automatedTitles": []
                }
              ]
            }
            """);
        return path;
    }

    private (ReviewWindow Window, DiscoveryDestination Page) RulesFileWindow(FakeNotificationsApi api, string database, string rulesPath)
    {
        var rules = new HotlistRulesStore(rulesPath);
        var window = new ReviewWindow(null, new TargetGitHub().Service(), new WorkspaceCatalogStore(database), sessions: Sessions,
            watchers: Watches.Service, time: Time, discovery: [api.Provider(Time, rules: rules)], hotlistRules: rules)
        {
            Width = 1000,
            Height = 900,
            LaunchTargetUri = _ => Task.FromResult(true),
        };
        window.Show();
        return (window, Page(window, "Notifications"));
    }

    /// <summary>Queues one load whose unread feed and all-threads feed differ, then GraphQL's answer.</summary>
    private static void QueueSplitLoad(FakeNotificationsApi api, string[] unread, string[] all, Func<Task<HttpResponseMessage>> answer)
    {
        api.User();
        api.User();
        api.On(FakeNotificationsApi.Page(1), () => FakeNotificationsApi.Json($"[{string.Join(',', unread)}]"));
        api.On(FakeNotificationsApi.AllPage(1), () => FakeNotificationsApi.Json($"[{string.Join(',', all)}]"));
        api.On(FakeNotificationsApi.GraphQL, answer);
    }

    private static bool HotlistViewShown(ReviewWindow window) =>
        DiscoveryContentOf(window).GetVisualDescendants().OfType<Control>()
            .Any(control => control.Classes.Contains("hotlistView") && control.IsEffectivelyVisible);

    private static bool InboxViewShown(ReviewWindow window) =>
        DiscoveryContentOf(window).GetVisualDescendants().OfType<ItemsControl>().Any(list => list.IsEffectivelyVisible);

    /// <summary>The shown row whose title is <paramref name="title"/>: the bordered row around its text.</summary>
    private static Border RowTitled(ReviewWindow window, string title) =>
        DiscoveryContentOf(window).GetVisualDescendants().OfType<SelectableTextBlock>()
            .Single(text => text.Text == title && text.IsEffectivelyVisible)
            .GetVisualAncestors().OfType<Border>().First(row => row.Child is Grid);

    private static Button RowNamed(Border row, string name) =>
        row.GetVisualDescendants().OfType<Button>().Single(button => AutomationProperties.GetName(button) == name);

    private static string[] RowButtonNames(Border row) =>
        [.. row.GetVisualDescendants().OfType<Button>().Select(button => AutomationProperties.GetName(button) ?? "")];

    private static void PressSpace(ReviewWindow window)
    {
        window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
    }

    private static void PressEnter(ReviewWindow window) => window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);

    [TestMethod]
    public Task SearchAppliesToTheListTheCheckboxShows() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        string[] unread =
        [
            FakeNotificationsApi.Thread("1", title: "Alpha fix", updated: "2026-01-03T00:00:00Z"),
            FakeNotificationsApi.Thread("2", title: "Beta docs", updated: "2026-01-02T00:00:00Z"),
            HotlistThread("11", "Shared fix"),
        ];
        // Gamma is read, so only the hotlist, which reads every thread, has it.
        string[] all = [HotlistThread("11", "Shared fix"), HotlistThread("12", "Gamma fix", Pr43, unread: false)];
        var prs = $"\"p42\":{HotlistPr(42)},\"p43\":{HotlistPr(43)}";
        QueueSplitLoad(api, unread, all, () => Task.FromResult(HotlistAnswer(prs)));
        var (window, page, _) = HotlistWindow(api);
        string[] Counts() => [.. ContentTexts(window).Where(text => text.EndsWith(" notifications", StringComparison.Ordinal)
            || text.EndsWith(" notification", StringComparison.Ordinal) || text.EndsWith(" pull request", StringComparison.Ordinal) || text.EndsWith(" pull requests", StringComparison.Ordinal))];
        try
        {
            await ShowNotifications(window, page);
            Assert.IsFalse(HotlistToggle(window)!.IsChecked == true, "The inbox is shown first.");
            await TypeQuery(window, "Gamma");
            Assert.Contains("No unread notifications match.", ContentTexts(window));
            Assert.DoesNotContain("Gamma fix", ContentTexts(window));
            Assert.IsEmpty(Counts(), "No rows, so no count.");

            ShowHotlist(window);
            Assert.IsTrue(HotlistViewShown(window));
            CollectionAssert.IsSubsetOf(new[] { "Gamma fix" }, HotlistTexts(window));
            Assert.DoesNotContain("Shared fix", HotlistTexts(window));
            CollectionAssert.AreEqual(new[] { "1 pull request" }, Counts());

            await TypeQuery(window, "fix");
            CollectionAssert.IsSubsetOf(new[] { "Gamma fix", "Shared fix" }, HotlistTexts(window));
            CollectionAssert.AreEqual(new[] { "2 pull requests" }, Counts());
            ShowHotlist(window, false);
            Assert.IsTrue(InboxViewShown(window));
            CollectionAssert.AreEqual(new[] { "1", "11" }, ShownThreadIds(window));
            CollectionAssert.AreEqual(new[] { "2 notifications" }, Counts());
            Assert.AreEqual("fix", QueryInput(window).Text);

            ShowHotlist(window);
            await TypeQuery(window, "zzz");
            Assert.Contains("No hotlist pull requests match.", HotlistTexts(window));
            await TypeQuery(window, "reason:nope");
            Assert.IsNotNull(QueryError(window));
            Assert.IsFalse(HotlistViewShown(window) || InboxViewShown(window), "An invalid query shows no list in the hotlist.");
            ShowHotlist(window, false);
            Assert.IsNotNull(QueryError(window));
            Assert.IsFalse(HotlistViewShown(window) || InboxViewShown(window), "Nor in the inbox.");

            // The view and query are kept by the page's next content, after leaving and returning.
            ShowHotlist(window);
            await TypeQuery(window, "Gamma");
            var content = DiscoveryContentOf(window).Content;
            QueueSplitLoad(api, unread, [.. all, HotlistThread("13", "Gamma later", "https://api.github.com/repos/else/renamed/pulls/44")],
                () => Task.FromResult(HotlistAnswer(prs + $",\"p44\":{HotlistPr(44)}")));
            await ShowSettingsPage(window, true);
            await ShowSettingsPage(window, false);
            await Settle(window, page);
            Assert.AreNotSame(content, DiscoveryContentOf(window).Content, "The page's content was replaced.");
            Assert.IsTrue(HotlistToggle(window)!.IsChecked == true);
            Assert.IsTrue(HotlistViewShown(window));
            Assert.AreEqual("Gamma", QueryInput(window).Text);
            CollectionAssert.IsSubsetOf(new[] { "Gamma fix", "Gamma later" }, HotlistTexts(window));
            CollectionAssert.AreEqual(new[] { "2 pull requests" }, Counts());
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("check then load", DisplayName = "Checked before the load ends")]
    [DataRow("load then check", DisplayName = "Checked once the load replaced the content")]
    [DataRow("check, clear, load", DisplayName = "Checked and cleared before the load ends")]
    public Task TheCheckboxDecidesTheListTheNextContentShows(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", HotlistThread("11", "Change"));
        var (window, page, _) = HotlistWindow(api);
        try
        {
            await ShowNotifications(window, page);
            var content = DiscoveryContentOf(window).Content;
            // A newer pull request, so the load's content replaces the page's.
            var held = HoldHotlistLoad(api, [HotlistThread("11", "Change"), HotlistThread("12", "Newer", Pr43)]);
            var asked = api.Sent.Count(url => url == FakeNotificationsApi.GraphQL);
            window.FindControl<Button>("DiscoveryRefresh")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.GraphQL) == asked + 1, window);
            Assert.AreSame(content, DiscoveryContentOf(window).Content, "The load is held.");

            var wanted = order != "check, clear, load";
            if (order != "load then check")
            {
                ShowHotlist(window);
                Assert.IsTrue(HotlistViewShown(window));
                if (!wanted)
                    ShowHotlist(window, false);
            }
            held.SetResult(HotlistAnswer($"\"p42\":{HotlistPr(42)},\"p43\":{HotlistPr(43)}"));
            await Settle(window, page);
            Assert.AreNotSame(content, DiscoveryContentOf(window).Content, "The load replaced the content.");
            if (order == "load then check")
                ShowHotlist(window);

            Assert.AreEqual(wanted, HotlistToggle(window)!.IsChecked == true, "The checkbox shows the last choice.");
            Assert.AreEqual(wanted, HotlistViewShown(window), "The hotlist is shown as last chosen.");
            Assert.AreEqual(!wanted, InboxViewShown(window), "The inbox is shown as last chosen.");
            if (wanted)
                CollectionAssert.IsSubsetOf(new[] { "Change", "Newer" }, HotlistTexts(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task RulesSavedByEarlierBuildsApplyAndSettingsSaveTheNextOnes() => s_session.Dispatch(async Task<bool> () =>
    {
        var database = SeedCatalog(new WorkspaceCatalog([], [new WorkspaceRecord(Guid.NewGuid(), "W", [])]));
        var path = WriteVersion1Rules(database, "org/team", mentions: true);
        var written = File.ReadAllText(path);
        // What this build saves for the same rules is what the file holds, so the file is in the format on disk today.
        var resaved = Path.ChangeExtension(database, ".resaved.json");
        new HotlistRulesStore(resaved).Save(new HotlistRulesStore(path).Load().Rules!);
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(written), JsonNode.Parse(File.ReadAllText(resaved))),
            $"The handwritten file matches the saved format: {File.ReadAllText(resaved)}");

        var api = new FakeNotificationsApi();
        QueueHotlistLoad(api, () => Task.FromResult(TwoTeamAnswer($"\"p42\":{MentionedPr(42)}")), [HotlistThread("11", "Change", reason: "mention")]);
        var (window, page) = RulesFileWindow(api, database, path);
        try
        {
            await ShowNotifications(window, page);
            StringAssert.Contains(api.GraphQLQueries.Last(), "organization(login:\"org\"){team(slug:\"team\")");
            ShowHotlist(window);
            CollectionAssert.IsSubsetOf(new[] { "Change", "Mentioned by the team before you reviewed." }, HotlistTexts(window),
                "Both the eligibility and mention teams the file names apply.");

            await ShowSettingsPage(window, true);
            var editor = window.HotlistEditorForTesting!;
            var draft = editor.Drafts.Single();
            Assert.AreEqual("org/team", HotlistBox(editor, draft, "Eligibility team").Text);
            HotlistBox(editor, draft, "Eligibility team").Text = "org/other";
            HotlistClick(editor.SaveButton);
            Assert.IsFalse(editor.IsDirty);
            var saved = JsonNode.Parse(File.ReadAllText(path))!;
            Assert.AreEqual(1, (int)saved["version"]!);
            Assert.AreEqual("org/other", (string?)saved["ruleSets"]![0]!["eligibilityTeam"], "Settings save to the same file.");

            var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            QueueHotlistLoad(api, () => held.Task, [HotlistThread("11", "Change", reason: "mention")]);
            var asked = api.Sent.Count(url => url == FakeNotificationsApi.GraphQL);
            await ShowSettingsPage(window, false);
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.GraphQL) == asked + 1, window);
            StringAssert.Contains(api.GraphQLQueries.Last(), "organization(login:\"org\"){team(slug:\"other\")");
            Assert.IsTrue(HotlistToggle(window)!.IsChecked == true);
            Assert.Contains(NotificationsProvider.RulesChangedMessage, HotlistTexts(window), "Results under the old rules are withdrawn.");
            Assert.DoesNotContain("Change", HotlistTexts(window));

            held.SetResult(TwoTeamAnswer($"\"p42\":{MentionedPr(42)}"));
            await Settle(window, page);
            Assert.Contains("Change", HotlistTexts(window));
            Assert.DoesNotContain(NotificationsProvider.RulesChangedMessage, HotlistTexts(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task SettingsKeepTheListsAndEveryRuleReachableInTheSmallestWindow() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueLongHotlist(api, 3);
        var (window, page, _) = HotlistWindow(api, otherRuleSets: 2);
        try
        {
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            await ShowNotifications(window, page);
            Assert.AreEqual(new Size(780, 480), window.ClientSize);
            await ShowSettingsPage(window, true);
            foreach (var name in new[] { "SavedWorkspaces", "RepositoryList" })
            {
                var list = window.FindControl<ListBox>(name)!;
                var viewport = list.GetVisualDescendants().OfType<ScrollViewer>().First().Viewport.Height;
                Assert.IsTrue(viewport > 0, $"{name} keeps room to show its items: {viewport}.");
            }
            var settings = window.FindControl<ScrollViewer>("SettingsScroll")!;
            var rules = RulesScrollOf(window);
            Assert.IsTrue(rules.Bounds.Height > 0 && rules.Bounds.Height <= settings.Viewport.Height + 0.5,
                $"The rules scroll within Settings: {rules.Bounds.Height} of {settings.Viewport.Height}.");

            var editor = window.HotlistEditorForTesting!;
            // An edit, so Save can be reached.
            HotlistBox(editor, editor.Drafts[^1], "Eligibility team").Text = "org/edited";
            await IdleAsync(window);
            Assert.IsTrue(editor.SaveButton.IsEnabled);
            var done = window.FindControl<Grid>("SettingsPage")!.GetVisualDescendants().OfType<Button>().Single(button => button.Content as string == "Done");
            done.Focus(NavigationMethod.Tab);
            await IdleAsync(window);
            Control[] stops = [.. editor.GetVisualDescendants().OfType<Control>()
                .Where(control => control is TextBox || control == editor.SaveButton).Where(control => control.IsEffectivelyVisible)];
            Assert.IsTrue(stops.OfType<TextBox>().Count() >= 3, "Every rule set's fields are checked.");
            foreach (var stop in stops)
                await TabTo(window, stop);
            Assert.AreSame(editor.SaveButton, FocusedIn(window));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(0, DisplayName = "Rules below Settings' view")]
    [DataRow(4, DisplayName = "4px of the field in Settings' view")]
    public Task ARuleFieldIsntShownWhileSettingsScrollTheRulesOutOfView(int visible) => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueLongHotlist(api, 3);
        var (window, page, _) = HotlistWindow(api, otherRuleSets: 2);
        try
        {
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            await ShowNotifications(window, page);
            await ShowSettingsPage(window, true);
            var settings = window.FindControl<ScrollViewer>("SettingsScroll")!;
            var rules = RulesScrollOf(window);
            var editor = window.HotlistEditorForTesting!;
            var field = HotlistBox(editor, editor.Drafts[0], "Eligibility team");

            // The field at the top of the rules' view, and the rules' top that far above the bottom of Settings' view.
            settings.Offset = default;
            rules.Offset = new(0, field.TranslatePoint(default, (Visual)rules.Content!)!.Value.Y);
            await IdleAsync(window);
            var below = InWindow(rules, window).Top - InWindow(settings, window).Bottom;
            Assert.IsGreaterThan(visible, below, "Settings starts with the rules out of view.");
            settings.Offset = new(0, below + visible);
            await IdleAsync(window);
            Assert.AreEqual(InWindow(settings, window).Bottom - visible, InWindow(rules, window).Top, 1,
                $"The rules at {InWindow(rules, window)} start {visible}px above the bottom of Settings' view at {InWindow(settings, window)}.");
            Assert.AreEqual(InWindow(rules, window).Top, InWindow(field, window).Top, 1, "The field is at the top of the rules' view.");
            Assert.IsGreaterThan(visible + 2, field.Bounds.Height, "Most of the field is out of view.");
            Assert.IsFalse(FullyShown(window, field), "A field mostly out of Settings' view isn't shown.");

            await AssertReachable(window, field, "rule field brought into view");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false, DisplayName = "Refreshed")]
    [DataRow(true, DisplayName = "Polled")]
    public Task TheFilteredHotlistSurvivesItsNextLoad(bool poll) => s_session.Dispatch(async Task<bool> () =>
    {
        const string Pr44 = "https://api.github.com/repos/else/renamed/pulls/44";
        const string Pr45 = "https://api.github.com/repos/else/renamed/pulls/45";
        var api = new FakeNotificationsApi();
        var prs = $"\"p42\":{HotlistPr(42)},\"p43\":{HotlistPr(43)}";
        string[] threads = [HotlistThread("11", "Fix parser"), HotlistThread("12", "Docs", Pr43)];
        QueueHotlistLoad(api, prs, threads);
        var (window, page, _) = HotlistWindow(api);
        string[] Counts() => [.. ContentTexts(window).Where(text => text.EndsWith(" pull request", StringComparison.Ordinal) || text.EndsWith(" pull requests", StringComparison.Ordinal))];
        try
        {
            await ShowNotifications(window, page);
            ShowHotlist(window);
            await TypeQuery(window, "fix");
            Assert.Contains("Fix parser", HotlistTexts(window));
            Assert.DoesNotContain("Docs", HotlistTexts(window));
            CollectionAssert.AreEqual(new[] { "1 pull request" }, Counts());

            var content = DiscoveryContentOf(window).Content;
            QueueHotlistLoad(api, prs + $",\"p44\":{HotlistPr(44)},\"p45\":{HotlistPr(45)}",
                [.. threads, HotlistThread("13", "Fix lexer", Pr44), HotlistThread("14", "Readme", Pr45)]);
            var asked = api.Sent.Count(url => url == FakeNotificationsApi.GraphQL);
            if (poll)
                Time.Advance(TimeSpan.FromMinutes(5));
            else
                ClickNamed(window, "DiscoveryRefresh");
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.GraphQL) == asked + 1, window);
            await Settle(window, page);
            Assert.AreNotSame(content, DiscoveryContentOf(window).Content, "The load replaced the content.");

            Assert.IsTrue(HotlistToggle(window)!.IsChecked == true, "The box stays checked.");
            Assert.IsTrue(HotlistViewShown(window), "The hotlist stays shown.");
            Assert.AreEqual("fix", QueryInput(window).Text);
            var texts = HotlistTexts(window);
            CollectionAssert.IsSubsetOf(new[] { "Fix parser", "Fix lexer" }, texts, "The new match is shown.");
            Assert.DoesNotContain("Docs", texts);
            Assert.DoesNotContain("Readme", texts, "The new pull request that doesn't match stays filtered out.");
            CollectionAssert.AreEqual(new[] { "2 pull requests" }, Counts());
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task TheHotlistCheckboxIsReachedAndUsedFromTheKeyboard() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", HotlistThread("11", "Change"));
        var (window, page, _) = HotlistWindow(api);
        try
        {
            await ShowNotifications(window, page);
            FilterOf(window).Focus(NavigationMethod.Tab);
            await IdleAsync(window);
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            await IdleAsync(window);
            var toggle = HotlistToggle(window)!;
            Assert.AreSame(toggle, FocusedIn(window), $"Tab goes from the filter to the checkbox, not {Describe(FocusedIn(window))}.");
            Assert.AreEqual("Show hotlist", AutomationProperties.GetName(toggle));

            PressSpace(window);
            await IdleAsync(window);
            Assert.IsTrue(toggle.IsChecked == true && HotlistViewShown(window), "Space shows the hotlist.");
            Assert.AreSame(toggle, FocusedIn(window), "The checkbox keeps the focus.");
            PressSpace(window);
            await IdleAsync(window);
            Assert.IsTrue(toggle.IsChecked != true && InboxViewShown(window), "Space again shows the inbox.");

            await TabUntil(window, focused => focused is Button and not CheckBox, "the first row's action");
            Assert.AreSame(RowNamed(RowTitled(window, "Change"), "Open Change"), FocusedIn(window), "The list follows the checkbox.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task HotlistRowActionsWorkFromTheKeyboard() => s_session.Dispatch(async Task<bool> () =>
    {
        var api = new FakeNotificationsApi();
        string[] threads = [HotlistThread("11", "Newest"), HotlistThread("12", "Hidden", Pr43)];
        const string Forbidden = ""","errors":[{"type":"FORBIDDEN","message":"no","path":["r0","p43"]}]""";
        QueueHotlistLoad(api, () => Task.FromResult(HotlistAnswer($"\"p42\":{HotlistPr(42)},\"p43\":null", Forbidden)), threads);
        var (window, page, _) = HotlistWindow(api);
        try
        {
            await ShowNotifications(window, page);
            ShowHotlist(window);
            CollectionAssert.AreEqual(new[] { "Retry checking Hidden" }, RowButtonNames(RowTitled(window, "Hidden")),
                "An undecided row offers checking again in place of Open.");

            api.On(MarkUrl("11"), () => new HttpResponseMessage(HttpStatusCode.BadGateway));
            await TabTo(window, RowNamed(RowTitled(window, "Newest"), "Open Newest"));
            PressEnter(window);
            await WaitFor(() => TargetViewShown(window) && Marks(api, "11") == 1, window);
            QueueHotlistLoad(api, () => Task.FromResult(HotlistAnswer($"\"p42\":{HotlistPr(42)},\"p43\":null", Forbidden)), threads);
            ClickShownDestination(window);
            await Settle(window, page);
            // Checked before HotlistTexts, which would check the box itself.
            Assert.IsTrue(HotlistToggle(window)!.IsChecked == true, "Returning keeps the box checked.");
            Assert.IsTrue(HotlistViewShown(window), "Returning keeps the hotlist shown.");
            await WaitFor(() => HotlistTexts(window).Contains("Couldn't mark as read. GitHub returned HTTP 502."), window);
            var names = RowButtonNames(RowTitled(window, "Newest"));
            Assert.AreEqual(1, names.Count(name => name == "Retry marking Newest as read"), "One retry.");

            api.On(MarkUrl("11"), () => new HttpResponseMessage(HttpStatusCode.ResetContent));
            await TabTo(window, RowNamed(RowTitled(window, "Newest"), "Retry marking Newest as read"));
            PressEnter(window);
            await WaitFor(() => Marks(api, "11") == 2 && !HotlistRowDot(window, "Newest"), window);
            await IdleAsync(window);
            Assert.IsFalse(TargetViewShown(window), "Retrying only marks it.");
            Assert.DoesNotContain("Couldn't mark as read. GitHub returned HTTP 502.", HotlistTexts(window));

            QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)},\"p43\":{HotlistPr(43)}", threads);
            var asked = api.Sent.Count(url => url == FakeNotificationsApi.GraphQL);
            await TabTo(window, RowNamed(RowTitled(window, "Hidden"), "Retry checking Hidden"));
            PressEnter(window);
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.GraphQL) == asked + 1, window);
            await Settle(window, page);
            Assert.IsTrue(HotlistToggle(window)!.IsChecked == true && HotlistViewShown(window), "Checking again keeps the hotlist shown.");
            Assert.IsFalse(HotlistTexts(window).Any(text => text.StartsWith("Can't tell yet", StringComparison.Ordinal)), "Checking again decided it.");
            CollectionAssert.AreEqual(new[] { "Open Hidden" }, RowButtonNames(RowTitled(window, "Hidden")));

            QueueHotlistLoad(api, () => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)), threads);
            page.Refresh();
            await Settle(window, page);
            Assert.IsTrue(HotlistToggle(window)!.IsChecked == true && HotlistViewShown(window), "A failed refresh keeps the hotlist shown.");
            Assert.IsTrue(HotlistTexts(window).Any(text => text.StartsWith("Couldn't refresh the hotlist", StringComparison.Ordinal)));
            QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)},\"p43\":{HotlistPr(43)},\"p44\":{HotlistPr(44)}",
                [.. threads, HotlistThread("13", "Added", "https://api.github.com/repos/else/renamed/pulls/44")]);
            var retry = DiscoveryContentOf(window).GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == "Retry loading the hotlist" && button.IsEffectivelyVisible);
            await TabTo(window, retry);
            asked = api.Sent.Count(url => url == FakeNotificationsApi.GraphQL);
            PressEnter(window);
            await WaitFor(() => api.Sent.Count(url => url == FakeNotificationsApi.GraphQL) == asked + 1, window);
            await Settle(window, page);
            Assert.IsTrue(HotlistToggle(window)!.IsChecked == true && HotlistViewShown(window), "Retrying the load keeps the hotlist shown.");
            Assert.Contains("Added", HotlistTexts(window), "The retried load's new pull request is shown.");
            Assert.IsFalse(HotlistTexts(window).Any(text => text.StartsWith("Couldn't refresh the hotlist", StringComparison.Ordinal)));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task InboxRowsAddAndCreateWorkspacesAfterTheHotlistWasShown() => s_session.Dispatch(async Task<bool> () =>
    {
        var dest = new WorkspaceRecord(Guid.NewGuid(), "Dest", []);
        var database = SeedCatalog(new WorkspaceCatalog([], [dest]));
        var lookups = new TargetLookups();
        lookups.Answer("repositories/113", """{"id":113,"full_name":"org/dest"}""");
        lookups.Answer("repos/org/dest/issues/7", ItemJson("org/dest", 7, "Fix", pullRequest: true));
        lookups.Answer("repos/org/dest/issues/3", ItemJson("org/dest", 3, "Crash"));
        var api = new FakeNotificationsApi();
        QueueHotlistLoad(api, $"\"p42\":{HotlistPr(42)}", HotlistThread("11", "Change"), PullThread("1", 113, "org/dest", 7, "Fix"),
            FakeNotificationsApi.Thread("2", "Issue", "org/dest", "Crash", 113, "https://api.github.com/repos/org/dest/issues/3"));
        var window = HandoffWindow(database, lookups, notifications: api.Provider(Time, rules: HotlistRulesIn(database)));
        window.Width = 1000;
        window.Height = 700;
        window.Show();
        var page = Page(window, "Notifications");
        try
        {
            await ShowNotifications(window, page);
            ShowHotlist(window);
            Assert.IsTrue(HotlistViewShown(window));
            ShowHotlist(window, false);

            CollectionAssert.AreEqual(new[] { "Dest" }, await AddFromRowAsync(window, "Fix", "Dest"));
            await WaitFor(() => Settled(window, "1") && Items(Saved(database), dest.Id).Length == 2, window);

            await TabTo(window, RowButton(window, "Create a workspace from Crash")!);
            PressSpace(window);
            await WaitFor(() => Saved(database).Workspaces.Count() == 2, window);
            await IdleAsync(window);
            var saved = Saved(database);
            var repository = saved.Repositories.Single();
            CollectionAssert.AreEqual(new (WorkspaceItemKind, Guid?, int?)[]
                { (WorkspaceItemKind.Repository, repository.Id, null), (WorkspaceItemKind.PullRequest, repository.Id, 7) },
                Items(saved, dest.Id));
            var created = saved.Workspaces.Single(workspace => workspace.Id != dest.Id);
            CollectionAssert.AreEqual(new (WorkspaceItemKind, Guid?, int?)[]
                { (WorkspaceItemKind.Repository, repository.Id, null), (WorkspaceItemKind.Issue, repository.Id, 3) },
                Items(saved, created.Id));
            Assert.AreEqual(0, Marks(api), "Neither reads it.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}
