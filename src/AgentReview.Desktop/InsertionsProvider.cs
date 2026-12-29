using System.Collections.Immutable;
using System.Text.Json;
using AgentReview.Core.AzureDevOps;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgentReview.Desktop;

internal sealed record InsertionsSnapshot : AdoSnapshot
{
    public InsertionsSnapshot(string identityKey, ImmutableArray<InsertionSection> sections, ImmutableArray<string> products,
        InsertionProductChoice choice) : base(identityKey)
    {
        Sections = sections;
        Products = products;
        Choice = choice;
    }

    public ImmutableArray<InsertionSection> Sections { get; }

    /// <summary>The products the listed pull requests and the saved choices name, offered in the picker.</summary>
    public ImmutableArray<string> Products { get; }

    public InsertionProductChoice Choice { get; }

    // The product picker stays on the page even when no section has rows.
    public override bool IsEmpty => false;
}

/// <summary>
/// Insertion pull requests into the Visual Studio repository, read only, from the accounts that create them. Each section
/// and each pull request's checks fail on their own; failures that end the load are left to the page.
/// </summary>
internal sealed class InsertionsProvider : AzureDevOpsDiscoveryProvider<InsertionsSnapshot>
{
    internal const string RepositoryId = "a290117c-5a8a-40f7-bc2c-f14dbe3acf6d";
    internal const string ProjectId = "0bdbc590-a062-4c3f-b0f6-9383f67865ee";
    internal static readonly ImmutableArray<string> CreatorIds =
        ["122d5278-3e55-4868-9d40-1e28c2515fc4", "ab734427-f175-6827-b257-5bd7b61f13a6"];
    private const string Api = "https://dev.azure.com/devdiv/devdiv/_apis";
    private const string Web = "https://dev.azure.com/devdiv/DevDiv";
    private const int PageSize = 100;
    private const int DetailRequests = 4;

    private readonly InsertionProducts _products;
    private readonly TimeProvider _time;

    public InsertionsProvider(InsertionProducts products)
    {
        _products = products;
        _time = TimeProvider.System;
    }

    internal InsertionsProvider(InsertionProducts products, IAdoTokenSource tokens, HttpClient http, TimeProvider time)
        : base(tokens, http, time)
    {
        _products = products;
        _time = time;
    }

    public override string Kind => "insertions";
    public override string Name => "Insertions and flows";
    public override string Icon => "I";

    protected override async Task<InsertionsSnapshot> LoadAdoAsync(AdoLoad load, InsertionsSnapshot? previous,
        CancellationToken cancellationToken)
    {
        var choice = _products.Load();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var gate = new SemaphoreSlim(DetailRequests);
        InsertionSection? Earlier(string name) => previous?.Sections.FirstOrDefault(section => section.Name == name);
        // Checks are kept by pull request rather than by section, since one moves from Active to Closed when it completes.
        var checks = previous?.Sections.SelectMany(section => section.Rows).DistinctBy(row => row.Id).ToDictionary(row => row.Id)
            ?? new Dictionary<int, InsertionRow>();
        var lists = await Task.WhenAll(ListAsync(load, ["active"], stop), ListAsync(load, ["completed", "abandoned"], stop))
            .ConfigureAwait(false);
        // A pull request whose status changed while the lists were read can be in both; it's shown once, under Closed.
        if (lists[1].Rows is { } closed && lists[0].Rows is { } active)
        {
            var closedIds = closed.Select(row => row.Id).ToHashSet();
            lists[0] = lists[0] with { Rows = [.. active.Where(row => !closedIds.Contains(row.Id))] };
        }
        var loaded = await Task.WhenAll(
            SectionAsync(load, "Active", lists[0], lists[1], Earlier("Active"), checks, choice, gate, stop),
            SectionAsync(load, "Closed", lists[1], lists[0], Earlier("Closed"), checks, choice, gate, stop)).ConfigureAwait(false);
        var products = loaded.SelectMany(section => section.Products).OfType<string>()
            .Concat(choice.Excluded)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.CurrentCultureIgnoreCase);
        return new(load.IdentityKey, [.. loaded.Select(section => section.Section)], [.. products], choice);
    }

    /// <param name="Rows">The pull requests listed, or null when the list couldn't be read.</param>
    /// <param name="Error">Why the list couldn't be read, or why only part of it was.</param>
    private sealed record Listing(InsertionRow[]? Rows, string? Error);

    /// <summary>Failures that leave the rest of the page to load. Sign-in failures and account changes end the whole load.</summary>
    private static bool Local(AdoFailureException failure) => !failure.EndsLoad
        && failure.Failure is AdoFailure.PermissionDenied or AdoFailure.NetworkFailure or AdoFailure.InvalidResponse or AdoFailure.Partial;

    private static async Task<Listing> ListAsync(AdoLoad load, string[] statuses, CancellationTokenSource stop)
    {
        try
        {
            var items = new List<JsonElement>();
            string? partial = null;
            foreach (var creator in CreatorIds)
            {
                foreach (var status in statuses)
                {
                    var pages = await load.GetSkipPagesAsync($"{Api}/git/repositories/{RepositoryId}/pullrequests"
                        + $"?searchCriteria.creatorId={creator}&searchCriteria.status={status}&api-version=6.0", PageSize, stop.Token)
                        .ConfigureAwait(false);
                    if (pages.Failure == AdoFailure.InvalidResponse)
                        throw new AdoFailureException(AdoFailure.InvalidResponse);
                    if (pages.Failure is not null)
                        partial = AzureDevOpsText.For(AdoFailure.Partial);
                    items.AddRange(pages.Items);
                }
            }

            return new([.. items.Where(item => CreatorIds.Contains(InsertionData.Creator(item), StringComparer.OrdinalIgnoreCase))
                .Select(InsertionData.Row).DistinctBy(row => row.Id)], partial);
        }
        catch (AdoFailureException failure) when (Local(failure))
        {
            return new(null, AzureDevOpsText.For(failure.Failure));
        }
        catch
        {
            // Nothing else this load requests can be shown, so the rest of it stops.
            await stop.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <param name="other">The other section's listing; a pull request it lists now isn't kept here as stale.</param>
    private static async Task<(InsertionSection Section, IEnumerable<string?> Products)> SectionAsync(AdoLoad load, string name,
        Listing listing, Listing other, InsertionSection? earlier, Dictionary<int, InsertionRow> before, InsertionProductChoice choice,
        SemaphoreSlim gate, CancellationTokenSource stop)
    {
        if (listing.Rows is not { } listed)
        {
            var moved = other.Rows?.Select(row => row.Id).ToHashSet() ?? [];
            ImmutableArray<InsertionRow> kept = [.. earlier?.Rows.Where(row => choice.Includes(row.Product) && !moved.Contains(row.Id)) ?? []];
            return (new(name, kept, listing.Error, Stale: kept.Length > 0), kept.Select(row => row.Product));
        }

        var rows = await Task.WhenAll(listed.Where(row => choice.Includes(row.Product))
            .OrderByDescending(row => row.Created).ThenByDescending(row => row.Id)
            .Select(row => DetailsAsync(load, row, before.GetValueOrDefault(row.Id), gate, stop))).ConfigureAwait(false);
        return (new(name, [.. rows], listing.Error, Stale: false), listed.Select(row => row.Product));
    }

    private static async Task<InsertionRow> DetailsAsync(AdoLoad load, InsertionRow row, InsertionRow? earlier, SemaphoreSlim gate,
        CancellationTokenSource stop)
    {
        await gate.WaitAsync(stop.Token).ConfigureAwait(false);
        try
        {
            var artifact = Uri.EscapeDataString($"vstfs:///CodeReview/CodeReviewId/{ProjectId}/{row.Id}");
            var threads = (await load.GetAllAsync($"{Api}/git/repositories/{RepositoryId}/pullrequests/{row.Id}/threads?api-version=6.0",
                stop.Token).ConfigureAwait(false)).EnsureComplete();
            var policies = (await load.GetAllAsync($"{Api}/policy/evaluations?artifactId={artifact}&api-version=6.0-preview.1",
                stop.Token).ConfigureAwait(false)).EnsureComplete();
            var builds = (await load.GetAllAsync($"{Api}/build/builds?repositoryId={RepositoryId}&repositoryType=TfsGit"
                + $"&branchName=refs/pull/{row.Id}/merge&reasonFilter=pullRequest&api-version=6.0", stop.Token).ConfigureAwait(false))
                .EnsureComplete();
            return row with
            {
                Details = new(new(InsertionData.FailingPolicies(policies), InsertionData.FailingBuilds(builds), builds.Length,
                    InsertionData.Validation(threads)), null),
            };
        }
        catch (AdoFailureException failure) when (Local(failure))
        {
            return row with { Details = new(earlier?.Details.Checks, AzureDevOpsText.For(failure.Failure)) };
        }
        catch
        {
            await stop.CancelAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    protected override Control CreateAdoContent(InsertionsSnapshot snapshot, IDiscoveryHost host)
    {
        var opener = host as IDiscoveryOpener;
        var items = snapshot.Sections.SelectMany(section => section.Rows.Cast<object>().Prepend(section)).ToArray();
        var list = new ItemsControl
        {
            ItemsSource = items,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<object?>((item, _) => item switch
            {
                InsertionSection section => Header(section),
                InsertionRow row => Row(row, opener),
                _ => new Panel(),
            }),
        };
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = list,
        };
        return new DockPanel { Tag = snapshot, Children = { Picker(snapshot, host), scroll } };
    }

    private Control Picker(InsertionsSnapshot snapshot, IDiscoveryHost host)
    {
        var panel = new StackPanel { Spacing = 6, Margin = new(0, 0, 0, 8), [DockPanel.DockProperty] = Dock.Top };
        panel.Children.Add(new SelectableTextBlock { Text = "Products", FontWeight = FontWeight.SemiBold });
        if (snapshot.Choice.Error is { } error)
            panel.Children.Add(Colored(error, "Red"));
        var failure = Colored("", "Red");
        failure.IsVisible = false;
        var excluded = snapshot.Choice.Excluded;
        bool Save(ImmutableArray<string> next)
        {
            // The boxes keep a choice that couldn't be saved, so the next save includes it.
            excluded = next;
            try
            {
                _products.Save(next);
            }
            catch (Exception saving) when (saving is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                failure.Text = $"Couldn't save the product choices to {_products.FilePath}.";
                failure.IsVisible = true;
                return false;
            }
            host.Refresh();
            return true;
        }

        var boxes = new WrapPanel();
        var all = new Button { Content = "Show all products", Classes = { "ghost" }, IsEnabled = !excluded.IsEmpty, Margin = new(0, 0, 12, 0) };
        AutomationProperties.SetName(all, "Show all products");
        all.Click += (_, _) =>
        {
            // The boxes don't change until the page reloads, so a choice that couldn't be saved stays as they show it.
            var shown = excluded;
            if (!Save([]))
                excluded = shown;
        };
        boxes.Children.Add(all);
        foreach (var product in snapshot.Products)
        {
            var box = Box(product, !excluded.Contains(product));
            box.IsCheckedChanged += (_, _) => Save(box.IsChecked == true
                ? excluded.Remove(product) : [.. excluded.Append(product).Distinct()]);
            boxes.Children.Add(box);
        }
        panel.Children.Add(boxes);
        panel.Children.Add(failure);
        return panel;
    }

    private static CheckBox Box(string label, bool chosen)
    {
        // A text header, so underscores in a product's name aren't taken as access keys.
        var box = new CheckBox { Content = new TextBlock { Text = label }, IsChecked = chosen, Margin = new(0, 0, 12, 0) };
        AutomationProperties.SetName(box, label);
        return box;
    }

    private static Control Header(InsertionSection section)
    {
        var panel = new StackPanel { Spacing = 4, Margin = new(0, 12, 0, 6) };
        panel.Children.Add(new SelectableTextBlock { Text = $"{section.Name} ({section.Rows.Length})", FontWeight = FontWeight.SemiBold });
        if (section.Error is { } error)
        {
            panel.Children.Add(Colored(section switch
            {
                { Stale: true } => $"Couldn't refresh {section.Name}; showing earlier results. {error}",
                { Rows.Length: > 0 } => error,
                _ => $"Couldn't load {section.Name}. {error}",
            }, "Red"));
        }
        else if (section.Rows.Length == 0)
        {
            panel.Children.Add(Colored("No insertion PRs for the selected products.", "Base04"));
        }
        return panel;
    }

    private Control Row(InsertionRow row, IDiscoveryOpener? opener)
    {
        var text = new StackPanel { Spacing = 2 };
        var title = Colored(row.Title, "Base06");
        title.FontWeight = FontWeight.SemiBold;
        text.Children.Add(title);
        var status = row.Status.ToString().ToLowerInvariant();
        text.Children.Add(Colored($"{row.Product ?? "Unknown product"} · {status} · {ReviewWindow.Ago(_time.GetUtcNow() - row.Created)}", "Base04"));
        var side = new StackPanel { Spacing = 4, [Grid.ColumnProperty] = 1 };
        if (row.Details.Checks is { } checks)
        {
            if (checks.FailingPolicies.Length > 0)
                text.Children.Add(Colored($"Failing policies: {string.Join(", ", checks.FailingPolicies)}", "Red"));
            foreach (var build in checks.FailingBuilds)
            {
                text.Children.Add(Colored($"Failing build: {build.Definition} {build.Number}", "Red"));
                side.Children.Add(Link($"Open build {build.Definition} {build.Number}", "Open build", $"build {build.Id}",
                    new Uri($"{Web}/_build/results?buildId={build.Id}"), opener));
            }
            if (checks.FailingPolicies.Length == 0 && checks.FailingBuilds.Length == 0)
                text.Children.Add(Colored(checks.Builds == 0 ? "No failing policies; no builds found." : "No failing policies or builds.", "Base04"));
            text.Children.Add(Colored($"Validation: {checks.Validation}", "Base04"));
        }
        if (row.Details.Error is { } error)
        {
            text.Children.Add(Colored(row.Details.IsStale ? $"Couldn't refresh checks; showing earlier ones. {error}"
                : $"Couldn't load checks. {error}", "Red"));
        }
        side.Children.Insert(0, Link($"Open insertion PR {row.Id}", "Open", $"insertion PR {row.Id}",
            new Uri($"{Web}/_git/VS/pullrequest/{row.Id}"), opener));
        var grid = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 10, Children = { text, side } };
        var border = new Border { Padding = new(12, 10), BorderThickness = new(0, 0, 0, 1), Child = grid };
        border.Bind(Border.BorderBrushProperty, border.GetResourceObservable("Line"));
        return border;
    }

    private static Button Link(string name, string content, string label, Uri url, IDiscoveryOpener? opener)
    {
        var button = new Button { Content = content, Classes = { "ghost" }, FontSize = 12, IsEnabled = opener is not null };
        AutomationProperties.SetName(button, name);
        button.Click += async (_, _) => await opener!.OpenInBrowserAsync("dev.azure.com", url, label);
        return button;
    }

    private static SelectableTextBlock Colored(string text, string color)
    {
        var block = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        block.Bind(TextBlock.ForegroundProperty, block.GetResourceObservable(color));
        return block;
    }
}
