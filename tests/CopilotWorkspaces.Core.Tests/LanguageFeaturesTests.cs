using System.Text.Json;
using CopilotWorkspaces.Core.Language;

namespace CopilotWorkspaces.Core.Tests;

[TestClass]
public sealed class LanguageFeaturesTests
{
    private static readonly string FilePath = Path.Combine(Path.GetTempPath(), "features", "A.cs");
    private static readonly string FileUri = new Uri(FilePath).AbsoluteUri;

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string Range(int startLine, int startCharacter, int endLine, int endCharacter) =>
        $$$"""{"start":{"line":{{{startLine}}},"character":{{{startCharacter}}}},"end":{"line":{{{endLine}}},"character":{{{endCharacter}}}}}""";

    [TestMethod]
    public void HoverReadsMarkupMarkedStringsAndArrays()
    {
        Assert.AreEqual("**int** x", LanguageFeatures.ParseHover(Json("""{"contents":{"kind":"markdown","value":"**int** x"}}"""))!.Markdown);
        Assert.AreEqual("```csharp\nint x\n```\n\n---\n\ndocs",
            LanguageFeatures.ParseHover(Json("""{"contents":[{"language":"csharp","value":"int x"},"docs"]}"""))!.Markdown);
        Assert.IsNull(LanguageFeatures.ParseHover(Json("""{"contents":""}""")));
        Assert.IsNull(LanguageFeatures.ParseHover(Json("null")));
    }

    [TestMethod]
    public void CompletionReadsListsEditsAndLabelDetails()
    {
        var result = LanguageFeatures.ParseCompletion(Json($$$"""
            {"isIncomplete":true,"items":[
              {"label":"Add","labelDetails":{"detail":"(int)","description":"List<int>"},"kind":2,"sortText":"b",
               "textEdit":{"insert":{{{Range(0, 4, 0, 5)}}},"replace":{{{Range(0, 4, 0, 8)}}},"newText":"Add"},
               "additionalTextEdits":[{"range":{{{Range(0, 0, 0, 0)}}},"newText":"using System;\n"}],
               "documentation":{"kind":"markdown","value":"Adds."}},
              {"kind":5},
              {"label":"Count","preselect":true}
            ]}
            """));

        Assert.IsTrue(result.IsIncomplete);
        Assert.HasCount(2, result.Items);
        var add = result.Items[0];
        Assert.AreEqual("Add(int)", add.Label);
        Assert.AreEqual("List<int>", add.Description);
        Assert.AreEqual("Add", add.FilterText);
        Assert.AreEqual(new TextRange(new(0, 4), new(0, 8)), add.Edit!.Range);
        Assert.HasCount(1, add.AdditionalEdits);
        Assert.AreEqual("Adds.", add.Documentation);
        Assert.IsTrue(result.Items[1].Preselect);
        Assert.AreEqual("Count", result.Items[1].SortText);

        Assert.HasCount(1, LanguageFeatures.ParseCompletion(Json("""[{"label":"x"}]""")).Items);
    }

    [TestMethod]
    public void FilteringPrefersCaseSensitivePrefixesOverTheServersOrder()
    {
        var items = LanguageFeatures.ParseCompletion(Json("""
            [{"label":"StringBuilder","sortText":"2"},{"label":"stream","sortText":"00"},{"label":"SuperTrooper","sortText":"1"},
             {"label":"Count","sortText":"0"}]
            """)).Items;

        Assert.AreEqual("StringBuilder,stream",
            string.Join(",", LanguageFeatures.FilterCompletions(items, "St").Select(item => item.Label)));
        CollectionAssert.AreEqual(new[] { "Count", "stream", "SuperTrooper", "StringBuilder" },
            LanguageFeatures.FilterCompletions(items, "").Select(item => item.Label).ToArray());
    }

    [TestMethod]
    public void SignatureParametersAreFoundByOffsetsOrLabels()
    {
        var help = LanguageFeatures.ParseSignatureHelp(Json("""
            {"activeSignature":1,"activeParameter":1,"signatures":[
              {"label":"M(int a, int a2)","parameters":[{"label":"int a"},{"label":"int a2"}]},
              {"label":"M(string s)","parameters":[{"label":[2,10]}],"activeParameter":0}
            ]}
            """))!;

        Assert.AreEqual(1, help.ActiveSignature);
        CollectionAssert.AreEqual(new[] { (2, 5), (9, 6) }, help.Signatures[0].Parameters.ToArray());
        Assert.AreEqual(1, help.Signatures[0].ActiveParameter);
        CollectionAssert.AreEqual(new[] { (2, 8) }, help.Signatures[1].Parameters.ToArray());
        Assert.AreEqual(0, help.Signatures[1].ActiveParameter);
        Assert.IsNull(LanguageFeatures.ParseSignatureHelp(Json("""{"signatures":[]}""")));
    }

    [TestMethod]
    public void LocationsAndLocationLinksReadAlike()
    {
        var locations = LanguageFeatures.ParseLocations(Json($$$"""
            [{"uri":"{{{FileUri}}}","range":{{{Range(1, 2, 1, 5)}}}},
             {"targetUri":"{{{FileUri}}}","targetRange":{{{Range(3, 0, 9, 1)}}},"targetSelectionRange":{{{Range(3, 4, 3, 8)}}}},
             {"uri":"{{{FileUri}}}","range":{{{Range(1, 2, 1, 5)}}}}]
            """));

        Assert.HasCount(2, locations);
        Assert.AreEqual(FilePath, locations[0].Path);
        Assert.AreEqual(new TextRange(new(3, 4), new(3, 8)), locations[1].Range);
        Assert.HasCount(1, LanguageFeatures.ParseLocations(Json($$$"""{"uri":"{{{FileUri}}}","range":{{{Range(0, 0, 0, 1)}}}}""")));
    }

    [TestMethod]
    public void SymbolsReadHierarchiesAndFlatLists()
    {
        var nested = LanguageFeatures.ParseDocumentSymbols(Json($$$"""
            [{"name":"C","kind":5,"range":{{{Range(0, 0, 9, 1)}}},"selectionRange":{{{Range(0, 6, 0, 7)}}},
              "children":[{"name":"M","kind":6,"detail":"void M()","range":{{{Range(2, 4, 4, 5)}}},"selectionRange":{{{Range(2, 9, 2, 10)}}}}]}]
            """));
        Assert.AreEqual("M", nested[0].Children[0].Name);
        Assert.AreEqual(new TextPoint(0, 6), nested[0].SelectionRange.Start);

        var flat = LanguageFeatures.ParseDocumentSymbols(Json($$$"""
            [{"name":"M","kind":6,"containerName":"C","location":{"uri":"{{{FileUri}}}","range":{{{Range(2, 4, 4, 5)}}}}}]
            """));
        Assert.AreEqual("C", flat[0].Detail);
        Assert.AreEqual(new TextPoint(2, 4), flat[0].SelectionRange.Start);

        var workspace = LanguageFeatures.ParseWorkspaceSymbols(Json($$$"""
            [{"name":"M","kind":6,"containerName":"C","location":{"uri":"{{{FileUri}}}","range":{{{Range(2, 4, 4, 5)}}}}},{"name":"broken"}]
            """));
        Assert.HasCount(1, workspace);
        Assert.AreEqual(FilePath, workspace[0].Location.Path);
    }

    [TestMethod]
    public void DiagnosticsReadCodesOfEitherType()
    {
        var (path, version, diagnostics) = LanguageFeatures.ParsePublishedDiagnostics(Json($$$"""
            {"uri":"{{{FileUri}}}","version":7,"diagnostics":[
              {"range":{{{Range(0, 0, 0, 3)}}},"severity":2,"message":"unused","code":"CS0168","source":"roslyn"},
              {"range":{{{Range(1, 0, 1, 3)}}},"message":"bad","code":42},
              {"message":"no range"}]}
            """));

        Assert.AreEqual(FilePath, path);
        Assert.AreEqual(7, version);
        Assert.HasCount(2, diagnostics);
        Assert.AreEqual("CS0168", diagnostics[0].Code);
        Assert.AreEqual(2, diagnostics[0].Severity);
        Assert.AreEqual("42", diagnostics[1].Code);
        Assert.AreEqual(1, diagnostics[1].Severity);
    }

    [TestMethod]
    public void CodeActionsExposeEditsCommandsAndNestedChoices()
    {
        var actions = LanguageFeatures.ParseCodeActions(Json($$$"""
            [{"title":"Fix","kind":"quickfix","isPreferred":true,
              "edit":{"changes":{"{{{FileUri}}}":[{"range":{{{Range(0, 0, 0, 1)}}},"newText":"x"}]}},
              "command":{"title":"After","command":"after"}},
             {"title":"Run","command":"run.it"},
             {"title":"Off","disabled":{"reason":"Not here"}},
             {"title":"Group","command":{"title":"Group","command":"roslyn.client.nestedCodeAction",
               "arguments":[{"NestedCodeActions":[{"title":"One"},{"title":"Two"}]}]}}]
            """));

        Assert.HasCount(4, actions);
        Assert.IsTrue(actions[0].IsPreferred);
        Assert.AreEqual(FilePath, LanguageFeatures.ActionEdit(actions[0]).Files[0].Path);
        Assert.AreEqual("after", LanguageFeatures.ActionCommand(actions[0])!.Value.GetProperty("command").GetString());
        Assert.AreEqual("run.it", LanguageFeatures.ActionCommand(actions[1])!.Value.GetProperty("command").GetString());
        Assert.AreEqual("Not here", actions[2].Disabled);
        Assert.IsEmpty(LanguageFeatures.NestedActions(actions[0]));
        CollectionAssert.AreEqual(new[] { "One", "Two" }, LanguageFeatures.NestedActions(actions[3]).Select(action => action.Title).ToArray());
    }

    [TestMethod]
    public void WorkspaceEditsReadDocumentChangesAndRefuseFileOperations()
    {
        var changes = LanguageFeatures.ParseWorkspaceEdit(Json($$$"""
            {"documentChanges":[{"textDocument":{"uri":"{{{FileUri}}}","version":3},"edits":[{"range":{{{Range(0, 0, 0, 1)}}},"newText":"y"}]}]}
            """));
        Assert.AreEqual("y", changes.Files[0].Edits[0].NewText);
        Assert.AreEqual(3, changes.Versions[FilePath]);

        Assert.ThrowsExactly<InvalidDataException>(() => LanguageFeatures.ParseWorkspaceEdit(Json($$$"""
            {"changes":{"{{{FileUri}}}":[{"range":{{{Range(0, 0, 0, 1)}}},"newText":"y"},{"newText":"z"}]}}
            """)));

        Assert.ThrowsExactly<InvalidDataException>(() => LanguageFeatures.ParseWorkspaceEdit(Json($$$"""
            {"documentChanges":[{"kind":"rename","oldUri":"{{{FileUri}}}","newUri":"{{{FileUri}}}2"}]}
            """)));
    }

    [TestMethod]
    public void EditsApplyAgainstTheOriginalText()
    {
        var text = "int a;\r\nint b;\r\n";
        TextChange Edit(int line, int start, int end, string newText) => new(new(new(line, start), new(line, end)), newText);

        Assert.AreEqual("long a;\r\nint bb;\r\n// end",
            LanguageFeatures.ApplyEdits(text, [Edit(1, 5, 5, "b"), Edit(0, 0, 3, "long"), Edit(2, 0, 0, "// end")]));
        // A character past the line's end stops before its line break.
        Assert.AreEqual("int a;!\r\nint b;\r\n", LanguageFeatures.ApplyEdits(text, [Edit(0, 99, 99, "!")]));
        Assert.ThrowsExactly<InvalidDataException>(() => LanguageFeatures.ApplyEdits(text, [Edit(0, 0, 4, ""), Edit(0, 2, 5, "")]));
        Assert.ThrowsExactly<InvalidDataException>(() => LanguageFeatures.ApplyEdits(text, [Edit(7, 1, 1, "")]));
    }
}
