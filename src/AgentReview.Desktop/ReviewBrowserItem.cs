using System.ComponentModel;
using Avalonia;
using Avalonia.Media;
using AgentReview.Desktop.Editor;

namespace AgentReview.Desktop;

/// <summary>A row in the review browser: the overview, a directory, or a file.</summary>
public sealed class ReviewBrowserItem : INotifyPropertyChanged
{
    private bool _isViewed;
    private bool _isDirty;

    private static readonly IBrush AddedBrush = Brush.Parse("#A3BE8C");
    private static readonly IBrush DeletedBrush = Brush.Parse("#BF616A");
    private static readonly IBrush ModifiedBrush = Brush.Parse("#EBCB8B");
    private static readonly IBrush RenamedBrush = Brush.Parse("#B48EAD");
    private static readonly IBrush MutedBrush = Brush.Parse("#65737E");

    private ReviewBrowserItem(string label, string path, DiffBlock? block, FileChange? change, bool isDirectory,
        string? originalPath = null)
    {
        Label = label;
        Path = path;
        Block = block;
        Change = change;
        IsDirectory = isDirectory;
        OriginalPath = originalPath;
    }

    public static ReviewBrowserItem Overview { get; } = new("Overview", "", null, null, false);

    public static ReviewBrowserItem ForChange(DiffBlock block, string path) => ForChanges([block], path);

    /// <summary>A file changed in several separately diffed iteration runs, shown as one stacked block per run.</summary>
    public static ReviewBrowserItem ForChanges(IReadOnlyList<DiffBlock> blocks, string path) => new(
        path, path, blocks[0], ReviewDiffPaths.Change(blocks[0]), false, ReviewDiffPaths.OriginalPath(blocks[0]))
    {
        Blocks = blocks,
    };

    public static ReviewBrowserItem ForFile(string path) => new(path, path, null, null, false);

    internal static ReviewBrowserItem ForDirectory(string path, string name, int depth, bool expanded) =>
        new(name, path, null, null, true) { Depth = depth, IsExpanded = expanded };

    /// <summary>The text shown in the browser: a file or directory name in the tree, or the root's title.</summary>
    public string Label { get; private set; }
    public string DisplayLabel => IsDirty ? $"{Label} [+]" : Label;

    internal bool IsDirty
    {
        get => _isDirty;
        set
        {
            if (_isDirty == value)
                return;
            _isDirty = value;
            PropertyChanged?.Invoke(this, new(nameof(DisplayLabel)));
        }
    }

    public string Path { get; }
    public DiffBlock? Block { get; }

    /// <summary>The diff blocks shown for this file: one per iteration run, or none.</summary>
    public IReadOnlyList<DiffBlock> Blocks { get; private init; } = [];

    /// <summary>The kind of change, or null for the overview, directories, and unchanged files.</summary>
    public FileChange? Change { get; }
    public string? OriginalPath { get; }
    public bool IsDirectory { get; }
    public bool IsExpanded { get; private set; }
    public bool IsOverview => ReferenceEquals(this, Overview);
    public int Depth { get; private set; }
    public Thickness Indent => new(Depth * 14, 0, 0, 0);
    public double ChevronAngle => IsExpanded ? 90 : 0;

    public string Marker => IsDirectory ? "" : Change switch
    {
        FileChange.Added => "A",
        FileChange.Deleted => "D",
        FileChange.Renamed => "R",
        FileChange.Copied => "C",
        FileChange.Modified => "M",
        _ => "",
    };

    public IBrush MarkerBrush => Change switch
    {
        FileChange.Added => AddedBrush,
        FileChange.Deleted => DeletedBrush,
        FileChange.Renamed or FileChange.Copied => RenamedBrush,
        FileChange.Modified => ModifiedBrush,
        _ => MutedBrush,
    };

    public bool IsDimmed => Change is null && !IsDirectory && !IsOverview;
    public double LabelOpacity => IsViewed ? 0.55 : IsDimmed ? 0.75 : 1;

    /// <summary>Whether the reviewer marked this file viewed, or every changed file under this directory.</summary>
    public bool IsViewed
    {
        get => _isViewed;
        set
        {
            if (_isViewed != value)
            {
                _isViewed = value;
                PropertyChanged?.Invoke(this, new(nameof(IsViewed)));
                PropertyChanged?.Invoke(this, new(nameof(LabelOpacity)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string ToolTip => IsDirectory ? Path + "/" : Change switch
    {
        FileChange.Renamed => $"{Path} (renamed from {OriginalPath})",
        FileChange.Copied => $"{Path} (copied from {OriginalPath})",
        FileChange.Added => $"{Path} (added)",
        FileChange.Deleted => $"{Path} (deleted)",
        FileChange.Modified => $"{Path} (modified)",
        _ => Path,
    };

    /// <summary>Places a file row in the tree under its directory.</summary>
    internal ReviewBrowserItem InTree(string name, int depth)
    {
        Label = name;
        Depth = depth;
        return this;
    }

    public override string ToString() => Path.Length == 0 ? Label : Path;
}
