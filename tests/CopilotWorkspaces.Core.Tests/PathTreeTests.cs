using CopilotWorkspaces.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class PathTreeTests
{
    private static readonly string[] Paths = ["src/Tools/Insertion/CoreXT.cs", "src/app.cs", "README.md", "src/Tools/Insertion/Props.cs"];

    [TestMethod]
    public void DirectoriesComeFirstAndSingleChildChainsMerge()
    {
        var rows = PathTree.Flatten(Paths, new HashSet<string>());
        CollectionAssert.AreEqual(new[]
        {
            (0, "src", true), (1, "Tools/Insertion", true), (2, "CoreXT.cs", false), (2, "Props.cs", false),
            (1, "app.cs", false), (0, "README.md", false),
        }, rows.Select(row => (row.Depth, row.Name, row.IsDirectory)).ToArray());
        Assert.AreEqual("src/Tools/Insertion", rows[1].Path);
        CollectionAssert.AreEqual(new[] { 0, 3, 1, 2 }, rows.Where(row => !row.IsDirectory).Select(row => row.Item).ToArray());
    }

    [TestMethod]
    public void CollapsedDirectoriesHideDescendantsUnlessExpandingAll()
    {
        var collapsed = new HashSet<string> { "src/Tools/Insertion" };
        CollectionAssert.AreEqual(new[] { "src", "Tools/Insertion", "app.cs", "README.md" },
            PathTree.Flatten(Paths, collapsed).Select(row => row.Name).ToArray());
        Assert.IsFalse(PathTree.Flatten(Paths, collapsed)[1].IsExpanded);
        Assert.HasCount(6, PathTree.Flatten(Paths, collapsed, expandAll: true));
    }
}
