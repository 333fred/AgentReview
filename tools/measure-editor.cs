#:project ../src/CopilotWorkspaces.Desktop/CopilotWorkspaces.Desktop.csproj
#:package Avalonia.Headless@12.2.1
#:property PublishAot=false
// Measures the editor's performance gate: time from a key press to a rendered frame, and allocation per motion, on a
// 10k-line editable file and a 50k-line diff. Usage: dotnet run -c Release tools/measure-editor.cs
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using CopilotWorkspaces.Core;
using CopilotWorkspaces.Desktop;
using CopilotWorkspaces.Desktop.Editor;

var root = Directory.CreateTempSubdirectory("measure-editor-").FullName;
var lines = Enumerable.Range(0, 10_000).Select(i =>
    $"    public int Member{i}(int value) => value * {i} + Helper(value, \"text {i}\"); // comment {i}");
File.WriteAllText(Path.Combine(root, "Large.cs"), string.Join('\n', lines) + "\n");
var file = await LocalTextFile.LoadAsync(root, "Large.cs", 64 * 1024 * 1024, CancellationToken.None);
Directory.Delete(root, recursive: true);
Console.WriteLine("Measuring…");

using var session = HeadlessUnitTestSession.StartNew(typeof(Bootstrap));
await session.Dispatch(() =>
{
    {
        var code = new CodeBlock(file);

        var diffLines = new List<ProjectedDiffLine>(50_000);
        for (var i = 0; i < 50_000; i++)
        {
            var changed = i % 7 == 0;
            var text = $"    var item{i} = Compute(item{i - 1}, {i}); // line {i}";
            diffLines.Add(new(changed ? text.Replace("Compute", "Calculate") : text, text, i + 1, i + 1,
                changed ? DiffKind.Removed : DiffKind.Context, changed ? DiffKind.Added : DiffKind.Context));
        }

        var diff = new DiffBlock("Large.cs", diffLines);

        Measure("10k-line file: j", code, Repeat([Key.J], 400));
        Measure("10k-line file: w", code, Repeat([Key.W], 400));
        Measure("10k-line file: Ctrl+D/Ctrl+U", code, Repeat([(Key.D, RawInputModifiers.Control), (Key.U, RawInputModifiers.Control)], 100));
        Measure("10k-line file: typing", code, [(Key.I, RawInputModifiers.None)], typing: "abcdefghij".PadRight(400, 'x'));
        Measure("10k-line file: x then u", code, Repeat([(Key.X, RawInputModifiers.None), (Key.U, RawInputModifiers.None)], 200));
        Measure("50k-line diff: j", diff, Repeat([Key.J], 400));
        Measure("50k-line diff: Ctrl+D/Ctrl+U", diff, Repeat([(Key.D, RawInputModifiers.Control), (Key.U, RawInputModifiers.Control)], 100));
    }
}, CancellationToken.None);
// Disposing the headless session doesn't return once a Skia-rendered window has closed.
Environment.Exit(0);

static (Key, RawInputModifiers)[] Repeat(IEnumerable<object> keys, int count) =>
    [.. Enumerable.Repeat(keys.Select(key => key is Key plain ? (plain, RawInputModifiers.None) : ((Key, RawInputModifiers))key), count).SelectMany(x => x)];

static void Measure(string name, SurfaceBlock block, (Key Key, RawInputModifiers Modifiers)[] keys, string? typing = null)
{
    var surface = new DocumentSurface();
    surface.SetBlocks([block]);
    var window = new Window { Width = 1200, Height = 800, Content = new ScrollViewer { Content = surface } };
    window.Show();
    Pump();
    surface.Focus();
    Pump();

    var times = new List<double>();
    var handling = new List<double>();
    long allocated = 0;
    // Raising the events on the surface runs key handling without the headless window rendering a frame, so the two
    // can be timed apart.
    var steps = keys.Select(key => (Action)(() => surface.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = key.Key,
            KeyModifiers = (KeyModifiers)(int)key.Modifiers,
            KeySymbol = key.Modifiers == RawInputModifiers.None ? key.Key.ToString().ToLowerInvariant() : null,
            Source = surface,
        })))
        .Concat((typing ?? "").Select(c => (Action)(() => surface.RaiseEvent(
            new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = c.ToString(), Source = surface }))))
        .ToList();
    // Warm up, then measure the same steps again.
    foreach (var step in steps.Take(Math.Min(50, steps.Count)))
    {
        step();
        Pump();
    }

    foreach (var step in steps)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        step();
        handling.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        allocated += GC.GetAllocatedBytesForCurrentThread() - before;
        Pump();
        times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    window.KeyPress(Key.Escape, RawInputModifiers.None, default, null);
    window.Close();
    times.Sort();
    handling.Sort();
    Console.WriteLine($"{name,-30} frame p50 {Percentile(times, 0.50),6:F2} p99 {Percentile(times, 0.99),6:F2} ms" +
        $"  key p50 {Percentile(handling, 0.50),6:F2} p99 {Percentile(handling, 0.99),6:F2} ms  {allocated / steps.Count / 1024.0,7:F1} KB/key");

    static double Percentile(List<double> values, double p) => values[Math.Min(values.Count - 1, (int)Math.Ceiling(p * values.Count) - 1)];
}

static void Pump()
{
    Dispatcher.UIThread.RunJobs();
    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    Dispatcher.UIThread.RunJobs();
}

internal sealed class Bootstrap
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
