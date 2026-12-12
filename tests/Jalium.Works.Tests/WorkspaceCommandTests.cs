using Jalium.Works.Desktop;

namespace Jalium.Works.Tests;

public sealed class WorkspaceCommandTests
{
    private static WorkspaceAction Command(string id, string title, string keywords, bool enabled = true) =>
        new(id, title, "Word", "", keywords, () => enabled, () => throw new InvalidOperationException("Search ran a command."), "Ctrl+B");

    [Fact]
    public void RankingCombinesNamesContextKeywordsAndKeysWithoutExecuting()
    {
        var bold = Command("word.bold", "加粗", "粗体 bold");
        var paragraph = Command("word.paragraph", "段落加粗", "段落");
        var disabled = Command("word.disabled", "加粗", "bold", false);
        WorkspaceAction[] actions = [disabled, paragraph, bold];
        var shortcuts = WorkspaceShortcuts.Change(null, bold.Id, "Ctrl+Shift+B");
        Assert.Equal(new[] { bold, paragraph, disabled }, WorkspaceCommandSearch.Find(actions, " 加粗 ", shortcuts));
        Assert.Equal(new[] { bold }, WorkspaceCommandSearch.Find(actions, "> wOrD  粗体 BOLD", shortcuts));
        Assert.Equal(new[] { bold }, WorkspaceCommandSearch.Find(actions, "CTRL+shift+b", shortcuts));
        Assert.Equal(new[] { paragraph, bold, disabled }, WorkspaceCommandSearch.Find(actions, "", null));
        Assert.Empty(WorkspaceCommandSearch.Find(actions, "Excel bold", shortcuts));
    }

    [Fact]
    public void RebindingAndRemovalDoNotMutateTheLastSavedPreferences()
    {
        var first = WorkspaceShortcuts.Change(null, "word.bold", "Ctrl+Shift+B");
        var second = WorkspaceShortcuts.Change(first, "word.bold", "Ctrl+Shift+F12");
        Assert.Equal("Ctrl+Shift+B", first["word.bold"]);
        Assert.Equal("Ctrl+Shift+F12", second["word.bold"]);
        Assert.Throws<InvalidOperationException>(() => WorkspaceShortcuts.Change(first, "file.print", "Ctrl+Shift+B"));
        Assert.Single(first);
        Assert.Empty(WorkspaceShortcuts.Change(first, "word.bold", ""));
        Assert.Null(WorkspaceShortcuts.Owner(second, "Ctrl+Shift+B"));
    }

    [Fact]
    public void CorruptProfileCannotShadowExistingBindingsOrExecuteAmbiguousCommands()
    {
        var loaded = WorkspaceShortcuts.Load(new Dictionary<string, string>
        {
            ["file.save"] = "Ctrl+Shift+1", ["word.bold"] = "Ctrl+Shift+1", ["word.center"] = "Ctrl+Shift+C",
            ["wrong"] = "Ctrl+Alt+A", ["reserved"] = "Ctrl+Shift+P", ["empty"] = null!
        });
        Assert.Equal("word.center", Assert.Single(loaded).Key);
        Assert.Equal("word.center", WorkspaceShortcuts.Owner(loaded, "Ctrl+Shift+C"));
        Assert.Equal("", WorkspaceShortcuts.For(loaded, "word.bold"));
    }

    [Theory]
    [InlineData("Ctrl+Shift+P")]
    [InlineData("Ctrl+Shift+Q")]
    [InlineData("Ctrl+Shift+S")]
    [InlineData("Ctrl+Shift+G")]
    [InlineData("Ctrl+Alt+Z")]
    [InlineData("Ctrl+Shift+F13")]
    [InlineData("Ctrl+Shift+Space")]
    [InlineData("Ctrl+Shift+F01")]
    [InlineData("Shift+B")]
    public void ReservedOrMalformedGesturesCannotBeRegistered(string chord)
    {
        Assert.False(WorkspaceShortcuts.IsAllowed(chord));
        Assert.Throws<ArgumentException>(() => WorkspaceShortcuts.Change(null, "word.bold", chord));
    }
}
