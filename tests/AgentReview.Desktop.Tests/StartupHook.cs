using AgentReview.Desktop;

/// <summary>
/// Loaded into a separately started copy of the app through DOTNET_STARTUP_HOOKS, before its Main runs. It writes the
/// helper launcher the app chooses for itself, then exits so the app never starts its window. It does nothing unless
/// the report variable is set.
/// </summary>
internal static class StartupHook
{
    internal const string ReportVariable = "AGENTREVIEW_TEST_LAUNCHER_REPORT";

    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable(ReportVariable) is not { } report)
            return;
        var launcher = Program.HelperLauncher();
        File.WriteAllLines(report, launcher is null ? [] : [launcher.FileName, .. launcher.Arguments]);
        Environment.Exit(0);
    }
}
