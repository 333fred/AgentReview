namespace AgentReview.Desktop;

/// <summary>A built-in rail destination. Destinations aren't catalog workspaces and are never saved.</summary>
public interface IDiscoveryDestination
{
    string Name { get; }
    string Icon { get; }
    string Placeholder { get; }
}

internal sealed record DiscoveryDestination(string Name, string Icon, string Placeholder) : IDiscoveryDestination
{
    internal static readonly IDiscoveryDestination[] All =
    [
        new DiscoveryDestination("Notifications", "N", "Notifications will appear here."),
        new DiscoveryDestination("Insertions and flows", "I", "Insertions and flows will appear here."),
    ];
}
