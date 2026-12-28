using AgentReview.Core.AzureDevOps;
using Avalonia;

namespace AgentReview.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args) => AzureCliHelper.IsInvocation(args)
        ? AzureCliHelper.Run(args)
        : AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}
