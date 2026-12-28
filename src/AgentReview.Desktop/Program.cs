using System.Diagnostics.CodeAnalysis;
using AgentReview.Core.AzureDevOps;
using Avalonia;

namespace AgentReview.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (AzureCliHelper.IsInvocation(args))
            return AzureCliHelper.Run(args);
        AzureCliHelperLauncher.Default = HelperLauncher();
        return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }

    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "An empty location identifies a native or single-file app.")]
    internal static AzureCliHelperLauncher? HelperLauncher()
    {
        var app = typeof(Program).Assembly;
        return AzureCliHelperLauncher.For(Environment.ProcessPath, app.GetName().Name, app.Location, OperatingSystem.IsWindows());
    }
}
