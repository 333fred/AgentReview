using CopilotWorkspaces.Core.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class TextDocumentTests
{
    [TestMethod]
    public async Task IncrementalEditsKeepSnapshotsImmutableAndUndoDoesNotReviveStaleVersions()
    {
        var document = new VersionedDocument("first\nsecond");
        var original = document.CaptureSnapshot();
        DocumentEdit? edit = null;
        document.Changed += change => edit = change;
        document.Replace(6, 6, "replacement");
        Assert.IsNotNull(edit);
        Assert.AreEqual(6, edit.Offset);
        Assert.AreEqual("second", edit.RemovedText);
        Assert.AreEqual("replacement", edit.InsertedText);
        Assert.IsTrue(document.IsCurrent(edit.Snapshot));
        var firstEdit = edit;
        document.Undo();
        Assert.AreEqual("first\nsecond", document.Text);
        Assert.IsFalse(document.IsCurrent(original));
        document.Redo();
        Assert.AreEqual("first\nreplacement", document.Text);
        Assert.IsFalse(document.IsCurrent(firstEdit.Snapshot));
        Assert.AreEqual("first\nsecond", await Task.Run(() => original.Text.Text));
        Assert.AreEqual("first\nreplacement", firstEdit.Snapshot.Text.Text);
    }

    [TestMethod]
    public void RandomReplacementsAndLineLookupsMatchAFlatReference()
    {
        var random = new Random(48539);
        var expected = new string('a', 1023) + "\r\n" + new string('b', 2047) + "\nend";
        var snapshot = new TextSnapshot(expected);
        var saved = new List<(TextSnapshot Snapshot, string Text)>();
        string[] insertions = ["", "x", "\r", "\n", "\r\n", "a\r\nb\nc\rd", "😀e\u0301", new string('z', 1100)];
        for (var i = 0; i < 1200; i++)
        {
            var offset = random.Next(expected.Length + 1);
            var length = random.Next(Math.Min(1200, expected.Length - offset) + 1);
            var inserted = insertions[random.Next(insertions.Length)];
            if (i % 100 == 0)
            {
                saved.Add((snapshot, expected));
            }

            snapshot = snapshot.Replace(offset, length, inserted);
            expected = expected.Remove(offset, length).Insert(offset, inserted);
            Assert.AreEqual(expected, snapshot.Text, $"Edit {i}");
            VerifyLines(snapshot, expected);
        }

        foreach (var old in saved)
        {
            Assert.AreEqual(old.Text, old.Snapshot.Text);
        }
    }

    [TestMethod]
    public void CarriageReturnAndLineFeedRemainOneBreakAcrossLeafAndEditBoundaries()
    {
        var snapshot = new TextSnapshot(new string('a', 1023) + "\r\n" + new string('b', 1023));
        VerifyLines(snapshot, snapshot.Text);
        snapshot = snapshot.Replace(1024, 0, "X");
        VerifyLines(snapshot, snapshot.Text);
        Assert.AreEqual(3, snapshot.LineCount);
        snapshot = snapshot.Replace(1024, 1, "");
        Assert.AreEqual(2, snapshot.LineCount);
        VerifyLines(snapshot, snapshot.Text);
        Assert.AreEqual(1, snapshot.GetLineByOffset(1024).Number);
        Assert.AreEqual(2, snapshot.GetLineByOffset(1025).Number);
    }

    [TestMethod]
    public void RepeatedSmallEditsAndNewUndoBranchesKeepCorrectContent()
    {
        var document = new VersionedDocument("");
        for (var i = 0; i < 6000; i++)
        {
            document.Insert(document.TextLength, "x");
        }

        Assert.AreEqual(new string('x', 6000), document.Text);
        for (var i = 0; i < 3000; i++)
        {
            document.Undo();
        }

        document.Insert(1500, "middle");
        Assert.IsFalse(document.CanRedo);
        Assert.AreEqual(new string('x', 1500) + "middle" + new string('x', 1500), document.Text);
    }

    private static void VerifyLines(TextSnapshot snapshot, string text)
    {
        var expected = new List<DocumentLine>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('\r' or '\n'))
            {
                continue;
            }

            var delimiter = text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n' ? 2 : 1;
            expected.Add(new(expected.Count + 1, start, i - start, delimiter));
            i += delimiter - 1;
            start = i + 1;
        }

        expected.Add(new(expected.Count + 1, start, text.Length - start, 0));
        Assert.AreEqual(expected.Count, snapshot.LineCount);
        foreach (var line in expected)
        {
            Assert.AreEqual(line, snapshot.GetLineByNumber(line.Number));
            Assert.AreEqual(line, snapshot.GetLineByOffset(line.Offset));
            Assert.AreEqual(text.Substring(line.Offset, line.Length), snapshot.GetText(line.Offset, line.Length));
        }
    }
}
