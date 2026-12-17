using System.Globalization;

namespace CopilotWorkspaces.Core;

/// <summary>
/// The app's output channels, as in an editor's Output panel: each part of the app, such as a language server or
/// Tree-sitter, writes to its own named channel, and the user picks which one to read.
/// </summary>
public sealed class OutputChannels
{
    private readonly Lock _gate = new();
    private readonly List<OutputChannel> _channels = [];

    /// <summary>The channels the whole app writes to.</summary>
    public static OutputChannels Shared { get; } = new();

    /// <summary>Raised on the writing thread when a channel is first written to.</summary>
    public event Action<OutputChannel>? ChannelAdded;

    public IReadOnlyList<OutputChannel> Channels
    {
        get
        {
            lock (_gate)
                return [.. _channels];
        }
    }

    /// <summary>The channel named <paramref name="name"/>, created on first use.</summary>
    public OutputChannel Get(string name)
    {
        OutputChannel channel;
        lock (_gate)
        {
            if (_channels.Find(existing => existing.Name == name) is { } existing)
                return existing;
            channel = new OutputChannel(name);
            _channels.Add(channel);
        }

        ChannelAdded?.Invoke(channel);
        return channel;
    }
}

/// <summary>One channel's recent lines; the oldest are dropped past <see cref="MaximumLines"/>.</summary>
public sealed class OutputChannel(string name)
{
    public const int MaximumLines = 5000;

    private readonly Lock _gate = new();
    private readonly Queue<string> _lines = new();

    public string Name { get; } = name;

    /// <summary>Raised on the writing thread after lines are added or the channel is cleared.</summary>
    public event Action<OutputChannel>? Changed;

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (_gate)
                return [.. _lines];
        }
    }

    /// <summary>Adds a message, one timestamped line per line of text.</summary>
    public void Write(string message)
    {
        var stamp = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        lock (_gate)
        {
            foreach (var line in message.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n'))
            {
                _lines.Enqueue($"{stamp} {line}");
                if (_lines.Count > MaximumLines)
                    _lines.Dequeue();
            }
        }

        Changed?.Invoke(this);
    }

    public void Clear()
    {
        lock (_gate)
            _lines.Clear();
        Changed?.Invoke(this);
    }
}
