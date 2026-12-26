namespace AgentReview.Desktop;

public interface IRailEntry
{
    string Name { get; }
    string Icon { get; }
}

internal interface IDiscoveryDestination : IRailEntry
{
    string Placeholder { get; }
}

internal sealed record DiscoveryDestination(string Name, string Icon, string Placeholder) : IDiscoveryDestination
{
    internal static readonly IDiscoveryDestination[] All =
    [
        new DiscoveryDestination("Notifications", "N", "Notifications will appear here."),
        new DiscoveryDestination("Insertions", "I", "Insertions will appear here."),
    ];
}
