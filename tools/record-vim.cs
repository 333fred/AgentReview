#:property PublishAot=false
// Records what Neovim does for each case in the Vim cases file, rewriting each case's expected result.
// Usage: dotnet run tools/record-vim.cs [cases-file]
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

var path = args.Length > 0 ? args[0] : Path.Combine("tests", "CopilotWorkspaces.Core.Tests", "Editing", "VimCases.txt");
var raw = File.ReadAllText(path);
var source = raw.Replace("\r\n", "\n", StringComparison.Ordinal);
var newline = raw.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

var work = Path.Combine(Path.GetTempPath(), "record-vim-" + Environment.ProcessId);
Directory.CreateDirectory(work);
var script = Path.Combine(work, "case.lua");
File.WriteAllText(script, Recorder.Lua);

var header = new List<string>();
var cases = new List<Case>();
Case? current = null;
var inResult = false;
foreach (var line in source.TrimEnd('\n').Split('\n'))
{
    if (line.StartsWith("=== ", StringComparison.Ordinal))
    {
        current = new Case(line[4..]);
        cases.Add(current);
        inResult = false;
    }
    else if (current is null)
        header.Add(line);
    else if (line.StartsWith("keys: ", StringComparison.Ordinal))
        current.Keys = line[6..];
    else if (line.StartsWith("---", StringComparison.Ordinal))
        inResult = true;
    else if (line.StartsWith('|') && !inResult)
        current.Before.Add(line[1..]);
}

var failures = 0;
await Parallel.ForEachAsync(cases, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, async (c, token) =>
{
    try
    {
        c.Result = await Recorder.RecordAsync(c, work, script, newline, token);
    }
    catch (Exception e)
    {
        Interlocked.Increment(ref failures);
        Console.Error.WriteLine($"{c.Name}: {e.Message}");
    }
});

var output = new StringBuilder();
foreach (var line in header)
    output.Append(line).Append(newline);
foreach (var c in cases)
{
    output.Append("=== ").Append(c.Name).Append(newline);
    output.Append("keys: ").Append(c.Keys).Append(newline);
    foreach (var line in c.Before)
        output.Append('|').Append(line).Append(newline);
    output.Append(c.Result).Append(newline);
}

File.WriteAllText(path, output.ToString().TrimEnd() + newline);
Directory.Delete(work, recursive: true);
Console.WriteLine($"Recorded {cases.Count - failures} of {cases.Count} cases.");
return failures == 0 ? 0 : 1;

sealed class Case(string name)
{
    public string Name { get; } = name;
    public string Keys { get; set; } = "";
    public List<string> Before { get; } = [];
    public string? Result { get; set; }
}

static class Recorder
{
    const char Cursor = '█';
    const char Anchor = '◆';

    static readonly JsonSerializerOptions JsonOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static async Task<string> RecordAsync(Case c, string work, string script, string newline, CancellationToken token)
    {
        var lines = new List<string>();
        int row = 0, column = 0;
        for (var i = 0; i < c.Before.Count; i++)
        {
            var line = c.Before[i];
            var at = line.IndexOf(Cursor, StringComparison.Ordinal);
            if (at >= 0)
            {
                (row, column) = (i, at);
                line = line.Remove(at, 1);
            }

            lines.Add(line);
        }

        var input = Path.Combine(work, Guid.NewGuid().ToString("N") + ".json");
        var resultPath = input + ".out";
        File.WriteAllText(input, new JsonObject
        {
            ["lines"] = new JsonArray(lines.Select(l => (JsonNode)l).ToArray()),
            ["row"] = row,
            ["col"] = column,
            ["keys"] = c.Keys,
        }.ToJsonString());

        var start = new ProcessStartInfo("nvim") { RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true };
        foreach (var argument in new[] { "--clean", "--headless", "-n", "-i", "NONE", "-c", "luafile " + script.Replace('\\', '/') })
            start.ArgumentList.Add(argument);
        start.Environment["VIM_CASE_IN"] = input;
        start.Environment["VIM_CASE_OUT"] = resultPath;
        using var process = Process.Start(start)!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Neovim didn't finish; the keys probably left it waiting for input.");
        }

        if (!File.Exists(resultPath))
            throw new InvalidOperationException("Neovim wrote no result: " + await process.StandardError.ReadToEndAsync(token));

        var json = JsonNode.Parse(File.ReadAllText(resultPath))!;
        var mode = json["mode"]!.GetValue<string>();
        var after = json["lines"]!.AsArray().Select(l => l!.GetValue<string>()).ToList();
        var cursor = (json["row"]!.GetValue<int>(), json["col"]!.GetValue<int>());
        (int, int)? anchor = mode is "v" or "V" ? (json["arow"]!.GetValue<int>(), json["acol"]!.GetValue<int>()) : null;
        var register = json["reg"]!.GetValue<string>();
        var registerType = json["regtype"]!.GetValue<string>() is "V" ? "V" : "v";

        var result = new StringBuilder();
        result.Append("--- ").Append(mode).Append(' ').Append(registerType).Append(' ')
            .Append(JsonSerializer.Serialize(register, JsonOptions)).Append(newline);
        foreach (var line in Render(after, cursor, anchor))
            result.Append('|').Append(line).Append(newline);
        return result.ToString();
    }

    static IEnumerable<string> Render(List<string> lines, (int Row, int Column) cursor, (int Row, int Column)? anchor)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var marks = new List<(int Column, char Mark)>();
            if (i == cursor.Row)
                marks.Add((Math.Min(cursor.Column, line.Length), Cursor));
            if (anchor is { } a && a.Row == i && a != cursor)
                marks.Add((Math.Min(a.Column, line.Length), Anchor));
            foreach (var (column, mark) in marks.OrderByDescending(m => m.Column))
                line = line.Insert(column, mark.ToString());
            yield return line;
        }
    }

    public const string Lua = """
        local input = vim.json.decode(table.concat(vim.fn.readfile(os.getenv('VIM_CASE_IN')), '\n'))
        vim.o.shiftwidth = 4
        vim.o.tabstop = 4
        vim.o.softtabstop = 4
        vim.o.expandtab = true
        vim.o.hlsearch = false
        vim.o.incsearch = false
        vim.o.clipboard = ''
        vim.o.undolevels = -1
        vim.api.nvim_buf_set_lines(0, 0, -1, false, input.lines)
        vim.o.undolevels = 1000
        vim.bo.modified = false
        local first = input.lines[input.row + 1] or ''
        vim.api.nvim_win_set_cursor(0, { input.row + 1, vim.str_byteindex(first, 'utf-16', input.col, false) })
        vim.api.nvim_feedkeys(vim.api.nvim_replace_termcodes(input.keys, true, true, true), 'xt!', false)
        local lines = vim.api.nvim_buf_get_lines(0, 0, -1, false)
        local function u16(row, byte)
          local line = lines[row] or ''
          return vim.str_utfindex(line, 'utf-16', math.min(math.max(byte, 0), #line), false)
        end
        local cursor = vim.api.nvim_win_get_cursor(0)
        local anchor = vim.fn.getpos('v')
        local result = {
          mode = vim.api.nvim_get_mode().mode,
          lines = lines,
          row = cursor[1] - 1,
          col = u16(cursor[1], cursor[2]),
          arow = anchor[2] - 1,
          acol = u16(anchor[2], anchor[3] - 1),
          reg = vim.fn.getreg('"'),
          regtype = vim.fn.getregtype('"'),
        }
        vim.fn.writefile({ vim.json.encode(result) }, os.getenv('VIM_CASE_OUT'))
        vim.cmd('qa!')
        """;
}
