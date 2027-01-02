using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AgentReview.Core;
using AgentReview.Desktop.Docking;
using AgentReview.Desktop.Editor;
using AgentReview.Desktop.Palette;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private const string TargetSecret = "ghp_TargetSecret123";

    /// <summary>gh for repository 901, now <c>else/renamed</c>, which no catalog record knows by that name.</summary>
    private sealed class TargetGitHub
    {
        public ConcurrentQueue<string> Commands { get; } = new();
        /// <summary>The cancellation each command was given, by command line, so a test can see whether its work was given up.</summary>
        public ConcurrentDictionary<string, CancellationToken> Tokens { get; } = new();
        public ConcurrentDictionary<string, Func<Task<string>>> Overrides { get; } = new();
        public ConcurrentDictionary<string, string> Remotes { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>When set, the next issue or pull request details load signals and waits for it.</summary>
        public (TaskCompletionSource Waiting, TaskCompletionSource Release)? ItemGate { get; set; }

        /// <summary>When set, the next issue or pull request details load fails with it, after any gate.</summary>
        public Exception? ItemFailure { get; set; }

        /// <summary>One step per issue or pull request details load, in order: it signals, waits, then fails if it has a failure.</summary>
        public ConcurrentQueue<(TaskCompletionSource Waiting, TaskCompletionSource Release, Exception? Failure)> ItemLoads { get; } = new();

        /// <summary>The commit of the viewer's last review of pull request 42, so the app looks up who the viewer is.</summary>
        public char? Reviewed { get; init; }

        /// <summary>The state the details of pull request 42 report, and whether they report it as a draft.</summary>
        public string? PullRequestState { get; set; }
        public bool Draft { get; set; }
        public string IssueState { get; set; } = "OPEN";

        /// <summary>The issues the details of pull request 42 link, or null to leave them out as when GitHub can't list them.</summary>
        public string? LinkedIssues { get; set; } = """[{"url":"https://github.com/else/renamed/issues/7"}]""";

        /// <summary>Who opened every item the lookup describes, or null for an account GitHub no longer names.</summary>
        public string? ItemAuthor { get; set; } = "author";

        /// <summary>The pull request fixture behind everything this fake doesn't answer itself, such as its diff.</summary>
        public MovingPullRequest Moving { get; private set; } = null!;

        /// <summary>A checkout of pull request 42 at its head, which the fixture behind it describes.</summary>
        public string? Worktree { get; init; }

        public ReviewService Service()
        {
            Moving = new MovingPullRequest { Reviewed = Reviewed, Worktree = Worktree };
            var pullRequest = Moving.Service().Run;
            return new ReviewService(async (directory, program, args, token) =>
            {
                var line = $"{program} {string.Join(' ', args)}";
                Commands.Enqueue($"{directory}|{line}");
                Tokens[line] = token;
                foreach (var (key, response) in Overrides)
                    if (line.EndsWith(key, StringComparison.Ordinal))
                        return await response();
                // The held item load ignores cancellation, so it really does finish after the view is left.
                if (ItemGate is { } gate && args is ["issue" or "pr", "view", ..])
                {
                    ItemGate = null;
                    gate.Waiting.TrySetResult();
                    await gate.Release.Task;
                }
                if (args is ["issue" or "pr", "view", _, "--repo", _, "--json", var loaded] && loaded != "closingIssuesReferences"
                    && ItemLoads.TryDequeue(out var step))
                {
                    step.Waiting.TrySetResult();
                    await step.Release.Task;
                    if (step.Failure is { } stepFailure)
                        throw stepFailure;
                }
                if (ItemFailure is { } itemFailure && args is ["issue" or "pr", "view", ..])
                {
                    ItemFailure = null;
                    throw itemFailure;
                }
                // The shown pull request's details link issue 7, as they did when it loaded; a fresh lookup finds 9.
                if (args is ["pr", "view", _, "--repo", _, "--json", var fields] && fields != "closingIssuesReferences"
                    && fields.Contains("closingIssuesReferences", StringComparison.Ordinal))
                {
                    var details = JsonNode.Parse(await pullRequest(directory, program, args, token))!;
                    if (LinkedIssues is { } linked)
                        details["closingIssuesReferences"] = JsonNode.Parse(linked);
                    else
                        details.AsObject().Remove("closingIssuesReferences");
                    if (PullRequestState is { } state)
                        details["state"] = state;
                    details["isDraft"] = Draft;
                    return details.ToJsonString();
                }
                return (program, args) switch
                {
                    ("gh", ["api", "--hostname", "github.com", "repositories/901"]) => """{"id":901,"full_name":"else/renamed"}""",
                    ("gh", ["api", "--hostname", "github.com", "repositories/903"]) => """{"id":903,"full_name":"else/third"}""",
                    ("gh", ["api", "--hostname", "github.com", "repos/else/renamed"]) => """{"id":901,"full_name":"else/renamed"}""",
                    ("gh", ["api", "--hostname", "github.com", "repos/else/third"]) => """{"id":903,"full_name":"else/third"}""",
                    ("gh", ["api", "--hostname", var host, var endpoint]) when endpoint.Split('/') is ["repos", var owner, var name, "issues", var number] =>
                        $$"""{"number":{{number}},"title":"Item {{number}}","user":{{(ItemAuthor is { } login ? $$"""{"login":"{{login}}"}""" : "null")}},"html_url":"https://{{host}}/{{owner}}/{{name}}/{{(number == "42" ? "pull" : "issues")}}/{{number}}"{{(number == "42" ? ""","pull_request":{}""" : "")}}}""",
                    ("gh", ["api", "graphql", ..]) when IsLinkedIssuesQuery(args, out var repository, out var number, out _) =>
                        repository == "github.com/else/renamed" && number == 42
                            ? LinkedIssuesPage(901, 42, [(901, "else/renamed", 9)])
                            : throw new CommandException($"Linked issues were asked of {repository}, not the name verified by ID."),
                    ("gh", ["pr", "view", _, "--repo", var other, "--json", "closingIssuesReferences"]) =>
                        throw new CommandException($"Linked issues were asked of {other} by name, not with its verified ID."),
                    ("gh", ["issue", "view", var number, ..]) => $$"""{"number":{{number}},"title":"Item {{number}}","state":"{{IssueState}}","body":"Body"}""",
                    ("gh", ["pr" or "issue", "list", ..]) => "[]",
                    ("git", ["rev-parse", "--show-toplevel"]) => directory + "\n",
                    ("git", ["remote"]) => "origin\n",
                    ("git", ["remote", "get-url", "origin"]) when Remotes.TryGetValue(directory, out var remote) => remote + "\n",
                    _ => await pullRequest(directory, program, args, token),
                };
            });
        }
    }

    private static GitHubItemTarget Target(int number = 9, long id = 901, string host = "github.com", string hint = "old/hint") =>
        new(host, id, number, number == 42 ? WorkspaceItemKind.PullRequest : WorkspaceItemKind.Issue, "Listed",
            hint, new Uri($"https://{host}/{hint}/issues/{number}"));

    /// <summary>The bytes of every store opening a target mustn't write: the catalog, layouts and listing cache.</summary>
    private static string StoreBytes(string database) => string.Join(",", new[] { "", ".layouts", ".cache" }
        .Select(kind => kind.Length == 0 ? database : Path.ChangeExtension(database, kind + ".db"))
        .SelectMany(path => new[] { path, path + "-wal" })
        .Select(path =>
        {
            if (!File.Exists(path))
                return "-";
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(stream));
        }));

    private static string? DiscoveryStatusOf(ReviewWindow window) =>
        window.FindControl<SelectableTextBlock>("DiscoveryStatus")!.Text;

    private static bool TargetViewShown(ReviewWindow window) =>
        window.FindControl<Grid>("WorkspacePage")!.IsVisible && !window.FindControl<Border>("DiscoveryPage")!.IsVisible;

    private (ReviewWindow Window, string Database) TargetWindow(TargetGitHub github, WorkspaceCatalog catalog,
        Func<Uri, Task<bool>>? launch = null)
    {
        var database = SeedCatalog(catalog);
        var window = new ReviewWindow(null, github.Service(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time) { LaunchTargetUri = launch ?? (_ => Task.FromResult(true)) };
        window.Show();
        return (window, database);
    }

    [TestMethod]
    [DataRow(9)]
    [DataRow(42)]
    public Task UnknownRepositoryTargetOpensByIdWithoutSaving(int number) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var (window, database) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            Assert.AreEqual("Notifications", ShownDestination(window));
            var before = StoreBytes(database);

            var result = await window.OpenGitHubTargetAsync(Target(number));
            await IdleAsync(window);

            Assert.AreEqual(TargetOpenOutcome.Opened, result.Outcome, result.Message);
            Assert.IsTrue(TargetViewShown(window));
            Assert.AreEqual("Notifications", window.FindControl<TextBlock>("WorkspaceTitle")!.Text);
            Assert.AreEqual("github.com/else/renamed", window.FindControl<TextBlock>("RepositoryLabel")!.Text);
            Assert.IsInstanceOfType<IDiscoveryDestination>(window.FindControl<ListBox>("DiscoveryRail")!.SelectedItem);
            Assert.IsNull(window.FindControl<ListBox>("WorkspaceRail")!.SelectedItem);
            Assert.AreEqual(number == 42 ? "#42 Item 42" : "#9 Item 9", number == 42
                ? window.FindControl<TextBlock>("DiffTitle")!.Text : window.FindControl<TextBlock>("IssueTitle")!.Text);
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            Assert.AreEqual(1, tabs.ItemCount);
            Assert.AreSame(tabs.Items[0], tabs.SelectedItem);

            var commands = github.Commands.Select(command => command[(command.IndexOf('|') + 1)..]).ToArray();
            Assert.AreEqual("gh api --hostname github.com repositories/901", commands[0], "The repository resolves by ID first.");
            Assert.IsFalse(commands.Any(command => command.Contains("old/hint", StringComparison.Ordinal)), "The hint is never looked up.");
            Assert.IsFalse(commands.Any(command => command.StartsWith("git ", StringComparison.Ordinal)), "No checkout is used.");
            Assert.IsTrue(commands.Where(command => command.Contains(" --repo ", StringComparison.Ordinal))
                .All(command => command.Contains(" --repo github.com/else/renamed ", StringComparison.Ordinal)),
                "Every item request names the repository GitHub verified by ID: " + string.Join("; ", commands));
            Assert.AreEqual(before, StoreBytes(database), "Opening a target must not write the catalog, layouts or cache.");

            // Returning to the destination ends the view and its repository context.
            var rail = window.FindControl<ListBox>("DiscoveryRail")!;
            var row = rail.GetVisualDescendants().OfType<ListBoxItem>().First(item => item.IsSelected);
            var center = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(center, MouseButton.Left, RawInputModifiers.None);
            await IdleAsync(window);
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.AreEqual(before, StoreBytes(database));
            using var store = new WorkspaceCatalogStore(database);
            Assert.AreEqual(0, store.Load().Repositories.Length);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("git: not a git repository")]
    [DataRow("")]
    public Task CheckoutFailureAfterLeavingIsSuperseded(string failure) => s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-checkout-").FullName;
        var github = new TargetGitHub();
        var (waiting, release) = (new TaskCompletionSource(), new TaskCompletionSource());
        // The checkout check ignores cancellation, so it fails only after the user has left the destination.
        github.Overrides["git rev-parse --show-toplevel"] = async () =>
        {
            waiting.TrySetResult();
            await release.Task;
            throw failure.Length == 0 ? new IOException("The folder is gone.") : new CommandException(failure);
        };
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, database) = TargetWindow(github, catalog);
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            var before = StoreBytes(database);

            var opening = window.OpenGitHubTargetAsync(Target());
            await WaitForSignal(waiting.Task);
            SelectDestination(window, "Insertions and flows");
            release.SetResult();
            var result = await WaitForSignal(opening);
            await IdleAsync(window);

            Assert.AreEqual(TargetOpenOutcome.Superseded, result.Outcome, result.Message);
            Assert.AreEqual("Insertions and flows", ShownDestination(window));
            Assert.IsFalse(TargetViewShown(window));
            Assert.IsNull(DiscoveryStatusOf(window));
            Assert.AreEqual(before, StoreBytes(database));
            return true;
        }
        finally
        {
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task TargetReusesOnlyTheCheckoutWithItsHostAndId() => s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-identity-").FullName;
        var (renamed, sameName, otherHost) = (Path.Combine(root, "renamed"), Path.Combine(root, "same-name"), Path.Combine(root, "other-host"));
        var github = new TargetGitHub();
        github.Remotes[renamed] = "https://github.com/else/renamed.git";
        github.Remotes[sameName] = "https://github.com/else/renamed.git";
        github.Remotes[otherHost] = "https://ghe.example.com/else/renamed.git";
        // The other host's record comes first, so a lookup that ignored the host would find it.
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "ghe.example.com", "else", "renamed", otherHost, GitHubId: 901));
        (catalog, var old) = catalog.AddRepository(new(Guid.NewGuid(), "github.com", "else", "old-name", renamed, GitHubId: 901));
        (catalog, _) = catalog.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", sameName, GitHubId: 902));
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(old.Id)]);
        var (window, database) = TargetWindow(github, catalog.AddWorkspace(main));
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            var before = StoreBytes(database);
            github.Commands.Clear();

            var result = await window.OpenGitHubTargetAsync(Target());
            await IdleAsync(window);

            Assert.AreEqual(TargetOpenOutcome.Opened, result.Outcome, result.Message);
            var commands = github.Commands.ToArray();
            Assert.IsTrue(commands.Any(command => command.StartsWith(renamed + "|gh issue view 9 --repo github.com/else/renamed",
                StringComparison.OrdinalIgnoreCase)), "The renamed record's checkout loads the issue.");
            Assert.IsFalse(commands.Any(command => command.StartsWith(sameName + "|", StringComparison.OrdinalIgnoreCase)
                || command.StartsWith(otherHost + "|", StringComparison.OrdinalIgnoreCase)), "Other records' checkouts aren't used.");
            Assert.AreEqual(before, StoreBytes(database), "The renamed record isn't renamed by opening.");

            // Choosing the workspace again is an ordinary switch away from the target.
            SelectWorkspace(window, main.Id);
            await IdleAsync(window);
            Assert.AreEqual("Main", ShownWorkspace(window));
            Assert.IsNull(ShownDestination(window));
            Assert.IsTrue(window.FindControl<Button>("AddWorkspaceItemsButton")!.IsVisible);
            return true;
        }
        finally
        {
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(42, true)]
    [DataRow(42, false)]
    [DataRow(9, true)]
    public Task GoToFilesInATargetSearchItsCheckoutOrItsPullRequest(int number, bool checkout) => s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-goto-").FullName;
        var github = new TargetGitHub();
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var catalog = WorkspaceCatalog.Empty;
        if (checkout)
            (catalog, _) = catalog.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", []);
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(main));
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            // Every directory git is asked about lists this, so a file list from a directory that isn't a checkout would show it.
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0");
            var opened = await window.OpenGitHubTargetAsync(Target(number));
            Assert.AreEqual(TargetOpenOutcome.Opened, opened.Outcome, opened.Message);
            await IdleAsync(window);
            Assert.IsTrue(TargetViewShown(window));
            var pullRequestPaths = window.FindControl<ListBox>("ReviewFiles")!.Items.OfType<ReviewBrowserItem>()
                .Where(item => !item.IsOverview && !item.IsDirectory && item.Change != FileChange.Deleted)
                .Select(item => item.Path).Order(StringComparer.Ordinal).ToArray();

            var palette = window.FindControl<GoToPalette>("GoTo")!;
            List<GoToItem> Files() => [.. palette.Results.Items.OfType<GoToItem>()];
            bool ShowsNoCheckout() => palette.GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.IsEffectivelyVisible && text.Text == "Files need a local checkout or an open pull request.");
            Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
            if (checkout)
            {
                await WaitFor(() => Files() is [{ Text: "Checkout.cs", Detail: "" }], window);
            }
            else
            {
                Assert.AreNotEqual(0, pullRequestPaths.Length);
                await WaitFor(() => Files().Count == pullRequestPaths.Length, window);
                await IdleAsync(window);
                CollectionAssert.AreEqual(pullRequestPaths, Files().Select(item => item.Text).Order(StringComparer.Ordinal).ToArray());
                Assert.IsTrue(Files().All(item => item.Detail == "else/renamed"), "Only the pull request's own files are listed.");
            }
            Assert.IsFalse(ShowsNoCheckout());
            palette.Close(restoreFocus: false);

            // The target's checkout isn't searched once the target is left.
            SelectWorkspace(window, main.Id);
            await IdleAsync(window);
            Assert.AreEqual("Main", ShownWorkspace(window));
            Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
            await WaitFor(() => ShowsNoCheckout(), window);
            Assert.AreEqual(0, Files().Count);
            return true;
        }
        finally
        {
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("shown")]
    [DataRow("read fails")]
    [DataRow("issue fails first")]
    public Task AFileChosenInATargetOwnsItOverItsFirstLoad(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-goto-open-").FullName;
        File.WriteAllText(Path.Combine(root, "Checkout.cs"), "class Checkout {}\n");
        var github = new TargetGitHub();
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(Guid.NewGuid(), "Main", [])));
        var issue = (Waiting: Signal(), Release: Signal());
        var read = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0");
            github.Overrides["--json id,number,title,author,labels,state,stateReason,body,comments,createdAt,closedAt,assignees,milestone,reactionGroups"] =
                HeldOnce(issue.Waiting, issue.Release, "", LeakyFailure("other"));
            var opening = window.OpenGitHubTargetAsync(Target());
            await WaitForSignal(issue.Waiting.Task);
            if (order == "issue fails first")
            {
                window.BeforeGoToRead = async () =>
                {
                    read.Waiting.TrySetResult();
                    await read.Release.Task;
                };
            }

            Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == "Checkout.cs", window);
            // The listed file is removed after it's offered, so choosing it reads nothing.
            if (order == "read fails")
                File.Delete(Path.Combine(root, "Checkout.cs"));
            KeyInput.Send(palette.Query, "<CR>");
            if (order == "issue fails first")
                await WaitForSignal(read.Waiting.Task);
            var goTo = window.GoToOpenTask!;
            bool ShowsFile() => window.FindControl<TextBlock>("DiffTitle")!.Text == "Checkout.cs";
            if (order != "issue fails first")
            {
                await WaitForSignal(goTo);
                Assert.AreEqual(order == "shown", ShowsFile());
                if (order == "read fails")
                    StringAssert.StartsWith(window.FindControl<TextBlock>("Status")!.Text, "Couldn't open Checkout.cs");
            }

            issue.Release.SetResult();
            var result = await opening;
            read.Release.TrySetResult();
            await WaitForSignal(goTo);
            await IdleAsync(window);

            if (order == "shown")
            {
                Assert.AreEqual(TargetOpenOutcome.Superseded, result.Outcome, result.Message);
                Assert.IsTrue(TargetViewShown(window), "The file chosen in the view keeps it.");
                Assert.IsTrue(ShowsFile());
                Assert.IsNull(DiscoveryStatusOf(window));
            }
            else
            {
                Assert.AreEqual(TargetOpenOutcome.Failed, result.Outcome, result.Message);
                Assert.AreEqual("Notifications", ShownDestination(window));
                Assert.AreEqual("Couldn't load else/renamed#9 from github.com.", DiscoveryStatusOf(window));
                Assert.IsFalse(ShowsFile());
            }
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            issue.Release.TrySetResult();
            read.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("<C-CR>", "shown")]
    [DataRow("<C-CR>", "read fails")]
    [DataRow("<C-CR>", "issue fails first")]
    [DataRow("<C-CR>", "issue fails first, read fails")]
    [DataRow("<C-S-CR>", "shown")]
    [DataRow("<C-S-CR>", "read fails")]
    [DataRow("<C-S-CR>", "issue fails first")]
    [DataRow("<C-S-CR>", "issue fails first, read fails")]
    public Task AFileChosenBesideInATargetOwnsItOverItsFirstLoad(string key, string order) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-goto-beside-").FullName;
        File.WriteAllText(Path.Combine(root, "Checkout.cs"), "class Checkout {}\n");
        var github = new TargetGitHub();
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(Guid.NewGuid(), "Main", [])));
        var issue = (Waiting: Signal(), Release: Signal());
        var read = (Waiting: Signal(), Release: Signal());
        var issueFirst = order.StartsWith("issue fails first", StringComparison.Ordinal);
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0");
            github.Overrides["--json id,number,title,author,labels,state,stateReason,body,comments,createdAt,closedAt,assignees,milestone,reactionGroups"] =
                HeldOnce(issue.Waiting, issue.Release, "", LeakyFailure("other"));
            var opening = window.OpenGitHubTargetAsync(Target());
            await WaitForSignal(issue.Waiting.Task);
            await IdleAsync(window);
            if (issueFirst)
            {
                window.BeforeGoToRead = async () =>
                {
                    read.Waiting.TrySetResult();
                    await read.Release.Task;
                };
            }

            Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == "Checkout.cs", window);
            // The listed file is removed after it's offered, so choosing it reads nothing.
            if (order.EndsWith("read fails", StringComparison.Ordinal))
                File.Delete(Path.Combine(root, "Checkout.cs"));
            KeyInput.Send(palette.Query, key);
            var goTo = window.GoToOpenTask!;
            var dock = window.FindControl<DockHost>("Dock")!;
            var status = window.FindControl<TextBlock>("Status")!;
            string? Editor() => dock.Panes.FirstOrDefault(pane => pane.StartsWith("editor-", StringComparison.Ordinal));

            if (issueFirst)
            {
                await WaitForSignal(read.Waiting.Task);
                issue.Release.SetResult();
                var failed = await WaitForSignal(opening);
                Assert.AreEqual(TargetOpenOutcome.Failed, failed.Outcome, failed.Message);
                Assert.AreEqual("Notifications", ShownDestination(window));
                read.Release.SetResult();
                await WaitForSignal(goTo);
                await IdleAsync(window);

                // The read finishing after the view is gone neither opens an editor nor speaks for the page.
                Assert.IsNull(Editor());
                Assert.AreNotEqual(Path.Combine(root, "Checkout.cs"), status.Text);
                Assert.IsFalse(status.Text?.StartsWith("Couldn't open Checkout.cs", StringComparison.Ordinal) == true, status.Text);
                Assert.AreEqual("Notifications", ShownDestination(window));
                Assert.AreEqual("Couldn't load else/renamed#9 from github.com.", DiscoveryStatusOf(window));
                AssertNoSecretShown(window);
                return true;
            }

            await WaitForSignal(goTo);
            await IdleAsync(window);
            var pane = Editor();
            if (order == "shown")
            {
                Assert.IsNotNull(pane);
                Assert.AreEqual("Checkout.cs", dock.TitleOf(pane));
                Assert.AreEqual(Path.Combine(root, "Checkout.cs"), status.Text);
            }
            else
            {
                StringAssert.StartsWith(status.Text, "Couldn't open Checkout.cs");
                Assert.IsNull(pane, "A file that couldn't be read opens no editor.");
            }

            issue.Release.SetResult();
            var result = await WaitForSignal(opening);
            await IdleAsync(window);

            if (order == "shown")
            {
                Assert.AreEqual(TargetOpenOutcome.Superseded, result.Outcome, result.Message);
                Assert.IsTrue(TargetViewShown(window), "The file chosen in the view keeps it.");
                Assert.AreEqual(pane, Editor(), "The editor the file opened in stays.");
                Assert.AreEqual("Checkout.cs", dock.TitleOf(pane!));
                Assert.AreEqual(Path.Combine(root, "Checkout.cs"), status.Text);
                Assert.IsNull(DiscoveryStatusOf(window));
            }
            else
            {
                Assert.AreEqual(TargetOpenOutcome.Failed, result.Outcome, result.Message);
                Assert.AreEqual("Notifications", ShownDestination(window));
                Assert.AreEqual("Couldn't load else/renamed#9 from github.com.", DiscoveryStatusOf(window));
            }
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            issue.Release.TrySetResult();
            read.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("shown")]
    [DataRow("read fails")]
    public Task AFileChosenInATargetsSideEditorShowsThere(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-goto-side-").FullName;
        File.WriteAllText(Path.Combine(root, "Checkout.cs"), "class Checkout {}\n");
        File.WriteAllText(Path.Combine(root, "Seed.cs"), "class Seed {}\n");
        var github = new TargetGitHub();
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(Guid.NewGuid(), "Main", [])));
        var issue = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0Seed.cs\0");
            github.Overrides["--json id,number,title,author,labels,state,stateReason,body,comments,createdAt,closedAt,assignees,milestone,reactionGroups"] =
                HeldOnce(issue.Waiting, issue.Release, "", LeakyFailure("other"));
            var opening = window.OpenGitHubTargetAsync(Target());
            await WaitForSignal(issue.Waiting.Task);
            await IdleAsync(window);
            var dock = window.FindControl<DockHost>("Dock")!;
            var status = window.FindControl<TextBlock>("Status")!;
            var palette = window.FindControl<GoToPalette>("GoTo")!;

            async Task Choose(string file, string key)
            {
                Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
                KeyInput.Type(palette.Query, file);
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == file, window);
                KeyInput.Send(palette.Query, key);
                await WaitForSignal(window.GoToOpenTask!);
                await IdleAsync(window);
            }

            await Choose("Seed.cs", "<C-CR>");
            var pane = dock.FocusedPane;
            Assert.StartsWith("editor-", pane ?? "");
            Assert.AreEqual("Seed.cs", dock.TitleOf(pane!));
            if (order == "read fails")
                File.Delete(Path.Combine(root, "Checkout.cs"));
            await Choose("Checkout.cs", "<CR>");

            Assert.AreEqual(pane, dock.Panes.Single(pane => pane.StartsWith("editor-", StringComparison.Ordinal)));
            Assert.AreEqual(order == "shown" ? "Checkout.cs" : "Seed.cs", dock.TitleOf(pane!));
            if (order == "shown")
                Assert.AreEqual(Path.Combine(root, "Checkout.cs"), status.Text);
            else
                StringAssert.StartsWith(status.Text, "Couldn't open Checkout.cs");

            issue.Release.SetResult();
            var result = await WaitForSignal(opening);
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Superseded, result.Outcome, result.Message);
            Assert.IsTrue(TargetViewShown(window));
            Assert.AreEqual(order == "shown" ? "Checkout.cs" : "Seed.cs", dock.TitleOf(pane!));
            if (order == "shown")
                Assert.AreEqual(Path.Combine(root, "Checkout.cs"), status.Text);
            Assert.IsNull(DiscoveryStatusOf(window));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            issue.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("reopen", "older first", false)]
    [DataRow("reopen", "newer first", false)]
    [DataRow("reopen", "newer first", true)]
    [DataRow("side", "older first", false)]
    [DataRow("side", "newer first", false)]
    [DataRow("side", "newer first", true)]
    [DataRow("document", "older first", false)]
    [DataRow("document", "newer first", false)]
    [DataRow("document", "newer first", true)]
    public Task AChoiceMadeWhileASideFileReadsKeepsTheStatus(string newer, string order, bool olderFails) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-side-newer-").FullName;
        File.WriteAllText(Path.Combine(root, "Checkout.cs"), "class Checkout {}\n");
        File.WriteAllText(Path.Combine(root, "Other.cs"), "class Other {}\n");
        var github = new TargetGitHub();
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(Guid.NewGuid(), "Main", [])));
        var reads = new[] { (Waiting: Signal(), Release: Signal()), (Waiting: Signal(), Release: Signal()) };
        var reopen = (Waiting: Signal(), Release: Signal(), Failure: (Exception?)LeakyFailure("other"));
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0Other.cs\0");
            var opened = await window.OpenGitHubTargetAsync(Target());
            Assert.AreEqual(TargetOpenOutcome.Opened, opened.Outcome, opened.Message);
            await IdleAsync(window);

            // Each read waits for its own release, in the order the reads start.
            var started = 0;
            window.BeforeGoToRead = async () =>
            {
                var read = reads[Interlocked.Increment(ref started) - 1];
                read.Waiting.TrySetResult();
                await read.Release.Task;
            };
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            async Task<Task> Choose(string file, string key)
            {
                Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
                KeyInput.Type(palette.Query, file);
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == file, window);
                KeyInput.Send(palette.Query, key);
                return window.GoToOpenTask!;
            }

            var older = await Choose("Checkout.cs", "<C-CR>");
            await WaitForSignal(reads[0].Waiting.Task);
            if (olderFails)
                File.Delete(Path.Combine(root, "Checkout.cs"));

            var status = window.FindControl<TextBlock>("Status")!;
            const string failure = "Couldn't load else/renamed#9 from github.com.";
            Task? newerOpen = null;
            if (newer == "reopen")
            {
                github.ItemLoads.Enqueue(reopen);
                var tabs = window.FindControl<ListBox>("ItemTabs")!;
                tabs.SelectedIndex = 0;
                KeyInput.Send(tabs, "<CR>");
                await WaitForSignal(reopen.Waiting.Task);
            }
            else
            {
                newerOpen = await Choose("Other.cs", newer == "side" ? "<C-CR>" : "<CR>");
                await WaitForSignal(reads[1].Waiting.Task);
            }

            bool NewerSpoke() => newer == "reopen" ? status.Text == failure
                : status.Text?.StartsWith(Path.Combine(root, "Other.cs"), StringComparison.Ordinal) == true;
            async Task FinishNewer()
            {
                if (newer == "reopen")
                    reopen.Release.SetResult();
                else
                {
                    reads[1].Release.SetResult();
                    await WaitForSignal(newerOpen!);
                }
                await WaitFor(NewerSpoke, window);
            }

            if (order == "older first")
            {
                reads[0].Release.SetResult();
                await WaitForSignal(older);
                await FinishNewer();
            }
            else
            {
                await FinishNewer();
                reads[0].Release.SetResult();
                await WaitForSignal(older);
            }
            await IdleAsync(window);

            Assert.IsTrue(NewerSpoke(), $"The newer choice keeps the status, not \"{status.Text}\".");
            Assert.IsTrue(TargetViewShown(window));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            foreach (var read in reads)
                read.Release.TrySetResult();
            reopen.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("document", "older first")]
    [DataRow("document", "newer first")]
    [DataRow("first load", "older first")]
    [DataRow("first load", "newer first")]
    public Task ASideFileThatFailsToReadKeepsTheStatusFromOlderLoads(string older, string order) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-side-fails-").FullName;
        File.WriteAllText(Path.Combine(root, "Other.cs"), "class Other {}\n");
        var github = new TargetGitHub();
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(Guid.NewGuid(), "Main", [])));
        var reads = new[] { (Waiting: Signal(), Release: Signal()), (Waiting: Signal(), Release: Signal()) };
        var first = (Waiting: Signal(), Release: Signal(), Failure: (Exception?)null);
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            // Checkout.cs is listed but not on disk, so choosing it fails its read.
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0Other.cs\0");
            Task<TargetOpenResult> opening;
            if (older == "first load")
            {
                github.ItemLoads.Enqueue(first);
                opening = window.OpenGitHubTargetAsync(Target());
                await WaitForSignal(first.Waiting.Task);
            }
            else
            {
                opening = window.OpenGitHubTargetAsync(Target());
                Assert.AreEqual(TargetOpenOutcome.Opened, (await WaitForSignal(opening)).Outcome);
            }
            await IdleAsync(window);

            var started = 0;
            window.BeforeGoToRead = async () =>
            {
                var read = reads[Interlocked.Increment(ref started) - 1];
                read.Waiting.TrySetResult();
                await read.Release.Task;
            };
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            async Task<Task> Choose(string file, string key)
            {
                Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
                KeyInput.Type(palette.Query, file);
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == file, window);
                KeyInput.Send(palette.Query, key);
                return window.GoToOpenTask!;
            }

            Task? olderOpen = null;
            if (older == "document")
            {
                olderOpen = await Choose("Other.cs", "<CR>");
                await WaitForSignal(reads[0].Waiting.Task);
            }
            var newer = await Choose("Checkout.cs", "<C-CR>");
            await WaitForSignal(reads[older == "document" ? 1 : 0].Waiting.Task);

            var status = window.FindControl<TextBlock>("Status")!;
            async Task FinishOlder()
            {
                if (older == "document")
                {
                    reads[0].Release.SetResult();
                    await WaitForSignal(olderOpen!);
                    await WaitFor(() => window.FindControl<TextBlock>("DiffTitle")!.Text == "Other.cs", window);
                }
                else
                {
                    first.Release.SetResult();
                    Assert.AreEqual(TargetOpenOutcome.Opened, (await WaitForSignal(opening)).Outcome);
                }
            }
            async Task FinishNewer()
            {
                reads[older == "document" ? 1 : 0].Release.SetResult();
                await WaitForSignal(newer);
                await WaitFor(() => status.Text?.StartsWith("Couldn't open Checkout.cs", StringComparison.Ordinal) == true, window);
            }

            if (order == "older first")
            {
                await FinishOlder();
                await FinishNewer();
            }
            else
            {
                await FinishNewer();
                await FinishOlder();
            }
            await IdleAsync(window);

            StringAssert.StartsWith(status.Text, "Couldn't open Checkout.cs", "The newer choice's failure keeps the status.");
            Assert.IsTrue(TargetViewShown(window));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            foreach (var read in reads)
                read.Release.TrySetResult();
            first.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task ASideFileReadDoesntTakeTheStatusFromANewerIterationChoice(bool readFails) => s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-side-iteration-").FullName;
        File.WriteAllText(Path.Combine(root, "Side.cs"), "class Side {}\n");
        var github = new TargetGitHub { Worktree = root };
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(Guid.NewGuid(), "Main", [])));
        var read = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Side.cs\0");
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(42))).Outcome);
            await IdleAsync(window);

            window.BeforeGoToRead = async () =>
            {
                read.Waiting.TrySetResult();
                await read.Release.Task;
            };
            Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == "Side.cs", window);
            if (readFails)
                File.Delete(Path.Combine(root, "Side.cs"));
            KeyInput.Send(palette.Query, "<C-CR>");
            var goTo = window.GoToOpenTask!;
            await WaitForSignal(read.Waiting.Task);

            // Choosing an iteration is newer than the read, and its load finishes before the read does.
            var first = MovingPullRequest.IterationButtons(window)[0];
            first.IsChecked = true;
            first.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var loading = window.FindControl<ProgressBar>("Loading")!;
            var status = window.FindControl<TextBlock>("Status")!;
            await WaitFor(() => MovingPullRequest.Files(window).Contains("a1.txt") && !loading.IsIndeterminate
                && status.Text?.Contains("Iteration 1", StringComparison.Ordinal) == true, window);
            var iteration = status.Text;

            read.Release.SetResult();
            await WaitForSignal(goTo);
            await IdleAsync(window);

            var dock = window.FindControl<DockHost>("Dock")!;
            var pane = dock.Panes.FirstOrDefault(pane => pane.StartsWith("editor-", StringComparison.Ordinal));
            if (readFails)
                Assert.IsNull(pane);
            else
                Assert.AreEqual("Side.cs", dock.TitleOf(pane!), "The file still opens in its editor.");
            Assert.AreEqual(iteration, status.Text, "The iteration chosen since keeps the status.");
            Assert.IsTrue(TargetViewShown(window));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            read.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("shown", "fails after the read")]
    [DataRow("shown", "loads after the read")]
    [DataRow("shown", "loads before the read")]
    [DataRow("read fails", "fails after the read")]
    [DataRow("read fails", "loads after the read")]
    [DataRow("read fails", "loads before the read")]
    public Task ASideFileReadForAnEarlierTargetLeavesTheNextOneAlone(string read, string next) => s_session.Dispatch(async Task<bool> () =>
    {
        var nextLoadFails = next == "fails after the read";
        var root = Directory.CreateTempSubdirectory("target-side-earlier-").FullName;
        File.WriteAllText(Path.Combine(root, "Seed.cs"), "class Seed {}\n");
        var github = new TargetGitHub();
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(Guid.NewGuid(), "Main", [])));
        var nextLoad = (Waiting: Signal(), Release: Signal());
        var sideRead = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            // Checkout.cs is listed but not on disk, so choosing it fails its read.
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0Seed.cs\0");
            var first = await window.OpenGitHubTargetAsync(Target());
            Assert.AreEqual(TargetOpenOutcome.Opened, first.Outcome, first.Message);
            await IdleAsync(window);

            window.BeforeGoToRead = async () =>
            {
                sideRead.Waiting.TrySetResult();
                await sideRead.Release.Task;
            };
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            var file = read == "shown" ? "Seed.cs" : "Checkout.cs";
            Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
            KeyInput.Type(palette.Query, file);
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == file, window);
            KeyInput.Send(palette.Query, "<C-CR>");
            var side = window.GoToOpenTask!;
            await WaitForSignal(sideRead.Waiting.Task);

            // Returning to the destination leaves the first target, and the next one opens from there.
            var rail = window.FindControl<ListBox>("DiscoveryRail")!;
            var row = rail.GetVisualDescendants().OfType<ListBoxItem>().First(item => item.IsSelected);
            var center = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(center, MouseButton.Left, RawInputModifiers.None);
            await WaitFor(() => ShownDestination(window) == "Notifications", window);

            github.ItemLoads.Enqueue((nextLoad.Waiting, nextLoad.Release, nextLoadFails ? LeakyFailure("other") : null));
            var opening = window.OpenGitHubTargetAsync(Target(7));
            await WaitForSignal(nextLoad.Waiting.Task);
            var status = window.FindControl<TextBlock>("Status")!;
            var dock = window.FindControl<DockHost>("Dock")!;
            bool HasEditor() => dock.Panes.Any(pane => pane.StartsWith("editor-", StringComparison.Ordinal));

            TargetOpenResult result;
            if (nextLoadFails)
            {
                // The earlier target's read finishes while the next target's first load is pending, then that load fails.
                sideRead.Release.SetResult();
                await WaitForSignal(side);
                Assert.IsFalse(HasEditor(), "A read for the earlier target doesn't show in the next one.");
                nextLoad.Release.SetResult();
                result = await WaitForSignal(opening);
                await IdleAsync(window);
                Assert.AreEqual(TargetOpenOutcome.Failed, result.Outcome, "The earlier target's read doesn't claim the next one.");
                Assert.IsFalse(TargetViewShown(window));
            }
            else if (next == "loads after the read")
            {
                // The earlier target's read finishes while the next target's first load is pending, which then shows how it ends.
                var loading = status.Text;
                sideRead.Release.SetResult();
                await WaitForSignal(side);
                Assert.AreEqual(loading, status.Text);
                nextLoad.Release.SetResult();
                result = await WaitForSignal(opening);
                await IdleAsync(window);
                Assert.AreEqual(TargetOpenOutcome.Opened, result.Outcome, result.Message);
                Assert.AreEqual("#7 Item 7", window.FindControl<TextBlock>("IssueTitle")!.Text);
                StringAssert.StartsWith(status.Text, "Issue #7", "The earlier target's read doesn't take the next one's status.");
            }
            else
            {
                // The next target loads, then the earlier target's read finishes.
                nextLoad.Release.SetResult();
                result = await WaitForSignal(opening);
                Assert.AreEqual(TargetOpenOutcome.Opened, result.Outcome, result.Message);
                await WaitFor(() => window.FindControl<TextBlock>("IssueTitle")!.Text == "#7 Item 7", window);
                var shownStatus = status.Text;
                sideRead.Release.SetResult();
                await WaitForSignal(side);
                await IdleAsync(window);
                Assert.IsTrue(TargetViewShown(window));
                Assert.AreEqual("#7 Item 7", window.FindControl<TextBlock>("IssueTitle")!.Text);
                Assert.AreEqual(shownStatus, status.Text, "The earlier target's read leaves the next one's status.");
            }

            Assert.IsFalse(HasEditor());
            Assert.IsFalse(status.Text?.Contains(file, StringComparison.Ordinal) == true, status.Text);
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            nextLoad.Release.TrySetResult();
            sideRead.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(9, "shown", "loads first", "none")]
    [DataRow(9, "shown", "loads last", "none")]
    [DataRow(9, "read fails", "loads first", "none")]
    [DataRow(9, "read fails", "loads last", "none")]
    [DataRow(9, "shown", "fails first", "none")]
    [DataRow(9, "read fails", "fails last", "none")]
    [DataRow(42, "shown", "loads first", "none")]
    [DataRow(42, "shown", "loads last", "none")]
    [DataRow(42, "read fails", "loads first", "none")]
    [DataRow(42, "read fails", "loads last", "none")]
    [DataRow(42, "shown", "fails last", "none")]
    [DataRow(42, "read fails", "fails first", "none")]
    [DataRow(9, "shown", "loads first", "side")]
    [DataRow(9, "read fails", "loads last", "side")]
    [DataRow(9, "shown", "loads last", "document")]
    [DataRow(9, "read fails", "loads first", "document")]
    [DataRow(9, "shown", "loads first", "item change")]
    [DataRow(9, "read fails", "loads last", "item change")]
    [DataRow(42, "shown", "loads last", "side")]
    [DataRow(42, "read fails", "loads first", "document")]
    [DataRow(42, "shown", "loads first", "item change")]
    [DataRow(9, "shown", "loads first", "side before")]
    [DataRow(9, "read fails", "loads last", "side before")]
    [DataRow(42, "shown", "loads last", "side before")]
    public Task AFileDroppedBeforeItShowsLeavesTheStatusWhereItWas(int number, string read, string load, string newer) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-side-dropped-").FullName;
        foreach (var name in new[] { "Checkout.cs", "Other.cs" })
            File.WriteAllText(Path.Combine(root, name), $"class {Path.GetFileNameWithoutExtension(name)} {{}}\n");
        var github = new TargetGitHub { Worktree = number == 42 ? root : null };
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var mainId = Guid.NewGuid();
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(mainId, "Main", [])));
        var fails = load.StartsWith("fails", StringComparison.Ordinal);
        var first = (Waiting: Signal(), Release: Signal(), Failure: fails ? LeakyFailure("other") : null);
        var heldRead = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0Other.cs\0");
            github.ItemLoads.Enqueue(first);
            var opening = window.OpenGitHubTargetAsync(Target(number));
            await WaitForSignal(first.Waiting.Task);
            var status = window.FindControl<TextBlock>("Status")!;
            await WaitFor(() => status.Text?.StartsWith("Loading ", StringComparison.Ordinal) == true, window);
            var loadingStatus = status.Text;

            // Only the file chosen to be dropped waits to be read.
            var reads = 0;
            var heldIndex = newer == "side before" ? 2 : 1;
            window.BeforeGoToRead = async () =>
            {
                if (Interlocked.Increment(ref reads) != heldIndex)
                    return;
                heldRead.Waiting.TrySetResult();
                await heldRead.Release.Task;
            };
            var dock = window.FindControl<DockHost>("Dock")!;
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            async Task<Task> Choose(string file, string key)
            {
                Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
                KeyInput.Type(palette.Query, file);
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == file, window);
                KeyInput.Send(palette.Query, key);
                return window.GoToOpenTask!;
            }

            string? newerStatus = null;
            if (newer == "side before")
            {
                // A file shown first takes the status from the load, so the dropped read has nothing to give back.
                await WaitForSignal(await Choose("Other.cs", "<C-CR>"));
                await WaitFor(() => status.Text == Path.Combine(root, "Other.cs"), window);
                newerStatus = status.Text;
            }
            if (read == "read fails")
                File.Delete(Path.Combine(root, "Checkout.cs"));
            var dropped = await Choose("Checkout.cs", "<C-CR>");
            await WaitForSignal(heldRead.Waiting.Task);

            switch (newer)
            {
                case "side":
                    await WaitForSignal(await Choose("Other.cs", "<C-CR>"));
                    await WaitFor(() => status.Text == Path.Combine(root, "Other.cs"), window);
                    newerStatus = status.Text;
                    break;
                case "document":
                    await WaitForSignal(await Choose("Other.cs", "<CR>"));
                    await WaitFor(() => status.Text == Path.Combine(root, "Other.cs"), window);
                    newerStatus = status.Text;
                    break;
                case "item change":
                    var added = await WaitForSignal(window.AddDiscoveryItemAsync(mainId, Target(11, 903, hint: "else/third"),
                        TestContext.CancellationToken));
                    Assert.AreEqual(DiscoveryHandoffOutcome.Added, added.Outcome, added.Message);
                    await WaitFor(() => status.Text == added.Message, window);
                    newerStatus = status.Text;
                    break;
            }

            // Settings covers the view, so the file the editor was to show is dropped once it's read.
            var settings = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SettingsButton")!;
            settings.IsChecked = true;
            settings.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.IsTrue(window.FindControl<Grid>("SettingsPage")!.IsVisible);

            TargetOpenResult? result = null;
            async Task FinishLoad()
            {
                first.Release.SetResult();
                result = await WaitForSignal(opening);
            }
            async Task FinishRead()
            {
                heldRead.Release.SetResult();
                await WaitForSignal(dropped);
            }

            if (load.EndsWith("first", StringComparison.Ordinal))
            {
                var held = status.Text;
                await FinishLoad();
                if (newer != "none")
                    Assert.AreEqual(held, status.Text, "The choice made since keeps the status from the load.");
                else if (!fails)
                    StringAssert.StartsWith(status.Text, number == 9 ? "Issue #9 ·" : "Local checkout ", "A read still going leaves the status to the load.");
                await FinishRead();
            }
            else
            {
                await FinishRead();
                Assert.AreEqual(newerStatus ?? loadingStatus, status.Text, "The dropped read leaves the status where it was.");
                await FinishLoad();
            }
            await IdleAsync(window);

            Assert.AreEqual(newer is "side" or "side before" ? 1 : 0, dock.Panes.Count(pane => pane.StartsWith("editor-", StringComparison.Ordinal)),
                "The dropped file never shows.");
            if (fails && newer is "none" or "item change")
            {
                Assert.AreEqual(TargetOpenOutcome.Failed, result!.Outcome, "The dropped read doesn't claim the view.");
                Assert.AreEqual($"Couldn't load else/renamed#{number} from github.com.", DiscoveryStatusOf(window));
            }
            else
            {
                Assert.AreEqual(newer is "side" or "side before" or "document" ? TargetOpenOutcome.Superseded : TargetOpenOutcome.Opened,
                    result!.Outcome, result.Message);
                Assert.IsTrue(TargetViewShown(window));
                Assert.IsNull(DiscoveryStatusOf(window));
                if (newerStatus is not null)
                    Assert.AreEqual(newerStatus, status.Text, "The choice made since keeps the status.");
                else if (number == 9)
                    StringAssert.StartsWith(status.Text, "Issue #9 ·", "The load shows how it ended.");
                else
                    StringAssert.StartsWith(status.Text, "Local checkout ", "The load shows how it ended.");
            }
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            first.Release.TrySetResult();
            heldRead.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("state read before the choice")]
    [DataRow("loads after the drop")]
    [DataRow("reload since the choice")]
    public Task AFileDroppedBeforeItShowsLeavesAPullRequestsStatusToItsLoads(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-side-dropped-pr-").FullName;
        File.WriteAllText(Path.Combine(root, "Checkout.cs"), "class Checkout {}\n");
        var github = new TargetGitHub { Worktree = root };
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(Guid.NewGuid(), "Main", [])));
        var first = (Waiting: Signal(), Release: Signal());
        var stateRead = (Waiting: Signal(), Release: Signal());
        var heldRead = (Waiting: Signal(), Release: Signal());
        var reload = (Waiting: Signal(), Release: Signal());
        var readsState = order != "reload since the choice";
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0");
            const string stateError = "Couldn't read review state: state is locked";
            if (readsState)
            {
                // The review state read waits, then fails, so its error shows only if it holds the status by then.
                window.BeforeReviewStateRead = async () =>
                {
                    stateRead.Waiting.TrySetResult();
                    await stateRead.Release.Task;
                    throw new IOException("state is locked");
                };
            }
            if (order == "loads after the drop")
                github.ItemLoads.Enqueue((first.Waiting, first.Release, null));
            var opening = window.OpenGitHubTargetAsync(Target(42));
            var status = window.FindControl<TextBlock>("Status")!;
            if (order == "loads after the drop")
            {
                await WaitForSignal(first.Waiting.Task);
                await WaitFor(() => status.Text == "Loading pull request #42...", window);
            }
            else
            {
                var opened = await WaitForSignal(opening);
                Assert.AreEqual(TargetOpenOutcome.Opened, opened.Outcome, opened.Message);
                if (readsState)
                    await WaitForSignal(stateRead.Waiting.Task);
                await WaitFor(() => status.Text?.StartsWith("Local checkout ", StringComparison.Ordinal) == true, window);
            }
            var held = status.Text;

            window.BeforeGoToRead = async () =>
            {
                heldRead.Waiting.TrySetResult();
                await heldRead.Release.Task;
            };
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
            KeyInput.Type(palette.Query, "Checkout.cs");
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == "Checkout.cs", window);
            KeyInput.Send(palette.Query, "<C-CR>");
            var dropped = window.GoToOpenTask!;
            await WaitForSignal(heldRead.Waiting.Task);

            Task? reloading = null;
            if (order == "reload since the choice")
            {
                // A reload starts while the file reads, so the status is the reload's, not the load's the read took it from.
                github.Overrides["status --porcelain -z --untracked-files=all"] = HeldOnce(reload.Waiting, reload.Release, "");
                reloading = window.RefreshCurrentReviewFilesAsync();
                await WaitForSignal(reload.Waiting.Task);
                Assert.AreEqual("Reloading changed files...", status.Text);
                held = status.Text;
            }

            var settings = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SettingsButton")!;
            void ToggleSettings(bool open)
            {
                settings.IsChecked = open;
                settings.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.AreEqual(open, window.FindControl<Grid>("SettingsPage")!.IsVisible);
            }
            ToggleSettings(true);
            heldRead.Release.SetResult();
            await WaitForSignal(dropped);
            var dock = window.FindControl<DockHost>("Dock")!;
            Assert.IsFalse(dock.Panes.Any(pane => pane.StartsWith("editor-", StringComparison.Ordinal)), "The dropped file never shows.");
            Assert.AreEqual(held, status.Text, "Giving the status back shows where the loads got to.");

            if (order == "loads after the drop")
            {
                first.Release.SetResult();
                var opened = await WaitForSignal(opening);
                Assert.AreEqual(TargetOpenOutcome.Opened, opened.Outcome, opened.Message);
                await WaitFor(() => status.Text?.StartsWith("Local checkout ", StringComparison.Ordinal) == true, window);
                await WaitForSignal(stateRead.Waiting.Task);
            }
            else if (reloading is not null)
            {
                reload.Release.SetResult();
                await WaitForSignal(reloading);
                await WaitFor(() => status.Text?.StartsWith("Local checkout ", StringComparison.Ordinal) == true, window);
            }

            var shown = status.Text;
            ToggleSettings(false);
            Assert.AreEqual(shown, status.Text, "Closing Settings leaves the status.");
            if (readsState)
            {
                stateRead.Release.SetResult();
                await WaitFor(() => status.Text == stateError, window);
            }
            await IdleAsync(window);
            Assert.AreEqual(readsState ? stateError : shown, status.Text);
            Assert.IsTrue(TargetViewShown(window));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            first.Release.TrySetResult();
            stateRead.Release.TrySetResult();
            heldRead.Release.TrySetResult();
            reload.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("issue load", false)]
    [DataRow("issue load", true)]
    [DataRow("review reload", false)]
    [DataRow("review reload", true)]
    public Task AFileDroppedFromATargetsSideEditorLeavesTheStatusToItsLoads(string owner, bool fails) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-side-here-dropped-").FullName;
        foreach (var name in new[] { "Checkout.cs", "Seed.cs" })
            File.WriteAllText(Path.Combine(root, name), $"class {Path.GetFileNameWithoutExtension(name)} {{}}\n");
        var issue = owner == "issue load";
        var github = new TargetGitHub { Worktree = issue ? null : root };
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(Guid.NewGuid(), "Main", [])));
        var first = (Waiting: Signal(), Release: Signal(), Failure: issue && fails ? LeakyFailure("other") : null);
        var reload = (Waiting: Signal(), Release: Signal());
        var heldRead = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0Seed.cs\0");
            if (issue)
                github.ItemLoads.Enqueue(first);
            var opening = window.OpenGitHubTargetAsync(Target(issue ? 9 : 42));
            var status = window.FindControl<TextBlock>("Status")!;
            if (issue)
                await WaitForSignal(first.Waiting.Task);
            else
                Assert.AreEqual(TargetOpenOutcome.Opened, (await WaitForSignal(opening)).Outcome);

            var dock = window.FindControl<DockHost>("Dock")!;
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            async Task<Task> Choose(string file, string key)
            {
                Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
                KeyInput.Type(palette.Query, file);
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == file, window);
                KeyInput.Send(palette.Query, key);
                return window.GoToOpenTask!;
            }
            await WaitForSignal(await Choose("Seed.cs", "<C-CR>"));
            await WaitFor(() => status.Text == Path.Combine(root, "Seed.cs"), window);
            await WaitFor(() => dock.FocusedPane?.StartsWith("editor-", StringComparison.Ordinal) == true, window);
            var pane = dock.FocusedPane!;
            Assert.StartsWith("editor-", pane);

            Task? reloading = null;
            if (issue)
            {
                // Going back to the issue gives its load the status back.
                Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
                Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
                Assert.AreEqual("Loading issue #9...", status.Text);
            }
            else
            {
                github.Overrides["status --porcelain -z --untracked-files=all"] = HeldOnce(reload.Waiting, reload.Release, "",
                    fails ? new CommandException("fatal: index is locked") : null);
                reloading = window.RefreshCurrentReviewFilesAsync();
                await WaitForSignal(reload.Waiting.Task);
                Assert.AreEqual("Reloading changed files...", status.Text);
            }
            var held = status.Text;

            window.BeforeGoToRead = async () =>
            {
                heldRead.Waiting.TrySetResult();
                await heldRead.Release.Task;
            };
            Assert.IsTrue(dock.FocusPane(pane));
            var dropped = await Choose("Checkout.cs", "<CR>");
            await WaitForSignal(heldRead.Waiting.Task);
            Assert.AreEqual(held, status.Text, "The file chosen leaves the status to the load until it shows.");

            // Closing the editor from its tab, with focus back in the shown item, drops the file it was to show.
            Assert.IsTrue(dock.FocusPane(issue ? ReviewWindow.Panes.Issue : ReviewWindow.Panes.Document));
            Assert.AreEqual(held, status.Text, "Going back to the item the editor was beside isn't a switch.");
            dock.Close(pane);
            await WaitFor(() => !dock.Panes.Contains(pane), window);
            heldRead.Release.SetResult();
            await WaitForSignal(dropped);
            Assert.AreEqual(held, status.Text, "The dropped file leaves the status where it was.");

            if (issue)
            {
                first.Release.SetResult();
                Assert.AreEqual(TargetOpenOutcome.Superseded, (await WaitForSignal(opening)).Outcome);
            }
            else
            {
                reload.Release.SetResult();
                await WaitForSignal(reloading!);
            }
            await IdleAsync(window);

            Assert.AreEqual(0, dock.Panes.Count(pane => pane.StartsWith("editor-", StringComparison.Ordinal)), "The dropped file never shows.");
            if (issue && fails)
                Assert.AreEqual("Couldn't load else/renamed#9 from github.com.", status.Text);
            else if (issue)
                StringAssert.StartsWith(status.Text, "Issue #9 ·");
            else if (fails)
                StringAssert.StartsWith(status.Text, "GitHub patch ·", "The reload falls back to the patch.");
            else
                StringAssert.StartsWith(status.Text, "Local checkout ");
            Assert.IsTrue(TargetViewShown(window));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            first.Release.TrySetResult();
            reload.Release.TrySetResult();
            heldRead.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("shown", "fails first")]
    [DataRow("shown", "fails last")]
    [DataRow("read fails", "fails first")]
    [DataRow("read fails", "fails last")]
    public Task AFileChosenInATargetsSideEditorUnderSettingsShowsThere(string read, string load) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-goto-side-settings-").FullName;
        File.WriteAllText(Path.Combine(root, "Checkout.cs"), "class Checkout {}\n");
        File.WriteAllText(Path.Combine(root, "Seed.cs"), "class Seed {}\n");
        var github = new TargetGitHub();
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(Guid.NewGuid(), "Main", [])));
        var first = (Waiting: Signal(), Release: Signal());
        var heldRead = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0Seed.cs\0");
            github.ItemLoads.Enqueue((first.Waiting, first.Release, LeakyFailure("other")));
            var opening = window.OpenGitHubTargetAsync(Target());
            await WaitForSignal(first.Waiting.Task);
            await IdleAsync(window);
            var dock = window.FindControl<DockHost>("Dock")!;
            var status = window.FindControl<TextBlock>("Status")!;
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            async Task Choose(string file, string key)
            {
                Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
                KeyInput.Type(palette.Query, file);
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == file, window);
                KeyInput.Send(palette.Query, key);
            }

            await Choose("Seed.cs", "<C-CR>");
            await WaitForSignal(window.GoToOpenTask!);
            await IdleAsync(window);
            var pane = dock.FocusedPane;
            Assert.StartsWith("editor-", pane ?? "");

            // The file chosen in the editor reads while Settings covers the view and the first load fails.
            window.BeforeGoToRead = async () =>
            {
                heldRead.Waiting.TrySetResult();
                await heldRead.Release.Task;
            };
            if (read == "read fails")
                File.Delete(Path.Combine(root, "Checkout.cs"));
            await Choose("Checkout.cs", "<CR>");
            var here = window.GoToOpenTask!;
            await WaitForSignal(heldRead.Waiting.Task);
            var settings = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SettingsButton")!;
            settings.IsChecked = true;
            settings.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.IsTrue(window.FindControl<Grid>("SettingsPage")!.IsVisible);

            TargetOpenResult? result = null;
            async Task Fail()
            {
                first.Release.SetResult();
                result = await WaitForSignal(opening);
            }
            if (load == "fails first")
                await Fail();
            heldRead.Release.SetResult();
            await WaitForSignal(here);
            if (load == "fails last")
                await Fail();
            await IdleAsync(window);

            // The editor isn't covered by its page, so the file shows there as it always has.
            var expected = read == "shown" ? Path.Combine(root, "Checkout.cs") : null;
            void AssertShown()
            {
                Assert.AreEqual(pane, dock.Panes.Single(pane => pane.StartsWith("editor-", StringComparison.Ordinal)));
                Assert.AreEqual(read == "shown" ? "Checkout.cs" : "Seed.cs", dock.TitleOf(pane!));
                if (expected is not null)
                    Assert.AreEqual(expected, status.Text);
                else
                    StringAssert.StartsWith(status.Text, "Couldn't open Checkout.cs");
            }
            Assert.AreEqual(TargetOpenOutcome.Superseded, result!.Outcome, result.Message);
            AssertShown();
            settings.IsChecked = false;
            settings.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.IsFalse(window.FindControl<Grid>("SettingsPage")!.IsVisible);
            await IdleAsync(window);
            Assert.IsTrue(TargetViewShown(window));
            Assert.IsNull(DiscoveryStatusOf(window));
            AssertShown();
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            first.Release.TrySetResult();
            heldRead.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(true, "loads before the drop")]
    [DataRow(true, "loads after the add")]
    [DataRow(false, "loads before the drop")]
    [DataRow(false, "loads after the add")]
    public Task AFileDroppedBeforeItShowsLeavesTheStatusToAnAddStillGoing(bool adds, string load) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-side-dropped-add-").FullName;
        File.WriteAllText(Path.Combine(root, "Checkout.cs"), "class Checkout {}\n");
        var github = new TargetGitHub();
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var mainId = Guid.NewGuid();
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(mainId, "Main", [])));
        var first = (Waiting: Signal(), Release: Signal(), Failure: (Exception?)null);
        var heldRead = (Waiting: Signal(), Release: Signal());
        var lookup = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0");
            github.ItemLoads.Enqueue(first);
            var opening = window.OpenGitHubTargetAsync(Target());
            await WaitForSignal(first.Waiting.Task);
            var status = window.FindControl<TextBlock>("Status")!;
            await WaitFor(() => status.Text == "Loading issue #9...", window);

            window.BeforeGoToRead = async () =>
            {
                heldRead.Waiting.TrySetResult();
                await heldRead.Release.Task;
            };
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
            KeyInput.Type(palette.Query, "Checkout.cs");
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == "Checkout.cs", window);
            KeyInput.Send(palette.Query, "<C-CR>");
            var dropped = window.GoToOpenTask!;
            await WaitForSignal(heldRead.Waiting.Task);

            // The add starts while the file reads and is still looking the item up when the read is dropped.
            github.Overrides["repositories/903"] = HeldOnce(lookup.Waiting, lookup.Release,
                """{"id":903,"full_name":"else/third"}""", adds ? null : new CommandException("gh: Not Found (HTTP 404)"));
            var adding = window.AddDiscoveryItemAsync(mainId, Target(11, 903, hint: "else/third"), TestContext.CancellationToken);
            await WaitForSignal(lookup.Waiting.Task);

            var settings = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SettingsButton")!;
            void ToggleSettings(bool open)
            {
                settings.IsChecked = open;
                settings.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.AreEqual(open, window.FindControl<Grid>("SettingsPage")!.IsVisible);
            }
            ToggleSettings(true);
            if (load == "loads before the drop")
            {
                first.Release.SetResult();
                var opened = await WaitForSignal(opening);
                Assert.AreEqual(TargetOpenOutcome.Opened, opened.Outcome, opened.Message);
            }
            heldRead.Release.SetResult();
            await WaitForSignal(dropped);
            var dock = window.FindControl<DockHost>("Dock")!;
            Assert.IsFalse(dock.Panes.Any(pane => pane.StartsWith("editor-", StringComparison.Ordinal)), "The dropped file never shows.");
            if (load == "loads before the drop")
                StringAssert.StartsWith(status.Text, "Issue #9 ·", "The load shows how it ended.");
            else
                Assert.AreEqual("Loading issue #9...", status.Text, "The load shows where it got to.");

            lookup.Release.SetResult();
            var added = await WaitForSignal(adding);
            Assert.AreEqual(adds ? DiscoveryHandoffOutcome.Added : DiscoveryHandoffOutcome.Failed, added.Outcome, added.Message);
            await WaitFor(() => status.Text == added.Message, window);

            if (load == "loads after the add")
            {
                first.Release.SetResult();
                var opened = await WaitForSignal(opening);
                Assert.AreEqual(TargetOpenOutcome.Opened, opened.Outcome, opened.Message);
                await IdleAsync(window);
                // As without a side file: the add's notice outlasts the load, while a failed add's message gives way to it.
                if (adds)
                    Assert.AreEqual(added.Message, status.Text);
                else
                    StringAssert.StartsWith(status.Text, "Issue #9 ·");
            }
            ToggleSettings(false);
            await IdleAsync(window);
            Assert.IsTrue(TargetViewShown(window));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            first.Release.TrySetResult();
            heldRead.Release.TrySetResult();
            lookup.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("beside", "settings")]
    [DataRow("here", "closed")]
    [DataRow("here", "newer")]
    public Task ASideFileThatFailsAfterItsNoLongerWantedInAWorkspaceSaysSo(string into, string drop) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("workspace-side-dropped-").FullName;
        foreach (var name in new[] { "Checkout.cs", "Other.cs", "Seed.cs" })
            File.WriteAllText(Path.Combine(root, name), $"class {Path.GetFileNameWithoutExtension(name)} {{}}\n");
        var github = new TargetGitHub();
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id)]);
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(main));
        var heldRead = (Waiting: Signal(), Release: Signal());
        try
        {
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0Other.cs\0Seed.cs\0");
            await IdleAsync(window);
            SelectWorkspace(window, main.Id);
            await IdleAsync(window);
            Assert.AreEqual("Main", ShownWorkspace(window));
            var dock = window.FindControl<DockHost>("Dock")!;
            var status = window.FindControl<TextBlock>("Status")!;
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            async Task<Task> Choose(string file, string key)
            {
                Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
                KeyInput.Type(palette.Query, file);
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == file, window);
                KeyInput.Send(palette.Query, key);
                return window.GoToOpenTask!;
            }

            string? pane = null;
            if (into == "here")
            {
                await WaitForSignal(await Choose("Seed.cs", "<C-CR>"));
                await IdleAsync(window);
                pane = dock.FocusedPane;
                Assert.StartsWith("editor-", pane ?? "");
            }
            var reads = 0;
            window.BeforeGoToRead = async () =>
            {
                if (Interlocked.Increment(ref reads) != 1)
                    return;
                heldRead.Waiting.TrySetResult();
                await heldRead.Release.Task;
            };
            File.Delete(Path.Combine(root, "Checkout.cs"));
            var failing = await Choose("Checkout.cs", into == "here" ? "<CR>" : "<C-CR>");
            await WaitForSignal(heldRead.Waiting.Task);

            switch (drop)
            {
                case "settings":
                    var settings = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SettingsButton")!;
                    settings.IsChecked = true;
                    settings.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    Assert.IsTrue(window.FindControl<Grid>("SettingsPage")!.IsVisible);
                    break;
                case "closed":
                    KeyInput.Send(window.EditorSurface(pane!)!, ":q<CR>");
                    await WaitFor(() => !dock.Panes.Contains(pane!), window);
                    break;
                case "newer":
                    await WaitForSignal(await Choose("Other.cs", "<CR>"));
                    await WaitFor(() => dock.TitleOf(pane!) == "Other.cs", window);
                    break;
            }

            heldRead.Release.SetResult();
            await WaitForSignal(failing);
            // A workspace's failed read says so however late.
            StringAssert.StartsWith(status.Text, "Couldn't open Checkout.cs");
            Assert.AreEqual(drop == "newer" ? 1 : 0,
                dock.Panes.Count(pane => pane.StartsWith("editor-", StringComparison.Ordinal)));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            heldRead.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("shown", "shown", "older first", false)]
    [DataRow("shown", "shown", "newer first", false)]
    [DataRow("shown", "shown", "newer first", true)]
    [DataRow("shown", "dropped", "older first", false)]
    [DataRow("shown", "dropped", "newer first", false)]
    [DataRow("dropped", "shown", "older first", false)]
    [DataRow("dropped", "shown", "newer first", false)]
    [DataRow("failed", "shown", "newer first", false)]
    [DataRow("shown", "failed", "older first", false)]
    [DataRow("shown", "failed", "newer first", true)]
    [DataRow("failed", "dropped", "newer first", false)]
    [DataRow("dropped", "failed", "older first", false)]
    [DataRow("dropped", "dropped", "older first", false)]
    [DataRow("dropped", "dropped", "newer first", true)]
    [DataRow("document", "shown", "older first", false)]
    [DataRow("document", "shown", "newer first", false)]
    public Task TwoFilesChosenInATargetReportAsTheLaterOneEnded(string older, string newer, string order, bool loadFails) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-two-choices-").FullName;
        foreach (var name in new[] { "Checkout.cs", "Other.cs" })
            File.WriteAllText(Path.Combine(root, name), $"class {Path.GetFileNameWithoutExtension(name)} {{}}\n");
        var github = new TargetGitHub();
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(Guid.NewGuid(), "Main", [])));
        var first = (Waiting: Signal(), Release: Signal(), Failure: loadFails ? LeakyFailure("other") : null);
        var reads = new[] { (Waiting: Signal(), Release: Signal()), (Waiting: Signal(), Release: Signal()) };
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0Other.cs\0");
            github.ItemLoads.Enqueue(first);
            var opening = window.OpenGitHubTargetAsync(Target());
            await WaitForSignal(first.Waiting.Task);
            var status = window.FindControl<TextBlock>("Status")!;
            await WaitFor(() => status.Text == "Loading issue #9...", window);

            var started = 0;
            window.BeforeGoToRead = async () =>
            {
                var read = reads[Interlocked.Increment(ref started) - 1];
                read.Waiting.TrySetResult();
                await read.Release.Task;
            };
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            async Task<Task> Choose(string file, string key)
            {
                Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
                KeyInput.Type(palette.Query, file);
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == file, window);
                KeyInput.Send(palette.Query, key);
                return window.GoToOpenTask!;
            }
            // A listed file that's gone by the time it's read fails its read.
            if (older == "failed")
                File.Delete(Path.Combine(root, "Checkout.cs"));
            if (newer == "failed")
                File.Delete(Path.Combine(root, "Other.cs"));
            var choices = new[]
            {
                (Outcome: older, File: "Checkout.cs", Task: await Choose("Checkout.cs", older == "document" ? "<CR>" : "<C-CR>")),
                default,
            };
            await WaitForSignal(reads[0].Waiting.Task);
            choices[1] = (newer, "Other.cs", await Choose("Other.cs", "<C-CR>"));
            await WaitForSignal(reads[1].Waiting.Task);

            var settings = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SettingsButton")!;
            void ToggleSettings(bool open)
            {
                settings.IsChecked = open;
                settings.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.AreEqual(open, window.FindControl<Grid>("SettingsPage")!.IsVisible);
            }
            // A read that finishes while Settings covers the view is dropped; the other is still reading.
            async Task Finish(int index)
            {
                var dropped = choices[index].Outcome == "dropped";
                if (dropped)
                    ToggleSettings(true);
                reads[index].Release.SetResult();
                await WaitForSignal(choices[index].Task);
                if (dropped)
                    ToggleSettings(false);
            }
            foreach (var index in order == "older first" ? new[] { 0, 1 } : [1, 0])
                await Finish(index);
            await IdleAsync(window);

            var reported = choices.LastOrDefault(choice => choice.Outcome != "dropped");
            void AssertReported()
            {
                if (reported.Outcome is null)
                    return;
                if (reported.Outcome == "failed")
                    StringAssert.StartsWith(status.Text, $"Couldn't open {reported.File}", "The later choice to end says so.");
                else
                    StringAssert.StartsWith(status.Text, Path.Combine(root, reported.File), "The later choice to end says so.");
            }
            if (reported.Outcome is null)
                Assert.AreEqual("Loading issue #9...", status.Text, "Dropped reads leave the status to the load.");
            AssertReported();

            first.Release.SetResult();
            var result = await WaitForSignal(opening);
            await IdleAsync(window);
            var dock = window.FindControl<DockHost>("Dock")!;
            var shown = choices.Count(choice => choice.Outcome is "shown" or "document");
            Assert.AreEqual(choices.Count(choice => choice.Outcome == "shown"),
                dock.Panes.Count(pane => pane.StartsWith("editor-", StringComparison.Ordinal)));
            if (shown > 0)
            {
                Assert.AreEqual(TargetOpenOutcome.Superseded, result.Outcome, "A shown file owns the view.");
                Assert.IsTrue(TargetViewShown(window));
                AssertReported();
            }
            else if (loadFails)
            {
                Assert.AreEqual(TargetOpenOutcome.Failed, result.Outcome, result.Message);
                Assert.AreEqual("Couldn't load else/renamed#9 from github.com.", DiscoveryStatusOf(window));
            }
            else
            {
                Assert.AreEqual(TargetOpenOutcome.Opened, result.Outcome, result.Message);
                if (reported.Outcome is null)
                    StringAssert.StartsWith(status.Text, "Issue #9 ·", "The load shows how it ended.");
                else
                    AssertReported();
            }
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            first.Release.TrySetResult();
            foreach (var read in reads)
                read.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("shown first", "fails")]
    [DataRow("shown first", "settles")]
    [DataRow("state first", "fails")]
    [DataRow("reload since the choice", "fails")]
    public Task AFileChosenBeforeAPullRequestReadsItsStateKeepsTheStatus(string order, string state) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-side-state-read-").FullName;
        File.WriteAllText(Path.Combine(root, "Checkout.cs"), "class Checkout {}\n");
        var github = new TargetGitHub { Worktree = root };
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(Guid.NewGuid(), "Main", [])));
        var first = (Waiting: Signal(), Release: Signal(), Failure: (Exception?)null);
        var stateRead = (Waiting: Signal(), Release: Signal());
        var heldRead = (Waiting: Signal(), Release: Signal());
        var reload = (Waiting: Signal(), Release: Signal());
        const string stateError = "Couldn't read review state: state is locked";
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0");
            window.BeforeReviewStateRead = async () =>
            {
                stateRead.Waiting.TrySetResult();
                await stateRead.Release.Task;
                if (state == "fails")
                    throw new IOException("state is locked");
            };
            github.ItemLoads.Enqueue(first);
            var opening = window.OpenGitHubTargetAsync(Target(42));
            await WaitForSignal(first.Waiting.Task);
            var status = window.FindControl<TextBlock>("Status")!;
            await WaitFor(() => status.Text == "Loading pull request #42...", window);

            // The file is chosen before the details load, so the state read they start comes after the choice.
            window.BeforeGoToRead = async () =>
            {
                heldRead.Waiting.TrySetResult();
                await heldRead.Release.Task;
            };
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
            KeyInput.Type(palette.Query, "Checkout.cs");
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == "Checkout.cs", window);
            KeyInput.Send(palette.Query, "<C-CR>");
            var side = window.GoToOpenTask!;
            await WaitForSignal(heldRead.Waiting.Task);

            first.Release.SetResult();
            Assert.AreEqual(TargetOpenOutcome.Opened, (await WaitForSignal(opening)).Outcome);
            await WaitForSignal(stateRead.Waiting.Task);
            await WaitFor(() => status.Text?.StartsWith("Local checkout ", StringComparison.Ordinal) == true, window);

            Task? reloading = null;
            if (order == "reload since the choice")
            {
                github.Overrides["status --porcelain -z --untracked-files=all"] = HeldOnce(reload.Waiting, reload.Release, "");
                reloading = window.RefreshCurrentReviewFilesAsync();
                await WaitForSignal(reload.Waiting.Task);
                Assert.AreEqual("Reloading changed files...", status.Text);
            }
            var path = Path.Combine(root, "Checkout.cs");
            if (order == "state first")
            {
                stateRead.Release.SetResult();
                await WaitFor(() => status.Text == stateError, window);
            }
            heldRead.Release.SetResult();
            await WaitForSignal(side);
            Assert.AreEqual(path, status.Text);
            if (reloading is not null)
            {
                // The reload started after the file was chosen, so it reports how it ended.
                reload.Release.SetResult();
                await WaitForSignal(reloading);
                await WaitFor(() => status.Text?.StartsWith("Local checkout ", StringComparison.Ordinal) == true, window);
            }
            if (order != "state first")
                stateRead.Release.SetResult();
            await IdleAsync(window);

            // The state read the file was chosen over stays quiet; one beside a reload that took the status since reports.
            Assert.AreEqual(reloading is null ? path : stateError, status.Text);
            Assert.AreEqual(1, window.FindControl<DockHost>("Dock")!.Panes.Count(pane => pane.StartsWith("editor-", StringComparison.Ordinal)));
            Assert.IsTrue(TargetViewShown(window));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            first.Release.TrySetResult();
            stateRead.Release.TrySetResult();
            heldRead.Release.TrySetResult();
            reload.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("target document", true)]
    [DataRow("target document", false)]
    [DataRow("workspace side editor", true)]
    [DataRow("workspace side editor", false)]
    [DataRow("review file", true)]
    [DataRow("review file", false)]
    public Task AFileChosenInPlaceKeepsItsStatusFromAnAddAlreadyGoing(string where, bool adds) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("here-add-parity-").FullName;
        foreach (var name in new[] { "Checkout.cs", "Seed.cs" })
            File.WriteAllText(Path.Combine(root, name), $"class {Path.GetFileNameWithoutExtension(name)} {{}}\n");
        var github = new TargetGitHub();
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var catalog = WorkspaceCatalog.Empty;
        var items = new List<WorkspaceItem>();
        if (where != "review file")
        {
            (catalog, var repository) = catalog.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
            if (where == "workspace side editor")
                items.Add(WorkspaceItem.ForRepository(repository.Id));
        }
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", [.. items]);
        // The add goes into a workspace that isn't shown, so only the add itself can speak when it ends.
        var into = new WorkspaceRecord(Guid.NewGuid(), "Into", []);
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(main).AddWorkspace(into));
        var lookup = (Waiting: Signal(), Release: Signal());
        try
        {
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0Seed.cs\0");
            await IdleAsync(window);
            var dock = window.FindControl<DockHost>("Dock")!;
            var status = window.FindControl<TextBlock>("Status")!;
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            async Task<Task> Choose(string file, string key)
            {
                Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
                KeyInput.Type(palette.Query, file);
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == file, window);
                KeyInput.Send(palette.Query, key);
                return window.GoToOpenTask!;
            }

            string? pane = null;
            var chosen = "Checkout.cs";
            if (where == "workspace side editor")
            {
                SelectWorkspace(window, main.Id);
                await IdleAsync(window);
                Assert.AreEqual("Main", ShownWorkspace(window));
                await WaitForSignal(await Choose("Seed.cs", "<C-CR>"));
                await WaitFor(() => dock.FocusedPane?.StartsWith("editor-", StringComparison.Ordinal) == true, window);
                pane = dock.FocusedPane!;
            }
            else
            {
                SelectDestination(window, "Notifications");
                await IdleAsync(window);
                var opened = await window.OpenGitHubTargetAsync(Target(where == "review file" ? 42 : 9));
                Assert.AreEqual(TargetOpenOutcome.Opened, opened.Outcome, opened.Message);
                await IdleAsync(window);
                if (where == "review file")
                    chosen = window.FindControl<ListBox>("ReviewFiles")!.Items.OfType<ReviewBrowserItem>()
                        .First(item => !item.IsOverview && !item.IsDirectory && item.Change != FileChange.Deleted).Path;
            }

            github.Overrides["repositories/903"] = HeldOnce(lookup.Waiting, lookup.Release,
                """{"id":903,"full_name":"else/third"}""", adds ? null : new CommandException("gh: Not Found (HTTP 404)"));
            var adding = window.AddDiscoveryItemAsync(into.Id, Target(11, 903, hint: "else/third"), TestContext.CancellationToken);
            await WaitForSignal(lookup.Waiting.Task);

            if (pane is not null)
                Assert.IsTrue(dock.FocusPane(pane));
            var before = status.Text;
            await WaitForSignal(await Choose(chosen, "<CR>"));
            await IdleAsync(window);
            string expected;
            switch (where)
            {
                case "workspace side editor":
                    expected = Path.Combine(root, chosen);
                    Assert.AreEqual(chosen, dock.TitleOf(pane!));
                    break;
                case "target document":
                    expected = Path.Combine(root, chosen);
                    Assert.AreEqual(chosen, window.FindControl<TextBlock>("DiffTitle")!.Text);
                    break;
                default:
                    // A pull request's own file shows in its diff, which says which file it is.
                    expected = status.Text!;
                    Assert.AreNotEqual(before, status.Text);
                    StringAssert.Contains(expected, chosen);
                    Assert.AreEqual(chosen, window.FindControl<ListBox>("ReviewFiles")!.SelectedItem is ReviewBrowserItem page ? page.Path : null);
                    break;
            }
            Assert.AreEqual(expected, status.Text);

            // The add was going before the file was chosen in place, so it no longer speaks over it.
            lookup.Release.SetResult();
            var added = await WaitForSignal(adding);
            Assert.AreEqual(adds ? DiscoveryHandoffOutcome.Added : DiscoveryHandoffOutcome.Failed, added.Outcome, added.Message);
            await IdleAsync(window);
            Assert.AreEqual(expected, status.Text);
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            lookup.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("lookup first")]
    [DataRow("file first")]
    public Task AFileChosenInATargetsSideEditorWhileALinkedIssueIsLookedUpReplacesTheLink(string order) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-side-here-linked-").FullName;
        foreach (var name in new[] { "Checkout.cs", "Seed.cs" })
            File.WriteAllText(Path.Combine(root, name), $"class {Path.GetFileNameWithoutExtension(name)} {{}}\n");
        var github = new TargetGitHub { Worktree = root, LinkedIssues = """[{"url":"https://github.com/else/third/issues/7"}]""" };
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(Guid.NewGuid(), "Main", [])));
        var lookup = (Waiting: Signal(), Release: Signal());
        var heldRead = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0Seed.cs\0");
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(42))).Outcome);
            await IdleAsync(window);
            var overview = window.FindControl<ReviewOverviewView>("ReviewOverview")!;
            var link = await Find<Button>(overview, button => button.Content is TextBlock { Text: "else/third #7" });

            var dock = window.FindControl<DockHost>("Dock")!;
            var status = window.FindControl<TextBlock>("Status")!;
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            async Task<Task> Choose(string file, string key)
            {
                Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
                KeyInput.Type(palette.Query, file);
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == file, window);
                KeyInput.Send(palette.Query, key);
                return window.GoToOpenTask!;
            }
            await WaitForSignal(await Choose("Seed.cs", "<C-CR>"));
            await WaitFor(() => dock.FocusedPane?.StartsWith("editor-", StringComparison.Ordinal) == true, window);
            var pane = dock.FocusedPane!;

            github.Overrides["repos/else/third"] = HeldOnce(lookup.Waiting, lookup.Release, """{"id":903,"full_name":"else/third"}""");
            Click(link);
            await WaitForSignal(lookup.Waiting.Task);

            window.BeforeGoToRead = async () =>
            {
                heldRead.Waiting.TrySetResult();
                await heldRead.Release.Task;
            };
            Assert.IsTrue(dock.FocusPane(pane));
            var here = await Choose("Checkout.cs", "<CR>");
            await WaitForSignal(heldRead.Waiting.Task);

            // The file was chosen after the link, so the link no longer goes anywhere once its repository is found.
            var path = Path.Combine(root, "Checkout.cs");
            if (order == "file first")
            {
                heldRead.Release.SetResult();
                await WaitForSignal(here);
                Assert.AreEqual(path, status.Text);
            }
            lookup.Release.SetResult();
            if (order == "lookup first")
            {
                // The link has found its repository and given up before the file shows.
                await WaitForSignal(window.IssueReferenceTask!);
                Assert.AreNotEqual("#7 Item 7", window.FindControl<TextBlock>("IssueTitle")!.Text);
                heldRead.Release.SetResult();
                await WaitForSignal(here);
            }
            await IdleAsync(window);

            Assert.AreEqual("Checkout.cs", dock.TitleOf(pane));
            Assert.AreEqual(path, status.Text);
            Assert.AreNotEqual("#7 Item 7", window.FindControl<TextBlock>("IssueTitle")!.Text);
            Assert.AreEqual("#42 Item 42", window.FindControl<TextBlock>("DiffTitle")!.Text);
            Assert.IsTrue(TargetViewShown(window));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            lookup.Release.TrySetResult();
            heldRead.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task AFileChosenWhileALinkedIssuesRepositoryIsLookedUpReportsOnceItShows(bool issueFails) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-side-linked-issue-").FullName;
        File.WriteAllText(Path.Combine(root, "Checkout.cs"), "class Checkout {}\n");
        // The linked issue is in a repository the window doesn't know, so it's read before the issue loads.
        var github = new TargetGitHub { Worktree = root, LinkedIssues = """[{"url":"https://github.com/else/third/issues/7"}]""" };
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(Guid.NewGuid(), "Main", [])));
        var lookup = (Waiting: Signal(), Release: Signal());
        var heldRead = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0");
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(42))).Outcome);
            await IdleAsync(window);

            github.Overrides["repos/else/third"] = HeldOnce(lookup.Waiting, lookup.Release, """{"id":903,"full_name":"else/third"}""");
            Click(await Find<Button>(window.FindControl<ReviewOverviewView>("ReviewOverview")!,
                button => button.Content is TextBlock { Text: "else/third #7" }));
            await WaitForSignal(lookup.Waiting.Task);

            window.BeforeGoToRead = async () =>
            {
                heldRead.Waiting.TrySetResult();
                await heldRead.Release.Task;
            };
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
            KeyInput.Type(palette.Query, "Checkout.cs");
            await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == "Checkout.cs", window);
            KeyInput.Send(palette.Query, "<C-CR>");
            var side = window.GoToOpenTask!;
            await WaitForSignal(heldRead.Waiting.Task);

            var status = window.FindControl<TextBlock>("Status")!;
            var path = Path.Combine(root, "Checkout.cs");
            if (issueFails)
                github.ItemFailure = LeakyFailure("other");
            // The issue goes on loading once its repository is found, and says how it ended while the file still reads.
            lookup.Release.SetResult();
            await WaitFor(() => issueFails ? status.Text == "Couldn't load else/third#7 from github.com."
                : status.Text?.StartsWith("Issue #7 ·", StringComparison.Ordinal) == true, window);

            // The file was chosen after the link, so it reports once it shows.
            heldRead.Release.SetResult();
            await WaitForSignal(side);
            await IdleAsync(window);
            Assert.AreEqual(path, status.Text);
            Assert.AreEqual(1, window.FindControl<DockHost>("Dock")!.Panes.Count(pane => pane.StartsWith("editor-", StringComparison.Ordinal)));
            Assert.IsTrue(TargetViewShown(window));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            lookup.Release.TrySetResult();
            heldRead.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("<C-CR>", "before the choices", true)]
    [DataRow("<C-CR>", "before the choices", false)]
    [DataRow("<C-CR>", "between the choices", true)]
    [DataRow("<C-CR>", "between the choices", false)]
    [DataRow("<C-CR>", "after the choices", true)]
    [DataRow("<C-CR>", "after the choices", false)]
    [DataRow("<C-CR>", "done before the files show", true)]
    [DataRow("<C-CR>", "done before the files show", false)]
    [DataRow("<C-CR>", "after the newer file shows", true)]
    [DataRow("<C-CR>", "after the newer file shows", false)]
    [DataRow("<C-CR>", "after the newer file shows, older fails", true)]
    [DataRow("<CR>", "before the choices", true)]
    [DataRow("<CR>", "before the choices", false)]
    [DataRow("<CR>", "between the choices", true)]
    [DataRow("<CR>", "between the choices", false)]
    [DataRow("<CR>", "after the choices", true)]
    [DataRow("<CR>", "after the choices", false)]
    [DataRow("<CR>", "done before the files show", true)]
    [DataRow("<CR>", "done before the files show", false)]
    [DataRow("<CR>", "after the newer file shows", true)]
    [DataRow("<CR>", "after the newer file shows", false)]
    [DataRow("<CR>", "after the newer file shows, older fails", true)]
    public Task AnAddGoingWhileFilesAreChosenInATargetSaysHowItEnded(string key, string start, bool adds) =>

        s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-side-add-").FullName;
        foreach (var name in new[] { "Checkout.cs", "Other.cs", "Seed.cs", "Seed2.cs" })
            File.WriteAllText(Path.Combine(root, name), $"class {Path.GetFileNameWithoutExtension(name)} {{}}\n");
        var github = new TargetGitHub();
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var mainId = Guid.NewGuid();
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(mainId, "Main", [])));
        var first = (Waiting: Signal(), Release: Signal(), Failure: (Exception?)null);
        var reads = new[] { (Waiting: Signal(), Release: Signal()), (Waiting: Signal(), Release: Signal()) };
        var lookup = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0Other.cs\0Seed.cs\0Seed2.cs\0");
            github.ItemLoads.Enqueue(first);
            var opening = window.OpenGitHubTargetAsync(Target());
            await WaitForSignal(first.Waiting.Task);

            var palette = window.FindControl<GoToPalette>("GoTo")!;
            var dock = window.FindControl<DockHost>("Dock")!;
            // Enter from an editor beside the document opens the file in that editor, so each choice gets its own.
            var editors = new List<string>();
            if (key == "<CR>")
            {
                foreach (var seed in new[] { "Seed.cs", "Seed2.cs" })
                {
                    Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
                    KeyInput.Type(palette.Query, seed);
                    await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == seed, window);
                    KeyInput.Send(palette.Query, "<C-CR>");
                    await WaitForSignal(window.GoToOpenTask!);
                    await IdleAsync(window);
                    editors.Add(dock.FocusedPane!);
                }
            }

            var started = 0;
            window.BeforeGoToRead = async () =>
            {
                var read = reads[Interlocked.Increment(ref started) - 1];
                read.Waiting.TrySetResult();
                await read.Release.Task;
            };
            async Task<Task> Choose(string file)
            {
                if (key == "<CR>")
                {
                    Assert.IsTrue(dock.FocusPane(editors[started]));
                    Assert.AreEqual(editors[started], dock.FocusedPane);
                }
                Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
                KeyInput.Type(palette.Query, file);
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == file, window);
                KeyInput.Send(palette.Query, key);
                return window.GoToOpenTask!;
            }
            Task<DiscoveryHandoffResult>? adding = null;
            async Task StartAdd()
            {
                github.Overrides["repositories/903"] = HeldOnce(lookup.Waiting, lookup.Release,
                    """{"id":903,"full_name":"else/third"}""", adds ? null : new CommandException("gh: Not Found (HTTP 404)"));
                adding = window.AddDiscoveryItemAsync(mainId, Target(11, 903, hint: "else/third"), TestContext.CancellationToken);
                await WaitForSignal(lookup.Waiting.Task);
            }

            if (start == "before the choices")
                await StartAdd();
            var older = await Choose("Checkout.cs");
            await WaitForSignal(reads[0].Waiting.Task);
            if (start == "between the choices")
                await StartAdd();
            var newer = await Choose("Other.cs");
            await WaitForSignal(reads[1].Waiting.Task);
            if (start is "after the choices" or "done before the files show")
                await StartAdd();

            var status = window.FindControl<TextBlock>("Status")!;
            DiscoveryHandoffResult? added = null;
            async Task FinishAdd()
            {
                lookup.Release.SetResult();
                added = await WaitForSignal(adding!);
                Assert.AreEqual(adds ? DiscoveryHandoffOutcome.Added : DiscoveryHandoffOutcome.Failed, added.Outcome, added.Message);
                await WaitFor(() => status.Text == added.Message, window);
            }
            async Task ShowFiles()
            {
                reads[0].Release.SetResult();
                await WaitForSignal(older);
                reads[1].Release.SetResult();
                await WaitForSignal(newer);
                Assert.AreEqual(2, window.FindControl<DockHost>("Dock")!.Panes.Count(pane => pane.StartsWith("editor-", StringComparison.Ordinal)));
                if (key == "<CR>")
                    CollectionAssert.AreEqual(new[] { "Checkout.cs", "Other.cs" }, editors.Select(dock.TitleOf).ToArray());
            }
            var path = Path.Combine(root, "Other.cs");
            string expected;
            if (start == "done before the files show")
            {
                await FinishAdd();
                await ShowFiles();
                // A completed add's notice is newer than the choices, so the files showing after it leave it. A failed add
                // reports as any status does, as a document Go to's failure would, so the later file replaces it.
                expected = adds ? added!.Message! : path;
                Assert.AreEqual(expected, status.Text);
            }
            else if (start.StartsWith("after the newer file shows", StringComparison.Ordinal))
            {
                reads[1].Release.SetResult();
                await WaitForSignal(newer);
                Assert.AreEqual(path, status.Text);
                await StartAdd();
                await FinishAdd();
                // The older file finishing after the add, whether it shows or fails, is older than the file that already
                // reported, so the add keeps the status.
                var olderFails = start.EndsWith("older fails", StringComparison.Ordinal);
                if (olderFails)
                    File.Delete(Path.Combine(root, "Checkout.cs"));
                reads[0].Release.SetResult();
                await WaitForSignal(older);
                Assert.AreEqual(olderFails && key == "<C-CR>" ? 1 : 2,
                    window.FindControl<DockHost>("Dock")!.Panes.Count(pane => pane.StartsWith("editor-", StringComparison.Ordinal)));
                if (key == "<CR>")
                    Assert.AreEqual(olderFails ? "Seed.cs" : "Checkout.cs", dock.TitleOf(editors[0]));
                expected = added!.Message!;
                Assert.AreEqual(expected, status.Text);
            }
            else
            {
                await ShowFiles();
                Assert.AreEqual(path, status.Text);
                // The add was asked for on its own, so it still says how it ended after the files show.
                await FinishAdd();
                expected = added!.Message!;
            }

            first.Release.SetResult();
            Assert.AreEqual(TargetOpenOutcome.Superseded, (await WaitForSignal(opening)).Outcome);
            await IdleAsync(window);
            Assert.AreEqual(expected, status.Text, "The load the files were chosen over stays quiet.");
            Assert.IsTrue(TargetViewShown(window));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            first.Release.TrySetResult();
            foreach (var read in reads)
                read.Release.TrySetResult();
            lookup.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task AnOlderFileShownAfterASwitchBackLeavesTheFirstLoadItsStatus(bool loadFails) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-side-switch-back-").FullName;
        foreach (var name in new[] { "Checkout.cs", "Other.cs" })
            File.WriteAllText(Path.Combine(root, name), $"class {Path.GetFileNameWithoutExtension(name)} {{}}\n");
        var github = new TargetGitHub();
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(Guid.NewGuid(), "Main", [])));
        var first = (Waiting: Signal(), Release: Signal(), Failure: loadFails ? LeakyFailure("other") : null);
        var reads = new[] { (Waiting: Signal(), Release: Signal()), (Waiting: Signal(), Release: Signal()) };
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0Other.cs\0");
            github.ItemLoads.Enqueue(first);
            var opening = window.OpenGitHubTargetAsync(Target());
            await WaitForSignal(first.Waiting.Task);
            var status = window.FindControl<TextBlock>("Status")!;
            await WaitFor(() => status.Text == "Loading issue #9...", window);

            var started = 0;
            window.BeforeGoToRead = async () =>
            {
                var read = reads[Interlocked.Increment(ref started) - 1];
                read.Waiting.TrySetResult();
                await read.Release.Task;
            };
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            async Task<Task> Choose(string file)
            {
                Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
                KeyInput.Type(palette.Query, file);
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == file, window);
                KeyInput.Send(palette.Query, "<C-CR>");
                return window.GoToOpenTask!;
            }
            var older = await Choose("Checkout.cs");
            await WaitForSignal(reads[0].Waiting.Task);
            var newer = await Choose("Other.cs");
            await WaitForSignal(reads[1].Waiting.Task);

            reads[1].Release.SetResult();
            await WaitForSignal(newer);
            Assert.AreEqual(Path.Combine(root, "Other.cs"), status.Text);

            // Going back to the issue gives its load the status back.
            var dock = window.FindControl<DockHost>("Dock")!;
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Document));
            Assert.IsTrue(dock.FocusPane(ReviewWindow.Panes.Issue));
            Assert.AreEqual("Loading issue #9...", status.Text);

            // The older file was chosen before that, so showing it neither reports nor takes the status from the load.
            reads[0].Release.SetResult();
            await WaitForSignal(older);
            Assert.AreEqual(2, dock.Panes.Count(pane => pane.StartsWith("editor-", StringComparison.Ordinal)));
            Assert.AreEqual("Loading issue #9...", status.Text);

            first.Release.SetResult();
            Assert.AreEqual(TargetOpenOutcome.Superseded, (await WaitForSignal(opening)).Outcome);
            await IdleAsync(window);
            if (loadFails)
                Assert.AreEqual("Couldn't load else/renamed#9 from github.com.", status.Text);
            else
                StringAssert.StartsWith(status.Text, "Issue #9 ·");
            Assert.IsTrue(TargetViewShown(window));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            first.Release.TrySetResult();
            foreach (var read in reads)
                read.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("document")]
    [DataRow("side")]
    public Task InAWorkspaceAnOlderFileThatShowsLastSaysWhereItIs(string older) => s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("workspace-side-order-").FullName;
        foreach (var name in new[] { "Checkout.cs", "Other.cs" })
            File.WriteAllText(Path.Combine(root, name), $"class {Path.GetFileNameWithoutExtension(name)} {{}}\n");
        var github = new TargetGitHub();
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, repository) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", [WorkspaceItem.ForRepository(repository.Id)]);
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(main));
        var heldRead = (Waiting: Signal(), Release: Signal());
        try
        {
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0Other.cs\0");
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            // A file chosen in a target view first, so any ordering kept there would outrank this workspace's choices.
            var target = await window.OpenGitHubTargetAsync(Target());
            Assert.AreEqual(TargetOpenOutcome.Opened, target.Outcome, target.Message);
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            async Task<Task> Choose(string file, string key)
            {
                Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
                KeyInput.Type(palette.Query, file);
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == file, window);
                KeyInput.Send(palette.Query, key);
                return window.GoToOpenTask!;
            }
            await WaitForSignal(await Choose("Other.cs", "<C-CR>"));
            SelectWorkspace(window, main.Id);
            await IdleAsync(window);
            Assert.AreEqual("Main", ShownWorkspace(window));

            var reads = 0;
            window.BeforeGoToRead = async () =>
            {
                if (Interlocked.Increment(ref reads) != 1)
                    return;
                heldRead.Waiting.TrySetResult();
                await heldRead.Release.Task;
            };
            var late = await Choose("Checkout.cs", older == "document" ? "<CR>" : "<C-CR>");
            await WaitForSignal(heldRead.Waiting.Task);
            await WaitForSignal(await Choose("Other.cs", "<C-CR>"));
            var status = window.FindControl<TextBlock>("Status")!;
            Assert.AreEqual(Path.Combine(root, "Other.cs"), status.Text);

            heldRead.Release.SetResult();
            await WaitForSignal(late);
            await IdleAsync(window);
            // A workspace's files say where they are as they show, as they always have.
            StringAssert.StartsWith(status.Text, Path.Combine(root, "Checkout.cs"));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            heldRead.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);
    [TestMethod]
    public Task AnOlderSideFileShownAfterANewerOneFailsStillOwnsTheView() => s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-side-older-").FullName;
        File.WriteAllText(Path.Combine(root, "Seed.cs"), "class Seed {}\n");
        var github = new TargetGitHub();
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(Guid.NewGuid(), "Main", [])));
        var issue = (Waiting: Signal(), Release: Signal());
        var reads = new[] { (Waiting: Signal(), Release: Signal()), (Waiting: Signal(), Release: Signal()) };
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            // Checkout.cs is listed but not on disk, so choosing it fails its read.
            github.Overrides["ls-files -z --cached --others --exclude-standard"] = () => Task.FromResult("Checkout.cs\0Seed.cs\0");
            github.Overrides["--json id,number,title,author,labels,state,stateReason,body,comments,createdAt,closedAt,assignees,milestone,reactionGroups"] =
                HeldOnce(issue.Waiting, issue.Release, "", LeakyFailure("other"));
            var opening = window.OpenGitHubTargetAsync(Target());
            await WaitForSignal(issue.Waiting.Task);
            await IdleAsync(window);

            var started = 0;
            window.BeforeGoToRead = async () =>
            {
                var read = reads[Interlocked.Increment(ref started) - 1];
                read.Waiting.TrySetResult();
                await read.Release.Task;
            };
            var palette = window.FindControl<GoToPalette>("GoTo")!;
            async Task<Task> Choose(string file)
            {
                Assert.IsTrue(window.OpenGoTo(GoToSources.Files));
                KeyInput.Type(palette.Query, file);
                await WaitFor(() => palette.Results.Items.OfType<GoToItem>().FirstOrDefault()?.Text == file, window);
                KeyInput.Send(palette.Query, "<C-CR>");
                return window.GoToOpenTask!;
            }

            var older = await Choose("Seed.cs");
            await WaitForSignal(reads[0].Waiting.Task);
            var newer = await Choose("Checkout.cs");
            await WaitForSignal(reads[1].Waiting.Task);
            var status = window.FindControl<TextBlock>("Status")!;
            reads[1].Release.SetResult();
            await WaitForSignal(newer);
            await WaitFor(() => status.Text?.StartsWith("Couldn't open Checkout.cs", StringComparison.Ordinal) == true, window);
            reads[0].Release.SetResult();
            await WaitForSignal(older);
            var dock = window.FindControl<DockHost>("Dock")!;
            string? Editor() => dock.Panes.FirstOrDefault(pane => pane.StartsWith("editor-", StringComparison.Ordinal));
            await WaitFor(() => Editor() is not null, window);
            var pane = Editor()!;

            issue.Release.SetResult();
            var result = await WaitForSignal(opening);
            await IdleAsync(window);

            Assert.AreEqual(TargetOpenOutcome.Superseded, result.Outcome, result.Message);
            Assert.IsTrue(TargetViewShown(window), "The file shown in the view keeps it.");
            Assert.AreEqual(pane, Editor());
            Assert.AreEqual("Seed.cs", dock.TitleOf(pane));
            StringAssert.StartsWith(status.Text, "Couldn't open Checkout.cs", "The newer choice keeps the status.");
            Assert.IsNull(DiscoveryStatusOf(window));
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            issue.Release.TrySetResult();
            foreach (var read in reads)
                read.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("shown")]
    [DataRow("read fails")]
    public Task AFileSplitFromATargetsDiffOwnsItOverItsFirstLoad(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-vsplit-").FullName;
        File.WriteAllText(Path.Combine(root, "app.txt"), "3\n");
        var github = new TargetGitHub { Worktree = root };
        github.Remotes[root] = "https://github.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, _) = TargetWindow(github, catalog.AddWorkspace(new(Guid.NewGuid(), "Main", [])));
        var anchors = (Waiting: Signal(), Release: Signal());
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            github.Moving.Dirty = true;
            github.Moving.LocalPath = "app.txt";
            // Matching uncommitted lines to the head reads the file there, after the diff shows; that read fails.
            github.Overrides[$"show {new string('3', 40)}:app.txt"] = async () =>
            {
                anchors.Waiting.TrySetResult();
                await anchors.Release.Task;
                throw new IOException($"pipe closed {TargetSecret}");
            };
            var opening = window.OpenGitHubTargetAsync(Target(42));
            await WaitForSignal(anchors.Waiting.Task);
            await IdleAsync(window);

            var browser = window.FindControl<ListBox>("ReviewFiles")!;
            browser.SelectedItem = browser.Items.OfType<ReviewBrowserItem>().Single(item => item.Path == "app.txt");
            KeyInput.Send(browser, "<CR>");
            var diff = window.FindControl<DocumentSurface>("Diff")!;
            await WaitFor(() => window.CurrentLocalFile() is { Path: "app.txt" }, window);
            if (order == "read fails")
                File.Delete(Path.Combine(root, "app.txt"));
            KeyInput.Send(diff, ":vs<CR>");
            await IdleAsync(window);
            var dock = window.FindControl<DockHost>("Dock")!;
            var status = window.FindControl<TextBlock>("Status")!;
            var pane = dock.Panes.FirstOrDefault(pane => pane.StartsWith("editor-", StringComparison.Ordinal));
            if (order == "shown")
            {
                await WaitFor(() => status.Text == Path.Combine(root, "app.txt"), window);
                Assert.AreEqual("app.txt", dock.TitleOf(pane!));
            }
            else
            {
                await WaitFor(() => status.Text?.StartsWith("Couldn't open app.txt", StringComparison.Ordinal) == true, window);
                Assert.IsNull(pane);
            }

            anchors.Release.SetResult();
            var result = await WaitForSignal(opening);
            await IdleAsync(window);

            if (order == "shown")
            {
                Assert.AreEqual(TargetOpenOutcome.Superseded, result.Outcome, result.Message);
                Assert.IsTrue(TargetViewShown(window), "The split chosen in the view keeps it.");
                Assert.IsTrue(dock.Panes.Contains(pane!));
                Assert.AreEqual("app.txt", dock.TitleOf(pane!));
                Assert.AreEqual(Path.Combine(root, "app.txt"), status.Text);
                Assert.IsNull(DiscoveryStatusOf(window));
            }
            else
            {
                Assert.AreEqual(TargetOpenOutcome.Failed, result.Outcome, result.Message);
                Assert.AreEqual("Notifications", ShownDestination(window));
                Assert.AreEqual("Couldn't load else/renamed#42 from github.com.", DiscoveryStatusOf(window));
            }
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            anchors.Release.TrySetResult();
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("repository 404", "Failed", "doesn't exist, or you don't have access")]
    [DataRow("item 404", "Failed", "doesn't exist, or you don't have access")]
    [DataRow("auth", "Failed", "Sign in to github.com again")]
    [DataRow("rate limit", "Failed", "rate limit was reached")]
    [DataRow("network", "Failed", "Couldn't open old/hint#9 from github.com")]
    [DataRow("malformed", "Failed", "unexpected answer")]
    [DataRow("different id", "Failed", "unexpected answer")]
    [DataRow("moved", "Failed", "has moved")]
    [DataRow("wrong kind", "Failed", "has moved or isn't the item this page listed")]
    [DataRow("unchosen host", "External", "in your browser because unknown.example.com isn't a GitHub host")]
    [DataRow("unchosen host without link", "Failed", "no link on unknown.example.com")]
    [DataRow("unsupported refused", "Failed", "Couldn't open else/renamed discussion 3 in your browser")]
    [DataRow("unsupported", "External", "in your browser because it can't be shown in the app")]
    [DataRow("unsupported http", "Failed", "no link on github.com")]
    [DataRow("unsupported other host", "Failed", "no link on github.com")]
    [DataRow("unsupported credentials", "Failed", "no link on github.com")]
    public Task FailedTargetsStayOnTheDestination(string failure, string outcome, string message) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var expected = Enum.Parse<TargetOpenOutcome>(outcome);
        var github = new TargetGitHub();
        Task<string> Fail(Exception error) => Task.FromException<string>(error);
        var leak = $"token {TargetSecret} https://x:{TargetSecret}@github.com/";
        switch (failure)
        {
            case "repository 404":
                github.Overrides["repositories/901"] = () => Fail(new CommandException($"gh: Not Found (HTTP 404) {leak}"));
                break;
            case "item 404":
                github.Overrides["repos/else/renamed/issues/9"] = () => Fail(new CommandException($"gh: Not Found (HTTP 404) {leak}"));
                break;
            case "auth":
                github.Overrides["repositories/901"] = () => Fail(new GitHubAuthException("github.com", $"HTTP 401 {leak}"));
                break;
            case "rate limit":
                github.Overrides["repositories/901"] = () => Fail(new CommandException($"gh: API rate limit exceeded (HTTP 403) {leak}"));
                break;
            case "network":
                github.Overrides["repositories/901"] = () => Fail(new CommandException($"dial tcp: lookup api.github.com: no such host {leak}"));
                break;
            case "malformed":
                github.Overrides["repositories/901"] = () => Task.FromResult("{");
                break;
            case "different id":
                github.Overrides["repositories/901"] = () => Task.FromResult("""{"id":902,"full_name":"else/renamed"}""");
                break;
            case "moved":
                github.Overrides["repos/else/renamed/issues/9"] = () => Task.FromResult(
                    """{"number":9,"title":"Moved","html_url":"https://github.com/else/elsewhere/issues/9"}""");
                github.Overrides["repos/else/elsewhere"] = () => Task.FromResult("""{"id":904,"full_name":"else/elsewhere"}""");
                break;
            case "wrong kind":
                github.Overrides["repos/else/renamed/issues/9"] = () => Task.FromResult(
                    """{"number":9,"title":"Pull","html_url":"https://github.com/else/renamed/pull/9","pull_request":{}}""");
                break;
        }
        var launched = new List<Uri>();
        var (window, database) = TargetWindow(github, WorkspaceCatalog.Empty, uri =>
        {
            launched.Add(uri);
            return Task.FromResult(failure != "unsupported refused");
        });
        try
        {
            await IdleAsync(window);
            var before = StoreBytes(database);
            var link = failure switch
            {
                "unsupported" or "unsupported refused" => new Uri("https://github.com/else/renamed/discussions/3"),
                "unsupported http" => new Uri("http://github.com/else/renamed/discussions/3"),
                "unsupported other host" => new Uri("https://evil.example.com/else/renamed/discussions/3"),
                "unsupported credentials" => new Uri($"https://x:{TargetSecret}@github.com/else/renamed/discussions/3"),
                _ => null,
            };
            var result = failure.StartsWith("unsupported", StringComparison.Ordinal)
                ? await window.OpenTargetInBrowserAsync("github.com", link, "else/renamed discussion 3")
                : failure.StartsWith("unchosen host", StringComparison.Ordinal)
                    ? await window.OpenGitHubTargetAsync(new("unknown.example.com", 901, 9, WorkspaceItemKind.Issue, "",
                        "old/hint", failure.EndsWith("link", StringComparison.Ordinal) ? null : new Uri("https://unknown.example.com/old/hint/issues/9")))
                    : await window.OpenGitHubTargetAsync(Target());
            await IdleAsync(window);

            Assert.AreEqual(expected, result.Outcome, result.Message);
            Assert.AreEqual("Notifications", ShownDestination(window), "A failed open never switches the view.");
            Assert.IsFalse(window.FindControl<Grid>("WorkspacePage")!.IsVisible);
            StringAssert.Contains(DiscoveryStatusOf(window), message);
            Assert.IsFalse(DiscoveryStatusOf(window)!.Contains(TargetSecret, StringComparison.Ordinal), "gh's output isn't shown.");
            Assert.IsFalse(github.Commands.Any(command => command.Contains("issue view", StringComparison.Ordinal)));
            if (failure.StartsWith("unchosen", StringComparison.Ordinal))
                Assert.IsEmpty(github.Commands, "An unchosen host is never asked.");
            Assert.AreEqual(expected == TargetOpenOutcome.External || failure == "unsupported refused" ? 1 : 0, launched.Count);
            Assert.IsTrue(launched.All(uri => uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0));
            Assert.AreEqual(before, StoreBytes(database));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task HandingOffTheShownPullRequestLinksIssuesUnderTheVerifiedName() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var (window, _) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(42))).Outcome);
            await IdleAsync(window);
            Assert.AreEqual("#42 Item 42", window.FindControl<TextBlock>("DiffTitle")!.Text, "The pull request is shown.");

            var result = await window.CreateWorkspaceFromDiscoveryAsync(Target(42), TestContext.CancellationToken);
            await IdleAsync(window);

            Assert.AreEqual(DiscoveryHandoffOutcome.Created, result.Outcome, result.Message);
            var commands = github.Commands.Select(command => command[(command.IndexOf('|') + 1)..]).ToArray();
            var asked = commands.Where(command => command.StartsWith("gh api graphql ", StringComparison.Ordinal)
                && command.Contains("closingIssuesReferences", StringComparison.Ordinal)).ToArray();
            Assert.AreEqual(1, asked.Length, "The shown review's links aren't reused for an item GitHub just verified.");
            StringAssert.EndsWith(asked[0], "-f owner=else -f name=renamed -F number=42");
            Assert.IsFalse(commands.Any(command => command.EndsWith("--json closingIssuesReferences", StringComparison.Ordinal)),
                "Nothing asks for the links by name alone.");
            var catalog = window.CatalogForTesting;
            var repository = catalog.Repositories.Single();
            Assert.AreEqual(901L, repository.GitHubId);
            var items = catalog.Workspaces.Single(workspace => workspace.Id == result.Workspace).Items;
            Assert.IsTrue(items.Any(item => item is { Kind: WorkspaceItemKind.PullRequest, Number: 42 } && item.RepositoryId == repository.Id));
            Assert.IsTrue(items.Any(item => item is { Kind: WorkspaceItemKind.Issue, Number: 9 } && item.RepositoryId == repository.Id),
                "The linked issue comes from the repository GitHub verified by ID.");
            Assert.IsFalse(items.Any(item => item is { Kind: WorkspaceItemKind.Issue, Number: 7 }), "The shown review's links aren't reused.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(9, "not found", "doesn't exist, or you don't have access")]
    [DataRow(42, "not found", "doesn't exist, or you don't have access")]
    [DataRow(9, "network", "Couldn't load else/renamed#9 from github.com")]
    [DataRow(42, "auth", "Sign in to github.com again")]
    [DataRow(9, "after leaving", null)]
    [DataRow(42, "after leaving", null)]
    public Task FailedItemLoadReturnsToTheDestination(int number, string failure, string? message) =>
        s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var leak = $"token {TargetSecret} https://x:{TargetSecret}@github.com/";
        var itemFailure = failure switch
        {
            "auth" => new GitHubAuthException("github.com", $"HTTP 401 {leak}"),
            "network" => new CommandException($"dial tcp: no such host {leak}"),
            _ => new CommandException($"GraphQL: Could not resolve to an issue or pull request with the number of {number}. {leak}"),
        };
        var gate = (Waiting: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Release: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var (catalog, main) = MainWithItems();
        var (window, database) = TargetWindow(github, catalog);
        try
        {
            await IdleAsync(window);
            var (mainTabs, mainLayout) = await ArrangeMainAsync(window, main);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            var before = StoreContents(database);
            // Set once Main has loaded its own issue, so only the target's load meets them.
            github.ItemFailure = itemFailure;
            if (failure == "after leaving")
                github.ItemGate = gate;

            var opening = window.OpenGitHubTargetAsync(Target(number));
            if (failure == "after leaving")
            {
                // The load fails only once a newer choice has replaced the view, which it mustn't override.
                await WaitForSignal(gate.Waiting.Task);
                SelectDestination(window, "Insertions and flows");
                gate.Release.SetResult();
            }
            var result = await WaitForSignal(opening);
            await IdleAsync(window);

            var shown = window.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text)
                .Append(window.FindControl<TextBlock>("Status")?.Text).Append(DiscoveryStatusOf(window));
            Assert.IsFalse(shown.Any(text => text?.Contains(TargetSecret, StringComparison.Ordinal) == true), "gh's output isn't shown.");
            Assert.IsFalse(TargetViewShown(window));
            Assert.AreEqual(before, StoreContents(database));
            if (message is null)
            {
                Assert.AreEqual(TargetOpenOutcome.Superseded, result.Outcome, result.Message);
                Assert.AreEqual("Insertions and flows", ShownDestination(window));
                Assert.IsNull(DiscoveryStatusOf(window));
                SelectDestination(window, "Notifications");
                await IdleAsync(window);
                Assert.IsNull(DiscoveryStatusOf(window), "The dropped failure doesn't come back.");
                return true;
            }
            Assert.AreEqual(TargetOpenOutcome.Failed, result.Outcome, result.Message);
            Assert.AreEqual("Notifications", ShownDestination(window), "A failed load returns to the page that asked.");
            StringAssert.Contains(DiscoveryStatusOf(window), message);
            Assert.AreEqual(result.Message, DiscoveryStatusOf(window));

            // The workspace that was active before the view is restored behind the page, documents and layout included.
            AssertMainRestored(window, main, mainTabs, mainLayout, "behind the page");
            SelectWorkspace(window, main.Id);
            await IdleAsync(window);
            Assert.AreEqual("Main", ShownWorkspace(window));
            AssertMainRestored(window, main, mainTabs, mainLayout, "once chosen again");
            Assert.AreEqual(before, StoreContents(database));
            return true;
        }
        finally
        {
            gate.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(9, "initial fails first")]
    [DataRow(42, "initial fails first")]
    [DataRow(9, "newer loads first")]
    [DataRow(42, "newer loads first")]
    [DataRow(9, "newer fails first")]
    [DataRow(42, "newer fails first")]
    public Task NewerItemLoadInTheViewOwnsIt(int number, string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var leak = $"token {TargetSecret} https://x:{TargetSecret}@github.com/";
        TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        var initial = (Waiting: Signal(), Release: Signal(), Failure: (Exception?)new CommandException($"initial {leak}"));
        var newer = (Waiting: Signal(), Release: Signal(),
            Failure: order == "newer fails first" ? new CommandException($"dial tcp: no such host {leak}") : (Exception?)null);
        github.ItemLoads.Enqueue(initial);
        github.ItemLoads.Enqueue(newer);
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", []);
        var (window, database) = TargetWindow(github, new WorkspaceCatalog([], [main]));
        try
        {
            await IdleAsync(window);
            SelectWorkspace(window, main.Id);
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            var before = StoreBytes(database);

            var opening = window.OpenGitHubTargetAsync(Target(number));
            await WaitForSignal(initial.Waiting.Task);
            // Choosing the item's tab again while its first load is held starts a newer load in the view.
            var tabs = window.FindControl<ListBox>("ItemTabs")!;
            await WaitFor(() => tabs.GetVisualDescendants().OfType<ListBoxItem>().Any(), window);
            var row = tabs.GetVisualDescendants().OfType<ListBoxItem>().First();
            var center = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(center, MouseButton.Left, RawInputModifiers.None);
            await WaitForSignal(newer.Waiting.Task);

            if (order == "initial fails first")
            {
                initial.Release.SetResult();
                var early = await WaitForSignal(opening);
                Assert.AreEqual(TargetOpenOutcome.Superseded, early.Outcome, early.Message);
                Assert.IsTrue(TargetViewShown(window), "The newer load keeps the view while it's running.");
                newer.Release.SetResult();
            }
            else
            {
                newer.Release.SetResult();
                var loading = window.FindControl<ProgressBar>("Loading")!;
                await WaitFor(() => !loading.IsIndeterminate, window);
                Assert.IsFalse(opening.IsCompleted, "The initial load is still held.");
                initial.Release.SetResult();
            }
            var result = await WaitForSignal(opening);
            await IdleAsync(window);

            var shown = window.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text)
                .Append(window.FindControl<TextBlock>("Status")?.Text).Append(DiscoveryStatusOf(window));
            Assert.IsFalse(shown.Any(text => text?.Contains(TargetSecret, StringComparison.Ordinal) == true), "gh's output isn't shown.");
            Assert.AreEqual(TargetOpenOutcome.Superseded, result.Outcome, result.Message);
            Assert.IsTrue(TargetViewShown(window), "The newer load owns the view.");
            Assert.AreEqual("Notifications", window.FindControl<TextBlock>("WorkspaceTitle")!.Text);
            Assert.IsInstanceOfType<IDiscoveryDestination>(window.FindControl<ListBox>("DiscoveryRail")!.SelectedItem);
            Assert.IsNull(DiscoveryStatusOf(window));
            Assert.AreEqual(before, StoreBytes(database));
            if (order == "newer fails first")
            {
                StringAssert.Contains(window.FindControl<TextBlock>("Status")!.Text, "Couldn't load else/renamed#");
                return true;
            }
            Assert.AreEqual(number == 42 ? "#42 Item 42" : "#9 Item 9", number == 42
                ? window.FindControl<TextBlock>("DiffTitle")!.Text : window.FindControl<TextBlock>("IssueTitle")!.Text);
            Assert.IsFalse(window.FindControl<TextBlock>("Status")!.Text?.Contains("Couldn't", StringComparison.Ordinal) == true,
                "The stale initial failure doesn't apply.");
            return true;
        }
        finally
        {
            initial.Release.TrySetResult();
            newer.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ViewerReviewFailureInATargetShowsNoDiagnostics() => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub { Reviewed = '2' };
        github.Overrides["user --jq .login"] = () =>
            Task.FromException<string>(new CommandException($"dial tcp: no such host token {TargetSecret}"));
        var (window, _) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(42))).Outcome);
            await IdleAsync(window);

            Assert.IsTrue(github.Commands.Any(command => command.EndsWith("user --jq .login", StringComparison.Ordinal)),
                "The viewer's last review is looked up.");
            var hint = ToolTip.GetTip(window.FindControl<Button>("SinceReviewButton")!) as string;
            Assert.AreEqual("Couldn't find your last review: Couldn't load else/renamed#42 from github.com.", hint);
            Assert.IsFalse(hint!.Contains(TargetSecret, StringComparison.Ordinal), hint);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("create fails first")]
    [DataRow("open finishes first")]
    public Task CreateFromThePageDropsAPendingOpensStatus(string order) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var gates = new[] { "repositories/901", "repositories/903" }.ToDictionary(endpoint => endpoint, _ =>
            (Waiting: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                Release: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
        github.Overrides["repositories/901"] = async () =>
        {
            gates["repositories/901"].Waiting.TrySetResult();
            await gates["repositories/901"].Release.Task;
            return """{"id":901,"full_name":"else/renamed"}""";
        };
        github.Overrides["repositories/903"] = async () =>
        {
            gates["repositories/903"].Waiting.TrySetResult();
            await gates["repositories/903"].Release.Task;
            throw new CommandException("gh: Not Found (HTTP 404)");
        };
        var (window, database) = TargetWindow(github, WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            var before = StoreBytes(database);
            var opening = window.OpenGitHubTargetAsync(Target());
            await WaitForSignal(gates["repositories/901"].Waiting.Task);
            Assert.AreEqual("Opening old/hint#9...", DiscoveryStatusOf(window));

            // Creating a workspace from the page is a newer choice than the open.
            var creating = window.CreateWorkspaceFromDiscoveryAsync(Target(10, 903, hint: "else/third"), TestContext.CancellationToken);
            await WaitForSignal(gates["repositories/903"].Waiting.Task);
            var (first, second) = order == "create fails first" ? ("repositories/903", "repositories/901") : ("repositories/901", "repositories/903");
            gates[first].Release.SetResult();
            if (order == "create fails first")
                Assert.AreEqual(DiscoveryHandoffOutcome.Failed, (await WaitForSignal(creating)).Outcome);
            else
                Assert.AreEqual(TargetOpenOutcome.Superseded, (await WaitForSignal(opening)).Outcome);
            await IdleAsync(window);
            gates[second].Release.SetResult();
            Assert.AreEqual(TargetOpenOutcome.Superseded, (await WaitForSignal(opening)).Outcome);
            Assert.AreEqual(DiscoveryHandoffOutcome.Failed, (await WaitForSignal(creating)).Outcome);
            await IdleAsync(window);

            Assert.IsNull(DiscoveryStatusOf(window), "Nothing is still opening.");
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.IsFalse(TargetViewShown(window));
            Assert.AreEqual(before, StoreBytes(database));
            return true;
        }
        finally
        {
            foreach (var gate in gates.Values)
                gate.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task AccountChangeLeavesAnOpenedTarget() => s_session.Dispatch(async Task<bool> () =>
    {
        var (window, database) = TargetWindow(new TargetGitHub(), WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            var before = StoreBytes(database);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(42))).Outcome);
            await IdleAsync(window);
            Assert.IsTrue(TargetViewShown(window));

            window.ReloadAfterSignIn();
            await IdleAsync(window);

            Assert.IsFalse(TargetViewShown(window), "What was opened for the previous account isn't shown for the next.");
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.AreEqual(0, window.FindControl<ListBox>("ItemTabs")!.ItemCount);
            Assert.AreEqual(before, StoreBytes(database));
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CheckoutOnAnotherHostIsNeverAsked() => s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("target-remote-").FullName;
        var github = new TargetGitHub();
        // The cataloged checkout's remote has since been pointed at a host the user never chose.
        github.Remotes[root] = "https://unknown.example.com/else/renamed.git";
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "github.com", "else", "renamed", root, GitHubId: 901));
        var (window, database) = TargetWindow(github, catalog);
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            var before = StoreBytes(database);

            var result = await window.OpenGitHubTargetAsync(Target());
            await IdleAsync(window);

            Assert.AreEqual(TargetOpenOutcome.Opened, result.Outcome, result.Message);
            var commands = github.Commands.ToArray();
            Assert.IsFalse(commands.Any(command => command.Contains("unknown.example.com", StringComparison.Ordinal)
                && !command.Contains("git remote get-url", StringComparison.Ordinal)), string.Join("; ", commands));
            Assert.IsFalse(commands.Any(command => command.StartsWith(root + "|gh ", StringComparison.OrdinalIgnoreCase)),
                "The target opens without the checkout.");
            Assert.AreEqual(before, StoreBytes(database));
            return true;
        }
        finally
        {
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task CreatingAWorkspaceFromTheTargetViewShowsIt() => s_session.Dispatch(async Task<bool> () =>
    {
        var (window, _) = TargetWindow(new TargetGitHub(), WorkspaceCatalog.Empty);
        try
        {
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target())).Outcome);

            var created = await window.CreateWorkspaceAsync(null);
            await IdleAsync(window);

            Assert.IsNotNull(created);
            Assert.AreEqual(created, (window.FindControl<ListBox>("WorkspaceRail")!.SelectedItem as WorkspaceEntry)?.Id);
            Assert.IsNull(window.FindControl<ListBox>("DiscoveryRail")!.SelectedItem);
            Assert.IsNotNull(ShownWorkspace(window));
            Assert.AreEqual(0, window.FindControl<ListBox>("ItemTabs")!.ItemCount, "The target doesn't follow into the workspace.");
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(9, "workspace")]
    [DataRow(42, "workspace")]
    [DataRow(9, "other destination")]
    [DataRow(42, "other destination")]
    [DataRow(9, "account change")]
    [DataRow(42, "account change")]
    public Task LateItemLoadAfterLeavingTheTargetShowsNowhere(int number, string leave) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        var gate = (Waiting: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Release: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        github.ItemGate = gate;
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", []);
        var (window, database) = TargetWindow(github, new WorkspaceCatalog([], [main]));
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            var before = StoreBytes(database);
            var open = window.OpenGitHubTargetAsync(Target(number));
            await WaitForSignal(gate.Waiting.Task);
            Assert.IsTrue(TargetViewShown(window), "The view switches once the repository resolves.");

            if (leave == "workspace")
                SelectWorkspace(window, main.Id);
            else if (leave == "account change")
                window.ReloadAfterSignIn();
            else
                SelectDestination(window, "Insertions and flows");
            gate.Release.TrySetResult();
            Assert.AreEqual(TargetOpenOutcome.Superseded, (await WaitForSignal(open)).Outcome);
            await IdleAsync(window);

            T? Field<T>(string name) where T : class => (T?)typeof(ReviewWindow)
                .GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window);
            Assert.IsNull(Field<object>("_shownReview"), "The late pull request isn't shown.");
            Assert.IsNull(Field<object>("_shownIssue"), "The late issue isn't shown.");
            Assert.IsEmpty(window.FindControl<StackPanel>("IssueContent")!.Children.OfType<Grid>(), "The late issue isn't rendered.");
            if (leave == "workspace")
            {
                Assert.AreEqual("Main", ShownWorkspace(window));
                Assert.AreEqual(0, window.FindControl<ListBox>("ItemTabs")!.ItemCount);
            }
            else
            {
                Assert.AreEqual(leave == "account change" ? "Notifications" : "Insertions and flows", ShownDestination(window));
                Assert.IsFalse(TargetViewShown(window));
            }
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.IsNull(DiscoveryStatusOf(window));
            Assert.AreEqual(before, StoreBytes(database));
            return true;
        }
        finally
        {
            gate.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow("older open finishes first")]
    [DataRow("newer open finishes first")]
    [DataRow("other destination")]
    [DataRow("workspace")]
    [DataRow("account change")]
    public Task StaleTargetResolutionsNeverSwitchTheView(string race) => s_session.Dispatch(async Task<bool> () =>
    {
        var github = new TargetGitHub();
        // The gates ignore cancellation, so a stale resolution really does finish after it's replaced.
        var gates = new[] { "repositories/901", "repositories/903" }.ToDictionary(endpoint => endpoint, endpoint =>
            (Waiting: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                Release: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
        foreach (var (endpoint, gate) in gates)
        {
            var name = endpoint.EndsWith("901", StringComparison.Ordinal) ? "else/renamed" : "else/third";
            github.Overrides[endpoint] = async () =>
            {
                gate.Waiting.TrySetResult();
                await gate.Release.Task;
                return $$"""{"id":{{endpoint[^3..]}},"full_name":"{{name}}"}""";
            };
        }
        var main = new WorkspaceRecord(Guid.NewGuid(), "Main", []);
        var (window, database) = TargetWindow(github, new WorkspaceCatalog([], [main]));
        try
        {
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            var before = StoreBytes(database);
            var older = window.OpenGitHubTargetAsync(Target());
            await WaitForSignal(gates["repositories/901"].Waiting.Task);
            Assert.AreEqual("Notifications", ShownDestination(window));
            Assert.AreEqual("Opening old/hint#9...", DiscoveryStatusOf(window), "A pending open shows that it's resolving.");
            Task<TargetOpenResult>? newer = null;
            switch (race)
            {
                case "older open finishes first" or "newer open finishes first":
                    newer = window.OpenGitHubTargetAsync(Target(10, 903, hint: "else/third"));
                    await WaitForSignal(gates["repositories/903"].Waiting.Task);
                    break;
                case "other destination":
                    SelectDestination(window, "Insertions and flows");
                    break;
                case "account change":
                    window.ReloadAfterSignIn();
                    break;
                default:
                    SelectWorkspace(window, main.Id);
                    break;
            }

            if (race == "newer open finishes first")
            {
                gates["repositories/903"].Release.TrySetResult();
                var newerResult = await WaitForSignal(newer!);
                Assert.AreEqual(TargetOpenOutcome.Opened, newerResult.Outcome, newerResult.Message);
            }
            gates["repositories/901"].Release.TrySetResult();
            Assert.AreEqual(TargetOpenOutcome.Superseded, (await WaitForSignal(older)).Outcome);
            if (race == "older open finishes first")
            {
                Assert.IsFalse(TargetViewShown(window), "The replaced open didn't switch the view before the newer one resolved.");
                gates["repositories/903"].Release.TrySetResult();
                var newerResult = await WaitForSignal(newer!);
                Assert.AreEqual(TargetOpenOutcome.Opened, newerResult.Outcome, newerResult.Message);
            }
            await IdleAsync(window);

            Assert.IsFalse(github.Commands.Any(command => command.Contains("issue view 9 ", StringComparison.Ordinal)),
                "The replaced target never loads.");
            switch (race)
            {
                case "other destination":
                    Assert.AreEqual("Insertions and flows", ShownDestination(window));
                    Assert.IsNull(DiscoveryStatusOf(window));
                    // Returning to the destination the open started on doesn't bring the dropped open back.
                    SelectDestination(window, "Notifications");
                    await IdleAsync(window);
                    Assert.AreEqual("Notifications", ShownDestination(window));
                    Assert.IsNull(DiscoveryStatusOf(window));
                    Assert.IsFalse(TargetViewShown(window));
                    break;
                case "workspace":
                    Assert.AreEqual("Main", ShownWorkspace(window));
                    SelectDestination(window, "Notifications");
                    await IdleAsync(window);
                    Assert.IsNull(DiscoveryStatusOf(window));
                    Assert.IsFalse(TargetViewShown(window));
                    break;
                case "account change":
                    Assert.AreEqual("Notifications", ShownDestination(window));
                    Assert.IsNull(DiscoveryStatusOf(window), "Nothing resolved for the previous account is reported.");
                    Assert.IsFalse(TargetViewShown(window));
                    break;
                default:
                    Assert.IsTrue(TargetViewShown(window));
                    Assert.AreEqual("#10 Item 10", window.FindControl<TextBlock>("IssueTitle")!.Text);
                    Assert.AreEqual("github.com/else/third", window.FindControl<TextBlock>("RepositoryLabel")!.Text);
                    break;
            }
            Assert.AreEqual(before, StoreBytes(database));
            return true;
        }
        finally
        {
            foreach (var gate in gates.Values)
                gate.Release.TrySetResult();
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}
