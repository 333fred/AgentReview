using AgentReview.Core;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgentReview.Desktop.Tests;

public sealed partial class DocumentSurfaceTests
{
    private static string CatalogBytes(string database) => string.Join(",", new[] { database, database + "-wal" }
        .Select(path =>
        {
            // Opening the database in WAL mode leaves an empty log, which isn't a write.
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
                return "-";
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
        }));

    [TestMethod]
    public Task ACatalogWithARepositoryOffGitHubDotComIsALoadErrorAndIsNeverSaved() => s_session.Dispatch(async Task<bool> () =>
    {
        var (catalog, _) = WorkspaceCatalog.Empty.AddRepository(new(Guid.NewGuid(), "org", "main", GitHubId: 101));
        var database = SeedCatalog(catalog.AddWorkspace(new WorkspaceRecord(Guid.NewGuid(), "Kept", [])));
        using (var store = new WorkspaceCatalogStore(database))
        {
            store.Load();
            store.ExecuteForTesting("INSERT INTO repositories VALUES (randomblob(16), 'ghe.example.com', 101, 'org', 'main', NULL, 1)");
        }

        var before = CatalogBytes(database);
        var github = new TargetGitHub();
        var window = new ReviewWindow(null, github.Service(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            Assert.AreEqual("Saved workspaces couldn't be loaded. See Settings for details.",
                window.FindControl<TextBlock>("WelcomeMessage")!.Text);
            StringAssert.EndsWith(window.FindControl<TextBlock>("SettingsStatus")!.Text,
                "Invalid workspace catalog: a repository isn't on GitHub.com. AgentReview works with GitHub.com only.");
            Assert.AreEqual(0, window.FindControl<ListBox>("WorkspaceRail")!.ItemCount, "Nothing from the catalog is shown.");

            SelectDestination(window, "Insertions and flows");
            await IdleAsync(window);
            SelectDestination(window, "Notifications");
            await IdleAsync(window);
            Assert.AreEqual(before, CatalogBytes(database), "Switching views doesn't save the catalog.");
            Assert.IsFalse(github.Commands.Any(command => command.Contains("ghe.example.com", StringComparison.Ordinal)));
        }
        finally
        {
            await CloseAsync(window);
        }

        Assert.AreEqual(before, CatalogBytes(database), "Closing doesn't save an empty or partial catalog over it.");
        using (var store = new WorkspaceCatalogStore(database))
            Assert.ThrowsExactly<InvalidDataException>(() => store.Load());
        return true;
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task ACheckoutWithARemoteOffGitHubDotComIsAddedAsLocalOnly() => s_session.Dispatch(async Task<bool> () =>
    {
        var root = Directory.CreateTempSubdirectory("foreign-remote-").FullName;
        var token = TestContext.CancellationToken;
        await CommandRunner.RunAsync(root, "git", ["init", "-q"], token);
        await CommandRunner.RunAsync(root, "git", ["remote", "add", "origin", "https://github.com/org/main.git"], token);
        await CommandRunner.RunAsync(root, "git", ["remote", "add", "upstream",
            $"https://x:{TargetSecret}@ghe.example.com/org/main.git"], token);
        var asked = new List<string>();
        var service = new ReviewService((directory, program, args, t) =>
        {
            if (program == "git")
                return CommandRunner.RunAsync(directory, program, args, t);
            lock (asked)
                asked.Add($"{program} {string.Join(' ', args)}");
            return Task.FromResult(args is [_, "list", ..] ? "[]" : "{}");
        });
        var database = SeedCatalog(WorkspaceCatalog.Empty);
        var window = new ReviewWindow(null, service, new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time);
        window.Show();
        try
        {
            await IdleAsync(window);
            await window.AddRepositoryAsync(root);
            await IdleAsync(window);

            var repository = window.CatalogForTesting.Repositories.Single();
            Assert.AreEqual((null, null, Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))),
                (repository.Slug, repository.GitHubId, repository.LocalPath), "The checkout is kept, as a local-only repository.");
            lock (asked)
                Assert.IsEmpty(asked, "Neither origin nor a same-named GitHub.com repository is looked up.");
            Assert.IsFalse(window.FindControl<Border>("AuthBar")!.IsVisible);
            AssertNoSecretShown(window, window.FindControl<TextBlock>("SettingsStatus")!.Text);
            return true;
        }
        finally
        {
            await CloseAsync(window);
            Directory.Delete(root, recursive: true);
        }
    }, TestContext.CancellationToken);

    [TestMethod]
    public Task OnlyGitHubDotComIssueLinksOpenInTheApp() => s_session.Dispatch(async Task<bool> () =>
    {
        (string Label, string Href, bool InApp)[] links =
        [
            ("Same", "/else/renamed/issues/5", true),
            ("Relative", "issues/6", true),
            ("Cross", "https://github.com/else/third/issues/7", true),
            ("CrossRelative", "/else/third/issues/8", true),
            ("Upper", "https://GitHub.com/else/renamed/issues/5", true),
            ("Enterprise", "https://ghe.example.com/else/renamed/issues/5", false),
            ("Lookalike", "https://github.com.evil.example/else/renamed/issues/5", false),
            ("Api", "https://api.github.com/repos/else/renamed/issues/5", false),
            ("UserInfo", "https://user@github.com/else/renamed/issues/5", false),
            ("Port", "https://github.com:8443/else/renamed/issues/5", false),
            ("Plain", "http://github.com/else/renamed/issues/5", false),
            ("Profile", "https://github.com/else", false),
            ("RelativeProfile", "/else", false),
            ("Pull", "https://github.com/else/renamed/pull/5", false),
            ("Blob", "https://github.com/else/renamed/blob/main/issues/5", false),
            ("Root", "https://github.com/else/renamed", false),
            ("Org", "/orgs/else", false),
            ("Gist", "https://gist.github.com/else/5", false),
            ("ApiIssue", "https://api.github.com/else/renamed/issues/5", false),
            ("ForeignProtocolRelative", "//evil.example/else/renamed/issues/5", false),
            ("ProtocolRelative", "//github.com/else/renamed/issues/5", true),
        ];
        var body = string.Join(" ", links.Select(link => $"[{link.Label}]({link.Href})"));
        var github = new TargetGitHub();
        github.Overrides["issue view 9 --repo github.com/else/renamed --json id,number,title,author,labels,state,stateReason,body,comments,createdAt,closedAt,assignees,milestone,reactionGroups"] =
            () => Task.FromResult($$"""{"number":9,"title":"Item 9","state":"OPEN","body":{{System.Text.Json.JsonSerializer.Serialize(body)}}}""");
        var launched = new List<Uri>();
        var database = SeedCatalog(WorkspaceCatalog.Empty);
        var window = new ReviewWindow(null, github.Service(), new WorkspaceCatalogStore(database),
            sessions: Sessions, watchers: Watches.Service, time: Time)
        {
            LaunchTargetUri = _ => Task.FromResult(true),
            LaunchIssueUri = uri => { launched.Add(uri); return Task.FromResult(true); },
        };
        window.Show();
        try
        {
            await IdleAsync(window);
            Assert.AreEqual(TargetOpenOutcome.Opened, (await window.OpenGitHubTargetAsync(Target(9))).Outcome);
            await IdleAsync(window);
            var content = window.FindControl<StackPanel>("IssueContent")!;
            await Find<Button>(content, button => Equals(button.Content, "Same"));
            var buttons = content.GetVisualDescendants().OfType<Button>().Select(button => button.Content as string).ToHashSet();
            foreach (var (label, _, inApp) in links)
                Assert.AreEqual(inApp, buttons.Contains(label), label);
            var text = string.Join(" ", content.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Inlines?.Text ?? block.Text));
            foreach (var (label, _, inApp) in links.Where(link => !link.InApp))
                StringAssert.Contains(text, label, "A link that doesn't open in the app keeps its text.");
            Assert.IsTrue(ReviewWindow.TryIssueReference("//github.com/else/renamed/issues/5", "github.com/else/renamed",
                out var protocolRelative, out var protocolRelativeNumber));
            Assert.AreEqual(("github.com/else/renamed", 5), (protocolRelative, protocolRelativeNumber));

            var open = content.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Content is TextBlock { Text: "Open on GitHub ↗" });
            Click(open);
            await IdleAsync(window);
            Assert.AreEqual("https://github.com/else/renamed/issues/9", launched.Single().ToString(),
                "The issue opens on GitHub.com under the name GitHub verified, not the listed hint.");

            github.Commands.Clear();
            Click(content.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Cross")));
            await WaitForSignal(window.IssueReferenceTask!);
            await IdleAsync(window);
            Assert.IsTrue(github.Commands.Any(command => command.EndsWith("|gh api --hostname github.com repos/else/third",
                StringComparison.Ordinal)), string.Join("; ", github.Commands));
            Assert.AreEqual("#7 Item 7", window.FindControl<TextBlock>("IssueTitle")!.Text);
            AssertNoSecretShown(window);
            return true;
        }
        finally
        {
            await CloseAsync(window);
        }
    }, TestContext.CancellationToken);
}
