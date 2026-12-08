using Nornia.Core.Models;
using Nornia.Desktop.Code;
using Nornia.Desktop.Services;
using Nornia.Desktop.ViewModels;
using Nornia.Project.Models;
using Nornia.Project.Services;
using Nornia.Tests.Fakes;

namespace Nornia.Tests;

/// <summary>前缀细化保留旧结果树时必须同步清掉失去全部文件的文件夹行:
/// 否则细化后没有命中的目录会以「0 个匹配」的树继续显示(包含过滤下尤其常见——
/// 过滤后细化往往一个文件都不剩,整棵树于是变成零结果的目录骨架)。</summary>
public sealed class SearchRefinementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"nornia-search-refine-{Guid.NewGuid():N}");

    public SearchRefinementTests() => Directory.CreateDirectory(_root);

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
    public async Task Refinement_ThatLeavesNoMatches_DropsTheWholeTree()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src", "deep"));
        Directory.CreateDirectory(Path.Combine(_root, "docs"));
        await File.WriteAllTextAsync(Path.Combine(_root, "src", "deep", "a.cs"), "alpha\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "docs", "b.md"), "alpha\n");
        var (viewModel, counting) = CreateViewModel();

        viewModel.IncludePattern = "**/*.cs";
        viewModel.SearchText = "alpha";
        await WaitUntilAsync(() => counting.SearchCount == 1 && !viewModel.IsSearching);
        Assert.Contains(viewModel.Rows, row => row.IsFile && row.Name == "a.cs");
        Assert.Contains(viewModel.Rows, row => row.Kind == SearchTreeNodeKind.Folder && row.Name == "src");

        // "alphax" 是 "alpha" 的前缀细化,过滤后没有任何文件命中:旧树必须整体消失,
        // 不能留下 src/deep 这类 0 匹配的目录行。
        viewModel.SearchText = "alphax";
        await WaitUntilAsync(() => counting.SearchCount == 2 && !viewModel.IsSearching);

        Assert.Empty(viewModel.Rows);
        Assert.False(viewModel.HasResults);
    }

    [Fact]
    public async Task Refinement_DropsOnlyFoldersWhoseLastFileWasPruned()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        Directory.CreateDirectory(Path.Combine(_root, "lib"));
        await File.WriteAllTextAsync(Path.Combine(_root, "src", "a.cs"), "alphabet\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "lib", "b.cs"), "alpha\n");
        var (viewModel, counting) = CreateViewModel();

        viewModel.IncludePattern = "**/*.cs";
        viewModel.SearchText = "alpha";
        await WaitUntilAsync(() => counting.SearchCount == 1 && !viewModel.IsSearching);
        Assert.Contains(viewModel.Rows, row => row.IsFile && row.Name == "b.cs");
        Assert.Contains(viewModel.Rows, row => row.Kind == SearchTreeNodeKind.Folder && row.Name == "lib");

        viewModel.SearchText = "alphab";
        await WaitUntilAsync(() => counting.SearchCount == 2 && !viewModel.IsSearching);

        // b.cs 被细化剔除,lib 已没有文件:整条目录行随之消失;src/a.cs 仍命中。
        Assert.DoesNotContain(viewModel.Rows, row => row.Name == "b.cs");
        Assert.DoesNotContain(viewModel.Rows, row => row.Kind == SearchTreeNodeKind.Folder && row.Name == "lib");
        Assert.Contains(viewModel.Rows, row => row.IsFile && row.Name == "a.cs");
        Assert.DoesNotContain(viewModel.Rows, row => row.Kind == SearchTreeNodeKind.Folder && row.MatchCount == 0);
    }

    private (SearchViewModel ViewModel, CountingSearchService Counting) CreateViewModel()
    {
        var asset = new ProjectAsset(Guid.NewGuid(), "Test", _root, ProjectPathStatus.Available,
            0, null, null, EnvironmentHealthStatus.Unknown);
        var workspace = new FakeProjectWorkspaceService
        {
            Current = new ProjectWorkspaceContext(asset, _root, null),
        };
        var editor = new EditorAreaViewModel(new FakeGitService(), new FakeUiLogService());
        var counting = new CountingSearchService(new WorkspaceSearchService(new FakeSettingsService()));
        var viewModel = new SearchViewModel(counting, workspace, editor,
            new FakeUiLogService(), new FakeUiDispatcher());
        return (viewModel, counting);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 30_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(15);
        }

        Assert.True(condition(), "搜索未在期限内完成");
    }

    private sealed class CountingSearchService : IWorkspaceSearchService
    {
        private readonly IWorkspaceSearchService _inner;
        private int _count;

        public CountingSearchService(IWorkspaceSearchService inner) => _inner = inner;

        public int SearchCount => Volatile.Read(ref _count);

        public IAsyncEnumerable<WorkspaceSearchFileResult> SearchAsync(
            WorkspaceSearchQuery query,
            IProgress<WorkspaceSearchProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return _inner.SearchAsync(query, progress, cancellationToken);
        }
    }
}
