using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class OutputChannelTests
{
    [TestMethod]
    public void WritesALinePerLineAndDropsTheOldestPastTheLimit()
    {
        var channels = new OutputChannels();
        var added = new List<string>();
        channels.ChannelAdded += channel => added.Add(channel.Name);
        var channel = channels.Get("Git");
        Assert.AreSame(channel, channels.Get("Git"));
        CollectionAssert.AreEqual(new[] { "Git" }, added);

        var changes = 0;
        channel.Changed += _ => changes++;
        channel.Write("first\r\nsecond\n");
        Assert.HasCount(2, channel.Lines);
        Assert.EndsWith(" first", channel.Lines[0]);
        Assert.EndsWith(" second", channel.Lines[1]);

        for (var i = 0; i < OutputChannel.MaximumLines; i++)
            channel.Write($"line {i}");
        Assert.HasCount(OutputChannel.MaximumLines, channel.Lines);
        Assert.EndsWith(" line 0", channel.Lines[0]);

        channel.Clear();
        Assert.IsEmpty(channel.Lines);
        Assert.AreEqual(OutputChannel.MaximumLines + 2, changes);
    }
}
