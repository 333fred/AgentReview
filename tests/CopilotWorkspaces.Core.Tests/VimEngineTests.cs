using System.Text;
using System.Text.Json;
using CopilotWorkspaces.Core.Editing;
using CopilotWorkspaces.Core.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CopilotWorkspaces.Core.Tests;

/// <summary>Replays the cases recorded from Neovim by tools/record-vim.cs against <see cref="VimEngine"/>.</summary>
[TestClass]
public sealed class VimEngineTests
{
    private const char CursorMark = '█';
    private const char AnchorMark = '◆';

    public static IEnumerable<object[]> Cases => LoadCases().Select(c => new object[] { c.Name });

    public static string CaseName(System.Reflection.MethodInfo _, object[] data) => (string)data[0];

    [TestMethod]
    [DynamicData(nameof(Cases), DynamicDataDisplayName = nameof(CaseName))]
    public void MatchesNeovim(string name)
    {
        var c = LoadCases().Single(c => c.Name == name);
        Assert.IsNotNull(c.Expected, "The case has no recorded result; run tools/record-vim.cs.");
        Assert.AreEqual(c.Expected, Run(c), $"keys: {c.Keys}");
    }

    [TestMethod]
    public void ReadOnlyBuffersRefuseEditsButStillMoveAndYank()
    {
        var host = new TestHost();
        var engine = new VimEngine(new VimDocumentBuffer(new VersionedDocument("foo bar"), isReadOnly: true), host);
        Feed(engine, "wdwyiw");
        Assert.AreEqual(new VimPosition(0, 4), engine.Cursor);
        Assert.AreEqual("foo bar", ((VimDocumentBuffer)engine.Buffer).Document.Text);
        Assert.AreEqual("bar", engine.GetRegister('"').Text);
        Assert.IsTrue(host.Messages.Count > 0);
    }

    [TestMethod]
    public void CtrlBackspaceDeletesTheWordBeforeTheCursor()
    {
        var engine = new VimEngine(new VimDocumentBuffer(new VersionedDocument("")), new TestHost());
        Feed(engine, "ifoo bar.baz<C-BS>");
        Assert.AreEqual("foo bar.", ((VimDocumentBuffer)engine.Buffer).Document.Text);
        Feed(engine, "<C-BS><C-BS>");
        Assert.AreEqual("foo ", ((VimDocumentBuffer)engine.Buffer).Document.Text);
        Feed(engine, "<Esc>/abc def<C-BS>");
        Assert.AreEqual("/abc ", engine.CommandLine);
    }

    [TestMethod]
    public void CommandLineHandsUnknownCommandsToTheHost()
    {
        var host = new TestHost();
        var engine = new VimEngine(new VimDocumentBuffer(new VersionedDocument("abc")), host,
            new VimOptions { SemicolonOpensCommandLine = true });
        Feed(engine, ";w");
        Assert.AreEqual(":w", engine.CommandLine);
        Feed(engine, "<CR>:wq!<CR>:frob<CR>");
        CollectionAssert.AreEqual(new[] { new VimCommand("write", false, ""), new VimCommand("wq", true, "") }, host.Commands);
        Assert.AreEqual("Not an editor command: frob", host.Messages[^1]);

        // Up recalls earlier commands that start with what's typed.
        Feed(engine, ":w<Up>");
        Assert.AreEqual(":wq!", engine.CommandLine);
        Feed(engine, "<Up>");
        Assert.AreEqual(":w", engine.CommandLine);
        Feed(engine, "<Esc>");
        Assert.IsNull(engine.CommandLine);
    }

    [TestMethod]
    public void CommandLineRejectsWhatItCantDoSafely()
    {
        var host = new TestHost();
        var document = new VersionedDocument("a\nb\nc\nx");
        var engine = new VimEngine(new VimDocumentBuffer(document), host);
        engine.ExecuteCommandLine("2147483648");
        Assert.AreEqual("Invalid range.", host.Messages[^1]);
        engine.ExecuteCommandLine("3d 2147483647");
        Assert.AreEqual("a\nb", document.Text, "A huge count deletes to the end.");

        engine.ExecuteCommandLine("1,2w");
        engine.ExecuteCommandLine("g/a/w");
        Assert.IsEmpty(host.Commands, "Writes act on the whole text, never a range or a :global line.");

        engine.ExecuteCommandLine("g/a/normal u");
        Assert.AreEqual("Undo isn't available inside :global or :normal.", host.Messages[^1]);
        Assert.AreEqual("a\nb", document.Text);
    }

    [TestMethod]
    public void SetChangesOptions()
    {
        var host = new TestHost();
        var engine = new VimEngine(new VimDocumentBuffer(new VersionedDocument("Abc")), host);
        engine.ExecuteCommandLine("set ic sw=2 noet");
        Assert.IsTrue(engine.Options.IgnoreCase);
        Assert.AreEqual(2, engine.Options.ShiftWidth);
        Assert.IsFalse(engine.Options.ExpandTab);
        engine.ExecuteCommandLine("set invic ts?");
        Assert.IsFalse(engine.Options.IgnoreCase);
        Assert.AreEqual("tabstop=4", host.Messages[^1]);
        engine.ExecuteCommandLine("set bogus");
        Assert.AreEqual("Unknown option: bogus", host.Messages[^1]);
    }

    [TestMethod]
    public void ReadOnlyBuffersRefuseSubstitutesButCountMatches()
    {
        var host = new TestHost();
        var engine = new VimEngine(new VimDocumentBuffer(new VersionedDocument("aa\na"), isReadOnly: true), host);
        engine.ExecuteCommandLine("%s/a/b/g");
        Assert.AreEqual("aa\na", ((VimDocumentBuffer)engine.Buffer).Document.Text);
        Assert.AreEqual("This text is read-only.", host.Messages[^1]);
        engine.ExecuteCommandLine("%s/a//gn");
        Assert.AreEqual("3 matches on 2 lines", host.Messages[^1]);
    }

    [TestMethod]
    public void ClipboardRegistersUseTheHost()
    {
        var host = new TestHost { Clipboard = "pasted" };
        var engine = new VimEngine(new VimDocumentBuffer(new VersionedDocument("foo")), host);
        Feed(engine, "\"+yiw$\"+p");
        Assert.AreEqual("foo", host.Written);
        Assert.AreEqual("foopasted", ((VimDocumentBuffer)engine.Buffer).Document.Text);
    }

    [TestMethod]
    public void CrLfDocumentsKeepTheirLineBreaks()
    {
        var document = new VersionedDocument("a\r\nb");
        var engine = new VimEngine(new VimDocumentBuffer(document), new TestHost());
        Feed(engine, "ox<Esc>yyp");
        Assert.AreEqual("a\r\nx\r\nx\r\nb", document.Text);
    }

    [TestMethod]
    public void HostEditsDuringInsertUndoSeparately()
    {
        var document = new VersionedDocument("");
        var engine = new VimEngine(new VimDocumentBuffer(document), new TestHost());
        Feed(engine, "i");
        engine.InsertText("ab");
        engine.EditAsSeparateStep(() =>
        {
            document.Replace(2, 0, "X");
            engine.Cursor = new(0, 3);
        });
        engine.InsertText("c");
        Feed(engine, "<Esc>u");
        Assert.AreEqual("abX", document.Text);
        Feed(engine, "u");
        Assert.AreEqual("ab", document.Text);
        Feed(engine, "u");
        Assert.AreEqual("", document.Text);
    }
    [TestMethod]
    public void UnnamedPlusYanksToAndPutsFromTheClipboard()
    {
        var host = new TestHost();
        var document = new VersionedDocument("one\ntwo");
        var engine = new VimEngine(new VimDocumentBuffer(document), host, new VimOptions { UseSystemClipboard = true });
        Feed(engine, "yy");
        Assert.AreEqual("one\n", host.Written);

        host.Clipboard = host.Written;
        Feed(engine, "jp");
        Assert.AreEqual("one\ntwo\none", document.Text, "The engine's own linewise yank pastes as lines.");

        host.Clipboard = "X";
        Feed(engine, "P");
        Assert.AreEqual("one\ntwo\nXone", document.Text, "Text copied elsewhere pastes from the clipboard.");
    }
    [TestMethod]
    public void ReadOnlyBuffersRefuseUndoAndInsert()
    {
        var document = new VersionedDocument("abc");
        var buffer = new VimDocumentBuffer(document);
        var engine = new VimEngine(buffer, new TestHost());
        Feed(engine, "x");
        buffer.IsReadOnly = true;
        Feed(engine, "u");
        Assert.AreEqual("bc", document.Text);

        buffer.IsReadOnly = false;
        Feed(engine, "i");
        buffer.IsReadOnly = true;
        Feed(engine, "X<BS>");
        Assert.AreEqual("bc", document.Text);
    }

    [TestMethod]
    public void LateClipboardAnswersAreIgnoredAfterCancel()
    {
        var host = new TestHost { Deferred = true };
        var document = new VersionedDocument("abc");
        var engine = new VimEngine(new VimDocumentBuffer(document), host);
        Feed(engine, "\"+p");
        Assert.IsTrue(engine.IsPending);
        Feed(engine, "<Esc>");
        Assert.IsFalse(engine.IsPending);
        host.Answer!("X");
        Assert.AreEqual("abc", document.Text);
    }

    [TestMethod]
    public void ClipboardLineBreaksArentDoubledInCrLfDocuments()
    {
        var document = new VersionedDocument("a\r\nb");
        var engine = new VimEngine(new VimDocumentBuffer(document), new TestHost { Clipboard = "x\r\ny" });
        Feed(engine, "i<C-r>+<Esc>");
        Assert.AreEqual("x\r\nya\r\nb", document.Text);
    }

    [TestMethod]
    public void ResetClosesTheInsertUndoStep()
    {
        var document = new VersionedDocument("abc");
        var engine = new VimEngine(new VimDocumentBuffer(document), new TestHost());
        Feed(engine, "iX");
        engine.Reset();
        Assert.AreEqual(VimMode.Normal, engine.Mode);
        var next = new VimEngine(new VimDocumentBuffer(document), new TestHost());
        Feed(next, "xu");
        Assert.AreEqual("Xabc", document.Text);
    }

    [TestMethod]
    public void UndoingAnOutsideEditKeepsTheCursorInTheText()
    {
        var document = new VersionedDocument("abc");
        var engine = new VimEngine(new VimDocumentBuffer(document), new TestHost());
        document.Insert(3, "\nx");
        engine.Cursor = new(1, 0);
        Feed(engine, "uw");
        Assert.AreEqual("abc", document.Text);
        Assert.AreEqual(0, engine.Cursor.Line);
    }

    [TestMethod]
    public void FormatOperatorHandsWholeLinesToTheHost()
    {
        var host = new TestHost();
        var engine = new VimEngine(new VimDocumentBuffer(new VersionedDocument("a\n  b\nc\nd")), host);
        Feed(engine, "gqj");
        Feed(engine, "Gkgqq");
        Feed(engine, "ggVjjgq");
        CollectionAssert.AreEqual(new[] { (0, 1), (2, 2), (0, 2) }, host.Formatted);
        Assert.AreEqual(new VimPosition(2, 0), engine.Cursor);
        Assert.AreEqual(VimMode.Normal, engine.Mode);

        host.CanFormat = false;
        Feed(engine, "gqq");
        Assert.AreEqual("Nothing formats this text.", host.Messages[^1]);
    }

    private static string Run(VimCase c)
    {
        var lines = new List<string>();
        var cursor = new VimPosition(0, 0);
        for (var i = 0; i < c.Before.Count; i++)
        {
            var line = c.Before[i];
            var at = line.IndexOf(CursorMark, StringComparison.Ordinal);
            if (at >= 0)
            {
                cursor = new(i, at);
                line = line.Remove(at, 1);
            }

            lines.Add(line);
        }

        var buffer = new VimDocumentBuffer(new VersionedDocument(string.Join('\n', lines)));
        var engine = new VimEngine(buffer, new TestHost()) { Cursor = cursor };
        Feed(engine, c.Keys);

        var register = engine.GetRegister('"');
        var mode = engine.Mode switch
        {
            VimMode.Normal => "n",
            VimMode.Insert => "i",
            VimMode.Visual => "v",
            VimMode.VisualLine => "V",
            VimMode.Replace => "R",
            _ => engine.Mode.ToString(),
        };
        var result = new StringBuilder();
        result.Append(mode).Append(' ').Append(register.Kind == VimRegisterKind.Linewise ? 'V' : 'v').Append(' ')
            .Append(JsonSerializer.Serialize(register.Text, JsonOptions)).Append('\n');
        var after = Enumerable.Range(0, buffer.LineCount).Select(buffer.GetLine).ToList();
        VimPosition? anchor = engine.IsVisual && engine.Anchor != engine.Cursor ? engine.Anchor : null;
        for (var i = 0; i < after.Count; i++)
        {
            var line = after[i];
            var marks = new List<(int Column, char Mark)>();
            if (i == engine.Cursor.Line)
                marks.Add((Math.Min(engine.Cursor.Column, line.Length), CursorMark));
            if (anchor is { } a && a.Line == i)
                marks.Add((Math.Min(a.Column, line.Length), AnchorMark));
            foreach (var (column, mark) in marks.OrderByDescending(m => m.Column))
                line = line.Insert(column, mark.ToString());
            result.Append('|').Append(line).Append('\n');
        }

        return result.ToString();
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static void Feed(VimEngine engine, string keys)
    {
        foreach (var key in Tokenize(keys))
        {
            if (engine.Handle(key))
                continue;
            var text = key switch
            {
                "<Space>" => " ",
                "<lt>" => "<",
                _ => key.Length == 1 || !key.StartsWith('<') ? key : null,
            };
            if (text is not null)
                engine.InsertText(text);
        }
    }

    private static IEnumerable<string> Tokenize(string keys)
    {
        for (var i = 0; i < keys.Length; i++)
        {
            if (keys[i] == '<')
            {
                var end = keys.IndexOf('>', i + 1);
                if (end > i + 1)
                {
                    var token = keys[i..(end + 1)];
                    yield return token switch
                    {
                        "<esc>" => "<Esc>",
                        "<cr>" => "<CR>",
                        _ => token,
                    };
                    i = end;
                    continue;
                }
            }

            yield return keys[i] == ' ' ? "<Space>" : keys[i].ToString();
        }
    }

    private static List<VimCase> LoadCases()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Editing", "VimCases.txt");
        var cases = new List<VimCase>();
        VimCase? current = null;
        StringBuilder? expected = null;
        foreach (var line in File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line.StartsWith("=== ", StringComparison.Ordinal))
            {
                Finish();
                current = new VimCase(line[4..]);
                expected = null;
            }
            else if (current is null)
                continue;
            else if (line.StartsWith("keys: ", StringComparison.Ordinal))
                current.Keys = line[6..];
            else if (line.StartsWith("--- ", StringComparison.Ordinal))
                expected = new StringBuilder(line[4..]).Append('\n');
            else if (line.StartsWith('|'))
            {
                if (expected is null)
                    current.Before.Add(line[1..]);
                else
                    expected.Append(line).Append('\n');
            }
        }

        Finish();
        return cases;

        void Finish()
        {
            if (current is null)
                return;
            current.Expected = expected?.ToString();
            cases.Add(current);
        }
    }

    private sealed class VimCase(string name)
    {
        public string Name { get; } = name;
        public string Keys { get; set; } = "";
        public List<string> Before { get; } = [];
        public string? Expected { get; set; }
    }

    private sealed class TestHost : IVimHost
    {
        public string? Clipboard { get; set; }
        public string? Written { get; private set; }
        public List<string> Messages { get; } = [];
        public bool Deferred { get; set; }
        public Action<string?>? Answer { get; private set; }

        public void SetClipboard(string text, bool linewise) => Written = text;

        public void ReadClipboard(Action<string?> received)
        {
            if (Deferred)
                Answer = received;
            else
                received(Clipboard);
        }

        public void ShowMessage(string message) => Messages.Add(message);

        public List<VimCommand> Commands { get; } = [];
        public List<(int First, int Last)> Formatted { get; } = [];
        public bool CanFormat { get; set; } = true;

        public bool FormatLines(int first, int last)
        {
            if (CanFormat)
                Formatted.Add((first, last));
            return CanFormat;
        }

        public bool RunCommand(VimCommand command)
        {
            if (command.Name is not ("write" or "wq"))
                return false;
            Commands.Add(command);
            return true;
        }
    }
}
