using Nornia.Core.Models;
using Nornia.Desktop.Code;
using Nornia.Desktop.Configuration;
using Nornia.Desktop.Services;
using Nornia.Desktop.ViewModels;
using Nornia.Tests.Fakes;

namespace Nornia.Tests;

/// <summary>Preview-tab outline: built for C# / XML / JSON, hidden for plain text, filterable, and
/// jumps raise the go-to-line request.</summary>
public sealed class FilePreviewOutlineTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"nornia-outline-{Guid.NewGuid():N}");

    public FilePreviewOutlineTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (IOException) { /* best-effort */ }
    }

    private async Task<FilePreviewTab> OpenAsync(string name, string content)
    {
        var path = Path.Combine(_tempDir, name);
        await File.WriteAllTextAsync(path, content);
        var tab = new FilePreviewTab(path, TextDocumentDecoder.Instance, CodeFileTypeRegistry.Instance);
        await tab.LoadAsync();
        return tab;
    }

    [Fact]
    public async Task CSharpFile_BuildsOutlineWithTypesAndMembers()
    {
        var tab = await OpenAsync("Calc.cs", """
            namespace Demo;

            public sealed class Calculator
            {
                public int Add(int a, int b) => a + b;

                public string Label { get; set; }
            }
            """);

        Assert.True(tab.HasOutline);
        Assert.Contains(tab.OutlineEntries, e => e.Kind == "namespace" && e.Name == "Demo");
        Assert.Contains(tab.OutlineEntries, e => e.Kind == "type" && e.Name == "Calculator");
        Assert.Contains(tab.OutlineEntries, e => e.Kind == "member" && e.Name == "Add");
        Assert.Contains(tab.OutlineEntries, e => e.Kind == "member" && e.Name == "Label");
    }

    [Fact]
    public async Task PlainText_HasNoOutline()
    {
        var tab = await OpenAsync("readme.txt", "just some words\nnothing structured");

        Assert.False(tab.HasOutline);
        Assert.Empty(tab.OutlineEntries);
    }

    [Fact]
    public async Task OutlineFilter_RestrictsSymbolList()
    {
        var tab = await OpenAsync("Big.cs", "class First { void A() { } void B() { } }\nclass Second { }");
        Assert.True(tab.HasOutline);

        tab.OutlineFilterText = "Second";

        Assert.Single(tab.FilteredOutlineEntries);
        Assert.Equal("Second", tab.FilteredOutlineEntries[0].Name);

        tab.OutlineFilterText = string.Empty;
        Assert.Equal(tab.OutlineEntries.Count, tab.FilteredOutlineEntries.Count);
    }

    [Fact]
    public async Task OutlineJump_RaisesGoToLineForEntry()
    {
        var tab = await OpenAsync("Jump.cs", "class Target\n{\n    void Hit() { }\n}\n");
        var jumps = new List<int>();
        tab.GoToLineRequested += (_, line) => jumps.Add(line);
        var entry = tab.OutlineEntries.First(e => e.Name == "Hit");

        tab.JumpToOutlineCommand.Execute(entry);

        Assert.Contains(3, jumps);
    }

    [Fact]
    public async Task CaretColumn_SelectsTheSameLineSymbolUnderTheCaret()
    {
        var tab = await OpenAsync("Enums.cs", "public enum E { Alpha, Beta }");

        tab.UpdateCaretLine(1, 20); // Alpha
        Assert.Equal(["E", "Alpha"], tab.ActiveSymbolPath.Select(node => node.Name).ToArray());

        tab.UpdateCaretLine(1, 25); // Beta
        Assert.Equal(["E", "Beta"], tab.ActiveSymbolPath.Select(node => node.Name).ToArray());
    }
}

/// <summary>Reading preferences: persisted options seed new previews and toggles save back.</summary>
public sealed class ReadingOptionsPersistenceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"nornia-options-{Guid.NewGuid():N}");

    public ReadingOptionsPersistenceTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (IOException) { /* best-effort */ }
    }

    private static EditorAreaViewModel CreateEditor(FakeSettingsService? settings) =>
        settings is null
            ? new(
                new FakeGitService(),
                new FakeUiLogService(),
                new FakeClipboardService(),
                CodeFileTypeRegistry.Instance,
                TextDocumentDecoder.Instance,
                CodeOutlineParser.Instance,
                TextSearchService.Instance,
                projectLauncher: null)
            : new(
                new FakeGitService(),
                new FakeUiLogService(),
                new FakeClipboardService(),
                CodeFileTypeRegistry.Instance,
                TextDocumentDecoder.Instance,
                CodeOutlineParser.Instance,
                TextSearchService.Instance,
                projectLauncher: new FakeProjectLauncher(),
                settings,
                new FakeProjectWorkspaceService(),
                new FakeApplicationStateStore());

    private (EditorAreaViewModel Editor, FakeSettingsService Settings, FakeGitService Git)
        CreateEditorWithWorkspace()
    {
        var settings = new FakeSettingsService();
        var git = new FakeGitService
        {
            DiffResult = new GitFileDiff("A.cs", null, false, false, false,
            [
                new GitDiffHunk(1, 1, 1, 1, "@@ -1,1 +1,1 @@",
                [
                    new GitDiffLine(GitDiffLineKind.Context, 1, 1, "keep"),
                ]),
            ]),
        };
        var workspace = new FakeProjectWorkspaceService
        {
            Current = new ProjectWorkspaceContext(
                new ProjectAsset(Guid.NewGuid(), "Test", _tempDir, ProjectPathStatus.Available, 0,
                    null, null, EnvironmentHealthStatus.Unknown),
                _tempDir, _tempDir),
        };
        var editor = new EditorAreaViewModel(
            git,
            new FakeUiLogService(),
            new FakeClipboardService(),
            CodeFileTypeRegistry.Instance,
            TextDocumentDecoder.Instance,
            CodeOutlineParser.Instance,
            TextSearchService.Instance,
            projectLauncher: null,
            settings,
            workspace,
            new FakeApplicationStateStore());
        return (editor, settings, git);
    }

    private static async Task ApplyReadingOptionsAsync(FakeSettingsService settings,
        bool wordWrap, double fontSize, bool showMinimap)
    {
        var baseline = await settings.GetSnapshotAsync(new());
        await settings.CommitAsync(SettingsTransaction.Set(baseline, SettingScope.User,
            BuiltInSettingsCatalog.EditorWordWrap, wordWrap ? "on" : "off"));
        await settings.CommitAsync(SettingsTransaction.Set(baseline, SettingScope.User,
            BuiltInSettingsCatalog.EditorFontSize, fontSize));
        await settings.CommitAsync(SettingsTransaction.Set(baseline, SettingScope.User,
            BuiltInSettingsCatalog.MinimapEnabled, showMinimap));
    }

    private async Task<string> WriteFileAsync(string content)
    {
        var path = Path.Combine(_tempDir, "sample.cs");
        await File.WriteAllTextAsync(path, content);
        return path;
    }

    [Fact]
    public async Task OpenFileAsync_AppliesPersistedReadingOptions()
    {
        var settings = new FakeSettingsService();
        await ApplyReadingOptionsAsync(settings, wordWrap: true, fontSize: 16, showMinimap: true);
        var editor = CreateEditor(settings);
        var path = await WriteFileAsync("class A { }");

        await editor.OpenFileAsync(path);

        var tab = Assert.IsType<FilePreviewTab>(Assert.Single(editor.OpenTabs));
        Assert.True(tab.WordWrap);
        Assert.Equal(16, tab.FontSize);
        Assert.True(tab.ShowMinimap);
    }

    [Fact]
    public async Task OpenFileAsync_ScalesEditorFontWithUiScale()
    {
        var settings = new FakeSettingsService();
        var baseline = await settings.GetSnapshotAsync(new());
        await settings.CommitAsync(SettingsTransaction.Set(baseline, SettingScope.User,
            BuiltInSettingsCatalog.UiScale, 1.3));
        var editor = CreateEditor(settings);
        var path = await WriteFileAsync("class A { }");

        await editor.OpenFileAsync(path);

        // 显示字号 = 作者字号(默认 14) × 界面缩放 1.3,使源码/Diff 阅读器跟随分辨率缩放。
        var tab = Assert.IsType<FilePreviewTab>(Assert.Single(editor.OpenTabs));
        Assert.Equal(18.2, tab.FontSize, 10);
    }

    [Fact]
    public async Task TogglingOptions_PersistsBackToSettings()
    {
        var settings = new FakeSettingsService();
        var editor = CreateEditor(settings);
        var path = await WriteFileAsync("class A { }");
        await editor.OpenFileAsync(path);
        var tab = Assert.IsType<FilePreviewTab>(Assert.Single(editor.OpenTabs));
        var languageId = tab.FileType.LanguageId;

        tab.ToggleWordWrapCommand.Execute(null);
        tab.ToggleShowMinimapCommand.Execute(null);
        tab.FontSize = 19;

        await editor.FlushAsync();
        var saved = await settings.GetSnapshotAsync(new SettingsContext { LanguageId = languageId });
        Assert.True(saved.Effective(BuiltInSettingsCatalog.EditorWordWrap) != "off");
        Assert.True(saved.Effective(BuiltInSettingsCatalog.MinimapEnabled));
        Assert.Equal(19d, saved.Effective(BuiltInSettingsCatalog.EditorFontSize));
    }

    [Fact]
    public async Task ZoomingOnePreviewTab_AppliesToPreviewsOfOtherLanguages()
    {
        var (editor, settings, _) = CreateEditorWithWorkspace();
        var csPath = Path.Combine(_tempDir, "Zoom.cs");
        var jsonPath = Path.Combine(_tempDir, "Zoom.json");
        await File.WriteAllTextAsync(csPath, "class A { }");
        await File.WriteAllTextAsync(jsonPath, "{\"a\":1}");
        await editor.OpenFileAsync(csPath, permanent: true);
        await editor.OpenFileAsync(jsonPath, permanent: true);

        var tabs = editor.OpenTabs.OfType<FilePreviewTab>().ToArray();
        var cs = tabs.Single(tab => tab.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase));
        var json = tabs.Single(tab => tab.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase));

        // 连续两档:Ctrl+滚轮的两次变更都要落到所有标签,不能被上一档的设置回环覆盖。
        cs.FontSize = 16;
        cs.FontSize = 18;
        Assert.Equal(18, json.FontSize);

        await editor.FlushAsync();
        var saved = await settings.GetSnapshotAsync(new SettingsContext { WorkspacePath = _tempDir });
        Assert.Equal(18d, saved.Effective(BuiltInSettingsCatalog.EditorFontSize));

        // 新打开的第三种语言标签从已持久化的全局字号起步,而不是该语言会话的旧快照。
        var xmlPath = Path.Combine(_tempDir, "Zoom.xml");
        await File.WriteAllTextAsync(xmlPath, "<a />");
        await editor.OpenFileAsync(xmlPath, permanent: true);
        var xml = editor.OpenTabs.OfType<FilePreviewTab>()
            .Single(tab => tab.Path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(18, xml.FontSize);
    }

    [Fact]
    public async Task TogglingReadingOption_AppliesToOtherTabsOfSameLanguage()
    {
        var (editor, _, _) = CreateEditorWithWorkspace();
        var firstPath = Path.Combine(_tempDir, "First.cs");
        var secondPath = Path.Combine(_tempDir, "Second.cs");
        await File.WriteAllTextAsync(firstPath, "class First { }");
        await File.WriteAllTextAsync(secondPath, "class Second { }");
        await editor.OpenFileAsync(firstPath, permanent: true);
        await editor.OpenFileAsync(secondPath, permanent: true);
        var tabs = editor.OpenTabs.OfType<FilePreviewTab>().ToArray();
        var first = tabs.Single(tab => tab.Path.EndsWith("First.cs", StringComparison.OrdinalIgnoreCase));
        var second = tabs.Single(tab => tab.Path.EndsWith("Second.cs", StringComparison.OrdinalIgnoreCase));
        Assert.False(second.WordWrap);

        first.ToggleWordWrapCommand.Execute(null);
        await editor.FlushAsync();

        var deadline = Environment.TickCount64 + 10_000;
        while (!second.WordWrap)
        {
            Assert.True(Environment.TickCount64 < deadline, "同语言标签没有收到折行设置更新。");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task ZoomingPreviewOrDiff_KeepsOneSharedFontSize()
    {
        var (editor, settings, _) = CreateEditorWithWorkspace();
        var csPath = Path.Combine(_tempDir, "A.cs");
        await File.WriteAllTextAsync(csPath, "class A { }");
        await editor.OpenFileAsync(csPath, permanent: true);
        await editor.OpenDiffAsync(new GitDiffRequest(_tempDir, "A.cs", IsStaged: false, IsUntracked: false));

        var preview = editor.OpenTabs.OfType<FilePreviewTab>().Single();
        var diff = editor.OpenTabs.OfType<DiffTab>().Single();

        preview.FontSize = 17;
        Assert.Equal(17, diff.EditorFontSize);

        diff.EditorFontSize = 21;
        Assert.Equal(21, preview.FontSize);

        await editor.FlushAsync();
        var saved = await settings.GetSnapshotAsync(new SettingsContext { WorkspacePath = _tempDir });
        Assert.Equal(21d, saved.Effective(BuiltInSettingsCatalog.EditorFontSize));
    }

    [Fact]
    public async Task WithoutSettingsService_UsesDefaults()
    {
        var editor = CreateEditor(settings: null);
        var path = await WriteFileAsync("class A { }");

        await editor.OpenFileAsync(path);

        var tab = Assert.IsType<FilePreviewTab>(Assert.Single(editor.OpenTabs));
        Assert.False(tab.WordWrap);
        Assert.Equal(14, tab.FontSize);
    }
}
