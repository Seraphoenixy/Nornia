using Nornia.Core.Models;
using Nornia.Desktop.Code;
using Nornia.Desktop.Services;
using Nornia.Desktop.ViewModels;
using Nornia.Project.Models;
using Nornia.Project.Services;
using Nornia.Tests.Fakes;

namespace Nornia.Tests;

/// <summary>搜索结果树的展开/折叠与资源管理器、源代码管理树保持同一套语义:
/// 容器行(文件夹、含匹配的文件)切换自身子树,匹配行不是容器、切换命令不产生行变化。
/// 单击行体触发哪个命令由视图绑定承担(守卫见 DesignSystemResourceTests)。</summary>
public sealed class SearchTreeInteractionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"nornia-search-tree-{Guid.NewGuid():N}");

    public SearchTreeInteractionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the temp directory.
        }
    }

    [Fact]
    public async Task TogglingAFolderRow_CollapsesAndRestoresItsSubtree()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src", "deep"));
        await File.WriteAllTextAsync(Path.Combine(_root, "src", "deep", "a.cs"), "needle\nkeep\nneedle\n");
        var viewModel = CreateViewModel();

        viewModel.SearchText = "needle";
        await WaitUntilAsync(() => !viewModel.IsSearching && viewModel.Rows.Any(row => row.IsMatch));

        var folder = Assert.Single(viewModel.Rows,
            row => row.Kind == SearchTreeNodeKind.Folder && row.Name == "deep");
        var file = Assert.Single(viewModel.Rows, row => row.IsFile);
        Assert.Equal(2, viewModel.Rows.Count(row => row.IsMatch));

        viewModel.ToggleNodeCommand.Execute(folder);

        Assert.False(folder.IsExpanded);
        Assert.DoesNotContain(file, viewModel.Rows);
        Assert.DoesNotContain(viewModel.Rows, row => row.IsMatch);

        viewModel.ToggleNodeCommand.Execute(folder);

        Assert.True(folder.IsExpanded);
        Assert.Contains(file, viewModel.Rows);
        Assert.Equal(2, viewModel.Rows.Count(row => row.IsMatch));
    }

    [Fact]
    public async Task TogglingAFileRow_CollapsesOnlyItsMatches()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        await File.WriteAllTextAsync(Path.Combine(_root, "src", "a.cs"), "needle\nneedle\n");
        var viewModel = CreateViewModel();

        viewModel.SearchText = "needle";
        await WaitUntilAsync(() => !viewModel.IsSearching && viewModel.Rows.Any(row => row.IsMatch));

        var file = Assert.Single(viewModel.Rows, row => row.IsFile);
        var folder = Assert.Single(viewModel.Rows, row => row.Kind == SearchTreeNodeKind.Folder);

        viewModel.ToggleNodeCommand.Execute(file);

        Assert.False(file.IsExpanded);
        Assert.DoesNotContain(viewModel.Rows, row => row.IsMatch);
        Assert.Contains(folder, viewModel.Rows);

        viewModel.ToggleNodeCommand.Execute(file);

        Assert.True(file.IsExpanded);
        Assert.Equal(2, viewModel.Rows.Count(row => row.IsMatch));
    }

    [Fact]
    public async Task TogglingAMatchRow_LeavesTheProjectionUnchanged()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "a.cs"), "needle\n");
        var viewModel = CreateViewModel();

        viewModel.SearchText = "needle";
        await WaitUntilAsync(() => !viewModel.IsSearching && viewModel.Rows.Any(row => row.IsMatch));

        var match = Assert.Single(viewModel.Rows, row => row.IsMatch);
        var before = viewModel.Rows.ToArray();

        viewModel.ToggleNodeCommand.Execute(match);

        Assert.Equal(before.Length, viewModel.Rows.Count);
        for (var index = 0; index < before.Length; index++)
        {
            Assert.Same(before[index], viewModel.Rows[index]);
        }

        Assert.False(match.IsExpanded);
    }

    private SearchViewModel CreateViewModel()
    {
        var asset = new ProjectAsset(Guid.NewGuid(), "Test", _root, ProjectPathStatus.Available,
            0, null, null, EnvironmentHealthStatus.Unknown);
        var workspace = new FakeProjectWorkspaceService
        {
            Current = new ProjectWorkspaceContext(asset, _root, null),
        };
        var editor = new EditorAreaViewModel(new FakeGitService(), new FakeUiLogService());
        return new SearchViewModel(new WorkspaceSearchService(new FakeSettingsService()), workspace, editor,
            new FakeUiLogService(), new FakeUiDispatcher());
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 30_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(15);
        }

        Assert.True(condition(), "搜索结果未在期限内完成投影");
    }
}
