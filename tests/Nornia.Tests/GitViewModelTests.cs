using Nornia.Core.Models;
using Nornia.Desktop;
using Nornia.Desktop.Services;
using Nornia.Desktop.ViewModels;
using Nornia.Git;
using Nornia.Tests.Fakes;

namespace Nornia.Tests;

public sealed class GitViewModelTests : IDisposable
{
    private readonly string _repoPath = Path.Combine(Path.GetTempPath(), $"nornia-gitvm-{Guid.NewGuid():N}");

    /// <summary>Log fake shared with <see cref="Create"/> so silent-refresh tests can assert
    /// that auto-refreshes stay out of the operation log.</summary>
    private FakeUiLogService Log { get; } = new();

    /// <summary>Watcher fake shared with <see cref="Create"/>.</summary>
    private FakeGitRepositoryWatcher Watcher { get; } = new();

    public GitViewModelTests()
    {
        Directory.CreateDirectory(_repoPath);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_repoPath, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the temp repository directory.
        }
    }

    private static GitRepositoryStatus SampleStatus() => new(
        IsRepository: true,
        Branch: "main",
        Upstream: "origin/main",
        AheadCount: 2,
        BehindCount: 1,
        StagedChanges:
        [
            new GitFileChange("src/B.cs", GitChangeStatus.Added, GitChangeStatus.Unmodified)
        ],
        UnstagedChanges:
        [
            new GitFileChange("src/A.cs", GitChangeStatus.Unmodified, GitChangeStatus.Modified),
            new GitFileChange("notes/todo.txt", GitChangeStatus.Unmodified, GitChangeStatus.Untracked)
        ]);

    private static GitFileDiff SideDiff(string path, bool staged, bool untracked, string added) => new(
        path,
        null,
        staged,
        false,
        untracked,
        [
            new GitDiffHunk(0, 0, 1, 1, "@@ -0,0 +1 @@",
            [
                new GitDiffLine(GitDiffLineKind.Added, null, 1, added)
            ])
        ]);

    private static GitFileDiff SampleDiff() => new(
        "src/A.cs",
        null,
        false,
        false,
        false,
        [
            new GitDiffHunk(1, 2, 1, 2, "@@ -1,2 +1,2 @@",
            [
                new GitDiffLine(GitDiffLineKind.Context, 1, 1, "keep"),
                new GitDiffLine(GitDiffLineKind.Added, null, 2, "added")
            ])
        ]);

    private (GitViewModel ViewModel, FakeGitService Git, FakeSettingsService Settings, FakeConfirmationService Confirmation, FakeClipboardService Clipboard) Create(FakeGitService? gitOverride = null)
    {
        var git = gitOverride ?? new FakeGitService { Status = SampleStatus(), DiffResult = SampleDiff() };
        var settings = new FakeSettingsService();
        var confirmation = new FakeConfirmationService();
        var clipboard = new FakeClipboardService();
        var viewModel = new GitViewModel(
            git,
            new FakeFolderPicker { Result = _repoPath },
            confirmation,
            new FakeTextPromptService(),
            new FakeProjectCatalog(),
            new EditorAreaViewModel(git, new FakeUiLogService()),
            Log,
            clipboard,
            Watcher,
            new FakeProjectWorkspaceService(),
            new FakeApplicationStateStore(),
            settings);
        return (viewModel, git, settings, confirmation, clipboard);
    }

    [Fact]
    public async Task Refresh_PopulatesChangesBranchesAndLog()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        git.Logs = [new GitCommitInfo("a".PadRight(40, '0'), "aaaaaaa", "initial", null, "A", "a@x", DateTimeOffset.UtcNow)];
        git.Branches = [new GitBranchInfo("main", true, "origin/main", 2, 1)];

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsRepository);
        Assert.Single(viewModel.StagedChanges);
        Assert.Equal(2, viewModel.UnstagedChanges.Count);
        Assert.Contains("main", viewModel.RepositorySummary);
        Assert.Contains("领先 2", viewModel.RepositorySummary);
        Assert.Contains("落后 1", viewModel.RepositorySummary);
        Assert.Single(viewModel.Branches);
        Assert.Single(viewModel.Logs);
        Assert.Equal(_repoPath, Assert.Single(git.StatusRequests));
    }

    [Fact]
    public async Task Refresh_EmptyRepositoryWithoutCommits_LoadsEmptyHistoryWithoutWarning()
    {
        // A freshly `git init`'d repo whose branch has no commits yet: `git log` reports
        // "does not have any commits yet". GitService treats that as an empty history, so the
        // refresh succeeds without logging a WARNING (the previous behavior).
        var git = new FakeGitService
        {
            Status = new GitRepositoryStatus(
                IsRepository: true,
                Branch: "main",
                Upstream: null,
                AheadCount: 0,
                BehindCount: 0,
                StagedChanges: [],
                UnstagedChanges: []),
            Branches = [new GitBranchInfo("main", true, null, 0, 0)],
            Logs = [],
        };
        var (viewModel, _, _, _, _) = Create(git);
        viewModel.RepositoryPath = _repoPath;

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsRepository);
        Assert.Empty(viewModel.Logs);
        Assert.NotNull(viewModel.LastOperationResult);
        Assert.Equal(OperationPhase.Succeeded, viewModel.LastOperationResult!.Phase);
        Assert.DoesNotContain(Log.Entries, entry =>
            entry.Message.Contains("加载提交历史失败", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Refresh_LogFailure_ReportsWarningAndKeepsRepositoryState()
    {
        var git = new FakeGitService
        {
            Status = new GitRepositoryStatus(
                IsRepository: true,
                Branch: "main",
                Upstream: null,
                AheadCount: 0,
                BehindCount: 0,
                StagedChanges: [],
                UnstagedChanges: []),
            Branches = [new GitBranchInfo("main", true, null, 0, 0)],
            Logs = [],
            LogException = new GitOperationException("git log failed: fatal: unable to read repository"),
        };
        var (viewModel, _, _, _, _) = Create(git);
        viewModel.RepositoryPath = _repoPath;

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsRepository);
        Assert.Empty(viewModel.Logs);
        Assert.Equal(OperationPhase.Succeeded, viewModel.LastOperationResult!.Phase);
        // A genuine git log failure stays visible in the log instead of being swallowed.
        Assert.Contains(Log.Entries, entry => entry.Level == "WARNING" &&
            entry.Message.Contains("加载提交历史失败", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Refresh_NonRepositoryShowsHint()
    {
        var (viewModel, _, _, _, _) = Create(new FakeGitService());
        viewModel.RepositoryPath = _repoPath;

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsRepository);
        Assert.Empty(viewModel.UnstagedChanges);
        Assert.Equal("未检测到 Git 仓库。", viewModel.RepositorySummary);
    }

    [Fact]
    public async Task InitializeRepository_ReactivatesCurrentProjectAndLoadsGitState()
    {
        var git = new FakeGitService
        {
            Status = GitRepositoryStatus.NotARepository,
            StatusAfterInitialization = SampleStatus(),
        };
        var workspace = new FakeProjectWorkspaceService();
        workspace.ActivateResultFactory = path => new ProjectWorkspaceContext(
            new ProjectAsset(Guid.NewGuid(), "Test", path, ProjectPathStatus.Available, 0, null, null, EnvironmentHealthStatus.Unknown),
            path,
            git.InitializedRepositoryPaths.Count > 0 ? path : null);
        var viewModel = new GitViewModel(
            git,
            new FakeFolderPicker { Result = _repoPath },
            new FakeConfirmationService(),
            new FakeTextPromptService(),
            new FakeProjectCatalog(),
            new EditorAreaViewModel(git, new FakeUiLogService()),
            Log,
            new FakeClipboardService(),
            Watcher,
            workspace,
            new FakeApplicationStateStore(),
            new FakeSettingsService());

        await workspace.ActivateAsync(_repoPath);
        Assert.True(viewModel.InitializeRepositoryCommand.CanExecute(null));

        await viewModel.InitializeRepositoryCommand.ExecuteAsync(null);

        Assert.Equal(_repoPath, Assert.Single(git.InitializedRepositoryPaths));
        Assert.Equal(new[] { _repoPath, _repoPath }, workspace.ActivatedPaths);
        Assert.True(viewModel.IsRepository);
        Assert.Equal(_repoPath, viewModel.RepositoryPath);
    }

    [Fact]
    public void InitializeRepository_IsUnavailableWithoutAnOpenProject()
    {
        var (viewModel, _, _, _, _) = Create(new FakeGitService());

        Assert.False(viewModel.InitializeRepositoryCommand.CanExecute(null));
    }

    [Fact]
    public async Task InitializeRepository_FailureLeavesWorkspaceAsNonRepository()
    {
        var git = new FakeGitService { InitializeException = new InvalidOperationException("git missing") };
        var workspace = new FakeProjectWorkspaceService();
        workspace.ActivateResultFactory = path => new ProjectWorkspaceContext(
            new ProjectAsset(Guid.NewGuid(), "Test", path, ProjectPathStatus.Available, 0, null, null, EnvironmentHealthStatus.Unknown),
            path,
            null);
        var viewModel = new GitViewModel(
            git,
            new FakeFolderPicker(),
            new FakeConfirmationService(),
            new FakeTextPromptService(),
            new FakeProjectCatalog(),
            new EditorAreaViewModel(git, new FakeUiLogService()),
            Log,
            new FakeClipboardService(),
            Watcher,
            workspace,
            new FakeApplicationStateStore(),
            new FakeSettingsService());

        await workspace.ActivateAsync(_repoPath);
        await viewModel.InitializeRepositoryCommand.ExecuteAsync(null);

        Assert.Equal(_repoPath, Assert.Single(git.InitializedRepositoryPaths));
        Assert.Single(workspace.ActivatedPaths);
        Assert.False(viewModel.IsRepository);
        Assert.Equal(OperationPhase.Failed, viewModel.LastOperationResult?.Phase);
    }

    // ===== Silent watcher-driven auto-refresh (VS Code SCM) =====

    [Fact]
    public async Task Refresh_AttachesWatcherForHealthyRepository()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.Contains(_repoPath, Watcher.AttachedPaths);
    }

    [Fact]
    public async Task Refresh_DetachesWatcherWhenNotARepository()
    {
        var (viewModel, _, _, _, _) = Create(new FakeGitService());
        viewModel.RepositoryPath = _repoPath;
        var detachesBefore = Watcher.DetachCalls;

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.True(Watcher.DetachCalls > detachesBefore);
        Assert.Empty(Watcher.AttachedPaths);
    }

    [Fact]
    public void ChangingRepositoryPath_DetachesWatcher()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        var detachesBefore = Watcher.DetachCalls;

        viewModel.RepositoryPath = Path.Combine(_repoPath, "other");

        Assert.Equal(detachesBefore + 1, Watcher.DetachCalls);
    }

    [Fact]
    public async Task WatcherChange_TriggersExactlyOneSilentRefresh()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);
        GitRepositoryStatus? refreshed = null;
        viewModel.StatusRefreshed += (_, status) => refreshed = status;
        var statusCallsBefore = git.StatusRequests.Count;
        var logEntriesBefore = Log.Entries.Count;
        var statusMessageBefore = viewModel.StatusMessage;
        var operationBefore = viewModel.CurrentOperation; // the manual refresh's terminal state

        Watcher.RaiseChangesDetected();

        Assert.Equal(statusCallsBefore + 1, git.StatusRequests.Count);
        Assert.NotNull(refreshed);
        Assert.Same(operationBefore, viewModel.CurrentOperation); // silent: no new operation banner
        Assert.Equal(statusMessageBefore, viewModel.StatusMessage);
        Assert.Equal(logEntriesBefore, Log.Entries.Count);
        Assert.True(Watcher.SuppressionWindows > 0);
    }

    [Fact]
    public async Task SilentRefresh_WithIdenticalData_RaisesNoCollectionEvents()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        git.Logs = [new GitCommitInfo("a".PadRight(40, '0'), "aaaaaaa", "initial", null, "A", "a@x", DateTimeOffset.UtcNow)];
        git.Branches = [new GitBranchInfo("main", true, "origin/main", 2, 1)];
        await viewModel.RefreshCommand.ExecuteAsync(null);

        // After the silent refresh returns identical data no list may repaint (flicker guard):
        // zero collection events and the same graph row instances.
        var collectionEvents = 0;
        viewModel.StagedChanges.CollectionChanged += (_, _) => collectionEvents++;
        viewModel.UnstagedChanges.CollectionChanged += (_, _) => collectionEvents++;
        viewModel.Logs.CollectionChanged += (_, _) => collectionEvents++;
        viewModel.LogRows.CollectionChanged += (_, _) => collectionEvents++;
        viewModel.Branches.CollectionChanged += (_, _) => collectionEvents++;
        viewModel.Stashes.CollectionChanged += (_, _) => collectionEvents++;
        viewModel.OutgoingCommits.CollectionChanged += (_, _) => collectionEvents++;
        viewModel.IncomingCommits.CollectionChanged += (_, _) => collectionEvents++;
        var rowsBefore = viewModel.LogRows.ToArray();
        var statusCallsBefore = git.StatusRequests.Count;

        Watcher.RaiseChangesDetected();

        Assert.Equal(statusCallsBefore + 1, git.StatusRequests.Count); // the refresh did run
        Assert.Equal(0, collectionEvents);
        Assert.Equal(rowsBefore, viewModel.LogRows);
    }

    [Fact]
    public async Task SilentRefresh_HeadUnchanged_RunsStatusOnly()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        git.Logs = [new GitCommitInfo("a".PadRight(40, '0'), "aaaaaaa", "initial", null, "A", "a@x", DateTimeOffset.UtcNow)];
        git.Branches = [new GitBranchInfo("main", true, "origin/main", 2, 1)];
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(1, git.LogCalls); // the manual refresh ran one full load
        Assert.Equal(1, git.BranchCalls);
        Assert.Equal(1, git.StashListCalls);
        var statusCallsBefore = git.StatusRequests.Count;

        Watcher.RaiseChangesDetected();

        // HEAD did not move (no .git in the temp tree → signature stays null): the quiet
        // refresh stays status-only and skips branches / history / stashes entirely.
        Assert.Equal(statusCallsBefore + 1, git.StatusRequests.Count);
        Assert.Equal(1, git.LogCalls);
        Assert.Equal(1, git.BranchCalls);
        Assert.Equal(1, git.StashListCalls);
    }

    [Fact]
    public async Task SilentRefresh_HeadMoved_EscalatesToFullReload()
    {
        // Real .git/HEAD + ref files inside the temp worktree drive the HEAD signature.
        var gitDirectory = Path.Combine(_repoPath, ".git");
        Directory.CreateDirectory(Path.Combine(gitDirectory, "refs", "heads"));
        File.WriteAllText(Path.Combine(gitDirectory, "HEAD"), "ref: refs/heads/main");
        var referenceFile = Path.Combine(gitDirectory, "refs", "heads", "main");
        File.WriteAllText(referenceFile, new string('a', 40));

        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        git.Logs = [new GitCommitInfo("a".PadRight(40, '0'), "aaaaaaa", "initial", null, "A", "a@x", DateTimeOffset.UtcNow)];
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(1, git.LogCalls);

        File.WriteAllText(referenceFile, new string('b', 40)); // an external commit moved HEAD

        Watcher.RaiseChangesDetected();

        Assert.Equal(2, git.LogCalls); // escalated to a full reload
        Assert.Equal(2, git.BranchCalls);
    }

    [Fact]
    public async Task SilentRefresh_RemoteRefMoved_EscalatesToFullReloadWhenHeadIsUnchanged()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        git.Logs = [new GitCommitInfo("a".PadRight(40, '0'), "aaaaaaa", "initial", null, "A", "a@x", DateTimeOffset.UtcNow)];
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(1, git.LogCalls);
        Assert.Equal(2, git.OutgoingCommitsCalls + git.IncomingCommitsCalls);

        // A successful `git push --force-with-lease` moves refs/remotes/<remote>/<branch>, while
        // local HEAD remains unchanged. The graph still needs a full reload to remove the old
        // outgoing/incoming branch and redraw its synchronization boundary.
        Watcher.RaiseChangesDetected(headOrRefsChanged: true);

        Assert.Equal(2, git.LogCalls);
        Assert.Equal(2, git.BranchCalls);
        Assert.Equal(4, git.OutgoingCommitsCalls + git.IncomingCommitsCalls);
    }

    // ===== G7: 折叠区段不发 git 进程,展开后懒加载补齐 =====

    private static async Task WaitUntilAsync(Func<bool> condition, string failure, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(15);
        }

        Assert.True(condition(), failure);
    }

    [Fact]
    public async Task CollapsedGraphSection_SkipsLogAndRemoteProcesses_LazyLoadsOnExpand()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        git.Logs = [new GitCommitInfo("a".PadRight(40, '0'), "aaaaaaa", "initial", null, "A", "a@x", DateTimeOffset.UtcNow)];
        git.Branches = [new GitBranchInfo("main", true, "origin/main", 2, 1)];
        // 首次打开:图视图默认展开 → 历史照常加载(打开仓库时 VM 会强制展开图分区)。
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(1, git.LogCalls);
        Assert.Equal(2, git.OutgoingCommitsCalls + git.IncomingCommitsCalls); // 上游存在 → 传入/传出照常拉取

        // 用户折叠图分区后再次全量重载:log / 传入传出 子进程整段跳过,结果保留旧数据。
        viewModel.IsGraphViewExpanded = false;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(1, git.LogCalls);
        Assert.Equal(2, git.OutgoingCommitsCalls + git.IncomingCommitsCalls);
        Assert.Single(viewModel.Logs); // 折叠期间列表保留上次内容

        // 展开 → 懒加载补齐历史。
        viewModel.IsGraphViewExpanded = true;

        await WaitUntilAsync(() => git.LogCalls == 2, "展开图分区后应懒加载一次提交历史");
        Assert.Single(viewModel.Logs);
        Assert.Equal(4, git.OutgoingCommitsCalls + git.IncomingCommitsCalls);
    }

    [Fact]
    public async Task CollapsedChangesView_SkipsStashProcess_LazyLoadsOnExpand()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        git.Logs = [new GitCommitInfo("a".PadRight(40, '0'), "aaaaaaa", "initial", null, "A", "a@x", DateTimeOffset.UtcNow)];
        git.Stashes = [new GitStashInfo(0, "wip")];
        viewModel.IsChangesViewExpanded = false;

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(0, git.StashListCalls); // 更改视图折叠 → stash 子进程跳过
        Assert.Equal(1, git.LogCalls); // 图视图仍展开 → 历史照常加载

        viewModel.IsChangesViewExpanded = true;

        await WaitUntilAsync(() => git.StashListCalls == 1, "展开更改视图后应懒加载一次贮藏列表");
        Assert.Single(viewModel.Stashes);
    }

    [Fact]
    public void WatcherChange_WhileBusy_DefersUntilOperationCompletes()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        viewModel.IsBusy = true;
        var statusCallsBefore = git.StatusRequests.Count;

        Watcher.RaiseChangesDetected();

        Assert.Equal(statusCallsBefore, git.StatusRequests.Count);

        viewModel.IsBusy = false;

        Assert.Equal(statusCallsBefore + 1, git.StatusRequests.Count);
    }

    [Fact]
    public async Task WatcherChanges_WhileRefreshInFlight_MergeIntoOneFollowUp()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var git = new FakeGitService { Status = SampleStatus(), DiffResult = SampleDiff(), StatusGate = gate.Task };
        var (viewModel, _, _, _, _) = Create(git);
        viewModel.RepositoryPath = _repoPath;

        Watcher.RaiseChangesDetected(); // starts the in-flight refresh (blocked on the gate)
        Watcher.RaiseChangesDetected(); // merges into the pending slot
        Watcher.RaiseChangesDetected(); // still merges (no second flight)

        Assert.Single(git.StatusRequests);

        gate.SetResult();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (git.StatusRequests.Count < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(2, git.StatusRequests.Count); // in-flight + exactly one merged follow-up
    }

    [Fact]
    public async Task WatcherChanges_MidFlightCatchUp_LandsWithinOneMinimumInterval()
    {
        // 更改栏"未及时监听到更改"的回归防线:落在静默刷新在途期间(或刚结束后的冷却窗内)的
        // 变更,其补刷必须在"一个最小间隔 + 一次状态读取"内落地。旧实现把最小间隔写死为 2000ms,
        // 让这条链最长达到 3-4s。
        // 这里不再断言"跑得比 1900ms 快"(负载稍高的 CI 上必挂),而是把间隔注入成 50ms,
        // 断言补刷在一个宽松的 1s 预算内落地 —— 若有人再把间隔写死回 2000ms,注入被忽略,
        // 实测耗时必然突破 1s,回归仍会被抓住。
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var git = new FakeGitService { Status = SampleStatus(), DiffResult = SampleDiff(), StatusGate = gate.Task };
        var (viewModel, _, _, _, _) = Create(git);
        viewModel.RepositoryPath = _repoPath;
        viewModel.QuietRefreshMinimumIntervalMs = 50;

        Watcher.RaiseChangesDetected(); // in-flight, blocked on the gate
        Watcher.RaiseChangesDetected(); // merges into the pending slot
        Assert.Single(git.StatusRequests);

        gate.SetResult();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (git.StatusRequests.Count < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }
        stopwatch.Stop();

        Assert.Equal(2, git.StatusRequests.Count);
        Assert.True(stopwatch.ElapsedMilliseconds < 1000,
            $"mid-flight catch-up took {stopwatch.ElapsedMilliseconds}ms; expected < 1000ms with a 50ms interval");
    }

    [Fact]
    public async Task WatcherBurstsInsideMinimumInterval_CoalesceToOneDeferredRefresh()
    {
        // G1 (VS Code throttle + post-completion cooldown): a burst that lands inside the minimum
        // interval after the last silent refresh must not start a fresh status; it is recorded as
        // pending and run exactly once, when the interval elapses.
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        var before = git.StatusRequests.Count;

        Watcher.RaiseChangesDetected(); // first burst: no prior silent refresh → runs immediately
        Assert.Equal(before + 1, git.StatusRequests.Count);

        Watcher.RaiseChangesDetected(); // inside the cooldown window
        Watcher.RaiseChangesDetected(); // still inside the window — merges into the same pending slot
        Assert.Equal(before + 1, git.StatusRequests.Count);

        var deadline = DateTime.UtcNow.AddSeconds(viewModel.QuietRefreshMinimumIntervalMs / 1000 + 3);
        while (git.StatusRequests.Count < before + 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.Equal(before + 2, git.StatusRequests.Count); // exactly one merged catch-up refresh
    }

    [Fact]
    public async Task WatcherDrivenSilentRefresh_ListsEveryUntrackedFileInNewFolders()
    {
        // 新建文件夹中的新文件必须在读取里逐个列出:--untracked-files=normal 会把整个新目录折叠成
        // "? dir/" 单条目,更改列表渲染成空名文件行,且无法对其中文件单独暂存/丢弃。
        var git = new FakeGitService { Status = SampleStatus(), DiffResult = SampleDiff() };
        var (viewModel, _, _, _, _) = Create(git);
        viewModel.RepositoryPath = _repoPath;

        Watcher.RaiseChangesDetected(); // 首次:无已加载状态 → 全量加载
        var deadline = DateTime.UtcNow.AddSeconds(viewModel.QuietRefreshMinimumIntervalMs / 1000 + 3);
        while (viewModel.UnstagedChanges.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.True(viewModel.UnstagedChanges.Count > 0, "首次静默刷新未完成");
        // 首屏快路径先发 -unormal(见 GitViewModelTests.FirstLoad_CollapsedUntrackedDirectory_...):
        // 该快照没有折叠任何未跟踪目录时与 -uall 逐条等价,因此这里已经是完整的列表。
        Assert.False(git.StatusOptionRequests[0].IncludeAllUntracked, "首屏必须先发便宜的 -unormal 摘要");

        Watcher.RaiseChangesDetected(); // HEAD 未变 → 轻量静默刷新路径
        deadline = DateTime.UtcNow.AddSeconds(viewModel.QuietRefreshMinimumIntervalMs / 1000 + 3);
        while (git.StatusRequests.Count < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.Equal(2, git.StatusRequests.Count);
        Assert.True(git.IncludeAllUntrackedRequests[^1],
            "轻量静默刷新不得折叠未跟踪目录:新建文件夹中的新文件必须以单文件出现在更改列表");
    }

    [Fact]
    public async Task FirstLoad_CollapsedUntrackedDirectory_IsRefinedByAnAllUntrackedRead()
    {
        // 首屏用 -unormal:未跟踪目录会被折叠成 "? newdir/" 单条目。折叠条目不能作为最终状态发布
        // (空名文件行,且无法单文件暂存/丢弃),所以同一轮之后必须补一次 -uall 静默刷新,把明细换成
        // 逐文件条目;补齐读取不再允许写回索引(那是前台加载的责任)。
        var git = new FakeGitService
        {
            Status = new GitRepositoryStatus(true, "main", null, 0, 0, [],
            [
                new GitFileChange("newdir/inner/n0.txt", GitChangeStatus.Unmodified, GitChangeStatus.Untracked),
                new GitFileChange("notes/todo.txt", GitChangeStatus.Unmodified, GitChangeStatus.Untracked),
            ]),
            NormalUntrackedStatus = new GitRepositoryStatus(true, "main", null, 0, 0, [],
            [
                new GitFileChange("newdir/", GitChangeStatus.Unmodified, GitChangeStatus.Untracked),
                new GitFileChange("notes/todo.txt", GitChangeStatus.Unmodified, GitChangeStatus.Untracked),
            ]),
        };
        var (viewModel, _, _, _, _) = Create(git);
        viewModel.RepositoryPath = _repoPath;

        await viewModel.RefreshCommand.ExecuteAsync(null);

        // 首屏快照里折叠的 newdir/ 不会发布(空名文件行);随后的一次静默刷新用 -uall 换成逐文件条目。
        // 轮询只读 Count/集合计数:发布发生在没有同步上下文的续延线程上,枚举集合会撞上并发修改。
        await WaitUntilAsync(() => viewModel.UnstagedChanges.Count == 2,
            "折叠的未跟踪目录没有被 -uall 补齐");
        Assert.DoesNotContain(viewModel.UnstagedChanges.ToArray(), change => change.Path == "newdir/");
        Assert.Contains(viewModel.UnstagedChanges.ToArray(), change => change.Path == "newdir/inner/n0.txt");
        Assert.Collection(
            git.StatusOptionRequests,
            first =>
            {
                Assert.False(first.IncludeAllUntracked);
                Assert.True(first.AllowIndexWriteBack, "首屏读取必须允许 git 写回索引");
            },
            second =>
            {
                Assert.True(second.IncludeAllUntracked);
                Assert.False(second.AllowIndexWriteBack);
            });
    }

    [Fact]
    public async Task FullLoad_AllowsIndexWriteBack_SilentRefreshDoesNot()
    {
        // 前台加载允许 git 把这次读取算出的 stat/哈希写回 .git/index:否则每次读取都要重算整棵工作树
        // (实测 6 万跟踪文件、mtime 全部变化时每次约 4 秒,允许写回后第一次 4 秒、之后 0.1 秒)。
        // 静默刷新不允许:它最高每 500ms 一次,自己写索引会被 watcher 反过来触发下一轮刷新。
        var git = new FakeGitService { Status = SampleStatus(), DiffResult = SampleDiff() };
        var (viewModel, _, _, _, _) = Create(git);
        viewModel.RepositoryPath = _repoPath;

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.True(git.StatusOptionRequests[0].AllowIndexWriteBack);

        Watcher.RaiseChangesDetected();
        await WaitUntilAsync(() => git.StatusOptionRequests.Count >= 2, "静默刷新没有发生");
        Assert.False(git.StatusOptionRequests[^1].AllowIndexWriteBack);
    }

    [Fact]
    public async Task WatcherOverflow_DoesNotEscalateToFullLoad()
    {
        // watcher 缓冲溢出/监视器错误(isUnknown)只意味着"丢掉了具体路径",不代表 HEAD 移动:
        // 状态读取本身就是权威快照,不该为此付出 status + 2×for-each-ref + log + stash + 两次
        // range log 的全量代价。HEAD 真的移动时仍由 HEAD 签名比较升级(见
        // SilentRefresh_HeadMoved_EscalatesToFullReload)。
        var git = new FakeGitService { Status = SampleStatus(), DiffResult = SampleDiff() };
        var (viewModel, _, _, _, _) = Create(git);
        viewModel.RepositoryPath = _repoPath;
        git.Logs = [new GitCommitInfo("a".PadRight(40, '0'), "aaaaaaa", "initial", null, "A", "a@x", DateTimeOffset.UtcNow)];
        git.Branches = [new GitBranchInfo("main", true, "origin/main", 2, 1)];
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(1, git.LogCalls);
        Assert.Equal(1, git.BranchCalls);

        Watcher.RaiseChangesDetected(isUnknown: true);

        await WaitUntilAsync(() => git.StatusRequests.Count >= 2, "溢出后的状态刷新没有发生");
        Assert.Equal(1, git.LogCalls);
        Assert.Equal(1, git.BranchCalls);
        Assert.Equal(1, git.StashListCalls);
    }

    [Fact]
    public async Task FileSystemMonitorSetting_PassesCoreFsmonitorToStatusReads()
    {
        // git.fsmonitor 默认关闭:打开它意味着 git 会为该仓库启动后台监视守护进程
        // (git fsmonitor--daemon + .git/fsmonitor--daemon),必须由用户显式选择。
        var git = new FakeGitService { Status = SampleStatus(), DiffResult = SampleDiff() };
        var (viewModel, _, settings, _, _) = Create(git);
        // 设置会话由首次激活打开(BindScopedSettingsAsync),之后提交的设置变更才会到达 VM。
        await viewModel.ActivateAsync();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.DoesNotContain(git.StatusOptionRequests, options => options.EnableFileSystemMonitor);

        var baseline = await settings.GetSnapshotAsync(new Nornia.Desktop.Configuration.SettingsContext());
        var commit = await settings.CommitAsync(Nornia.Desktop.Configuration.SettingsTransaction.Set(
            baseline,
            Nornia.Desktop.Configuration.SettingScope.User,
            Nornia.Desktop.Configuration.BuiltInSettingsCatalog.GitFileSystemMonitor,
            true));
        Assert.Equal(Nornia.Desktop.Configuration.SettingsCommitStatus.Success, commit.Status);

        await WaitUntilAsync(
            () => git.StatusOptionRequests.Any(options => options.EnableFileSystemMonitor),
            "打开 git.fsmonitor 后 status 读取没有带上 -c core.fsmonitor=true");
    }

    [Fact]
    public void PostOperationCatchUp_BypassesMinimumInterval()
    {
        // A silent refresh just completed (cooldown active). A watcher burst that arrives while a
        // user operation is busy must catch up the moment the operation finishes — not after the
        // cooldown, so the UI never lags a completed user operation by the throttle window.
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        var before = git.StatusRequests.Count;

        Watcher.RaiseChangesDetected(); // silent refresh #1 (immediate: none before it)
        Assert.Equal(before + 1, git.StatusRequests.Count);

        viewModel.IsBusy = true;
        Watcher.RaiseChangesDetected(); // recorded as pending while busy
        Assert.Equal(before + 1, git.StatusRequests.Count);

        viewModel.IsBusy = false; // operation completes → catch-up refresh bypasses the cooldown
        Assert.Equal(before + 2, git.StatusRequests.Count);
    }

    [Fact]
    public async Task ConfiguredConstructor_RefreshesRepository()
    {
        var git = new FakeGitService { Status = SampleStatus(), DiffResult = SampleDiff() };
        var viewModel = new GitViewModel(
            git,
            new FakeFolderPicker { Result = _repoPath },
            new FakeConfirmationService(),
            new FakeTextPromptService(),
            new FakeProjectCatalog(),
            new EditorAreaViewModel(git, new FakeUiLogService()),
            new FakeUiLogService(),
            new FakeClipboardService(),
            new FakeGitRepositoryWatcher(),
            new FakeProjectWorkspaceService(),
            new FakeApplicationStateStore(),
            new FakeSettingsService());
        viewModel.RepositoryPath = _repoPath;

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsRepository);
        Assert.Equal(2, viewModel.UnstagedChanges.Count);
    }

    [Fact]
    public async Task SelectingChange_RaisesDiffOpenRequested()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        GitDiffRequest? requested = null;
        viewModel.DiffOpenRequested += (_, request) => requested = request;
        viewModel.SelectedUnstagedChange = viewModel.UnstagedChanges.First(change => change.Path == "src/A.cs");

        Assert.NotNull(requested);
        Assert.Equal("src/A.cs", requested!.Path);
        Assert.Equal(_repoPath, requested.RepositoryPath);
        Assert.False(requested.IsStaged);
        Assert.False(requested.IsUntracked);
        Assert.True(requested.IsPreview); // 更改页单击 = 预览 diff(VS Code SCM 语义)
    }

    [Fact]
    public async Task Commit_RequiresStagedChangesAndMessage()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.False(viewModel.CanCommit); // no message yet
        viewModel.CommitMessage = "fix: something";
        Assert.True(viewModel.CanCommit);

        await viewModel.CommitCommand.ExecuteAsync(null);

        Assert.Equal("fix: something", Assert.Single(git.CommitMessages));
        Assert.Equal(string.Empty, viewModel.CommitMessage);
    }

    [Fact]
    public async Task DiscardChange_RequiresConfirmation()
    {
        var (viewModel, git, _, confirmation, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        var change = viewModel.UnstagedChanges[0];
        confirmation.Result = false;
        viewModel.DiscardChangeCommand.Execute(change);
        await WaitUntilAsync(() => viewModel.LastOperationResult is not null);
        Assert.Empty(git.DiscardedPaths);

        confirmation.Result = true;
        await viewModel.DiscardChangeCommand.ExecuteAsync(change);
        Assert.Contains(change.Path, git.DiscardedPaths);
    }

    [Fact]
    public async Task StageAndUnstageAll_RouteToService()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.True(viewModel.StageAllCommand.CanExecute(null));
        await viewModel.StageAllCommand.ExecuteAsync(null);
        Assert.Contains("*", git.StagedPaths);

        Assert.True(viewModel.UnstageAllCommand.CanExecute(null));
        await viewModel.UnstageAllCommand.ExecuteAsync(null);
        Assert.Contains("*", git.UnstagedPaths);
    }

    [Fact]
    public async Task StageChange_RefreshesStatusOnlyAndKeepsMetadataCached()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);
        var statusRequests = git.StatusRequests.Count;
        var branchCalls = git.BranchCalls;
        var logCalls = git.LogCalls;
        var stashListCalls = git.StashListCalls;
        var change = viewModel.UnstagedChanges[0];

        await viewModel.StageChangeCommand.ExecuteAsync(change);

        Assert.Equal(statusRequests + 1, git.StatusRequests.Count);
        Assert.Equal(branchCalls, git.BranchCalls);
        Assert.Equal(logCalls, git.LogCalls);
        Assert.Equal(stashListCalls, git.StashListCalls);
        Assert.True(Watcher.OperationSuppressions > 0);
    }

    [Fact]
    public async Task PerRowButtons_EnableByTheirOwnItemNotSelection()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        var staged = viewModel.StagedChanges[0];
        var unstaged = viewModel.UnstagedChanges[0];
        viewModel.SelectedUnstagedChange = null; // regression: buttons must not depend on the selection

        Assert.True(viewModel.UnstageChangeCommand.CanExecute(staged));
        Assert.False(viewModel.UnstageChangeCommand.CanExecute(unstaged));
        Assert.True(viewModel.StageChangeCommand.CanExecute(unstaged));
        Assert.False(viewModel.StageChangeCommand.CanExecute(staged));
        // 丢弃只允许未暂存内容(已暂存需先取消暂存,不能直接丢弃)
        Assert.False(viewModel.DiscardChangeCommand.CanExecute(staged));
        Assert.True(viewModel.DiscardChangeCommand.CanExecute(unstaged));
    }

    [Fact]
    public async Task UnstageChange_ExecutesWithoutPriorSelection()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);
        var staged = viewModel.StagedChanges[0];
        viewModel.SelectedStagedChange = null;

        await viewModel.UnstageChangeCommand.ExecuteAsync(staged);

        Assert.Contains(staged.Path, git.UnstagedPaths);
    }

    [Fact]
    public async Task OpenRepository_PicksFolderAndRefreshesStatus()
    {
        var (viewModel, git, _, _, _) = Create();

        // 目录选择器返回仓库路径后激活项目工作区;工作区上下文把仓库路径供给 SCM 面板(等价于 ApplyWorkspaceContextAsync)。
        viewModel.OpenRepositoryCommand.Execute(null);
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(_repoPath, viewModel.RepositoryPath);
        Assert.Contains(_repoPath, git.StatusRequests);
    }

    [Fact]
    public async Task ExpandingLargeCommit_PublishesFilesOnceAndReusesCache()
    {
        var (vm, git, _, _, _) = Create();
        vm.RepositoryPath = _repoPath;
        git.Logs = [new GitCommitInfo("b".PadRight(40, '0'), "bbbbbbb", "large", null, "A", "a@x", DateTimeOffset.UtcNow)];
        git.CommitFiles = Enumerable.Range(0, 5000).Select(i =>
            new GitFileChange($"src/file{i:D5}.cs", GitChangeStatus.Modified, GitChangeStatus.Unmodified)).ToArray();
        await vm.RefreshCommand.ExecuteAsync(null);
        var row = vm.LogRows[^1];
        var notifications = 0;
        row.Files.CollectionChanged += (_, _) => notifications++;
        await vm.ToggleLogRowCommand.ExecuteAsync(row);
        Assert.Equal(5000, row.Files.Count);
        Assert.Equal(1, notifications);
        Assert.Same(row, row.Files[^1].Row);
        await vm.ToggleLogRowCommand.ExecuteAsync(row);
        await vm.ToggleLogRowCommand.ExecuteAsync(row);
        Assert.Equal(1, git.CommitFileListCalls);
        Assert.Equal(1, notifications);
    }

    [Fact]
    public async Task ExpandingLogRow_LoadsFilesOnceAndFileClickRaisesDiffOpenRequested()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        git.Logs = [new GitCommitInfo("b".PadRight(40, '0'), "bbbbbbb", "docs", null, "A", "a@x", DateTimeOffset.UtcNow)];
        await viewModel.RefreshCommand.ExecuteAsync(null);
        git.CommitFiles = [new GitFileChange("docs/readme.md", GitChangeStatus.Modified, GitChangeStatus.Unmodified)];

        var row = viewModel.LogRows[^1];
        Assert.False(row.IsExpanded);
        Assert.Equal(0, git.CommitFileListCalls); // 未展开不请求文件清单(懒加载)

        viewModel.ToggleLogRowCommand.Execute(row);

        await WaitUntilAsync(() => row.IsLoaded);
        Assert.True(row.IsExpanded);
        Assert.Single(row.Files);
        Assert.Equal(1, git.CommitFileListCalls); // 同一提交只加载一次
        Assert.Equal([row.Commit.Hash], git.CommitFileListRequests);

        // 折叠再展开:不再请求(缓存)
        viewModel.ToggleLogRowCommand.Execute(row);
        Assert.False(row.IsExpanded);
        viewModel.ToggleLogRowCommand.Execute(row);
        Assert.True(row.IsExpanded);
        Assert.Equal(1, git.CommitFileListCalls);

        GitDiffRequest? requested = null;
        viewModel.DiffOpenRequested += (_, request) => requested = request;
        viewModel.OpenLogFileDiffCommand.Execute(row.Files[0]);

        Assert.NotNull(requested);
        Assert.Equal("docs/readme.md", requested!.Path);
        Assert.Equal(row.Commit.Hash, requested.CommitHash);
        Assert.False(requested.IsPreview); // 历史页的提交文件 diff 非预览(与更改页单击区分)
    }

    [Fact]
    public async Task SelectingInOneChangeList_KeepsSelectionsIndependent()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        var unstaged = viewModel.UnstagedChanges.First(change => change.Path == "src/A.cs");
        viewModel.SelectedUnstagedChange = unstaged;

        // The two change lists must keep independent selections (a single shared TwoWay SelectedItem
        // would have the staged list push null back and clear the unstaged row highlight).
        Assert.Same(unstaged, viewModel.SelectedUnstagedChange);
        Assert.Null(viewModel.SelectedStagedChange);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not met in time.");
            }

            await Task.Delay(10);
        }
    }

    // ===== Collapsible-section state (session-only, mirrors the change counts until the user toggles) =====

    [Fact]
    public async Task SectionState_InitialExpansionFollowsChangeCounts()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsUnstagedSectionExpanded);   // 2 unstaged changes
        Assert.True(viewModel.IsStagedSectionExpanded);     // 1 staged change
        Assert.False(viewModel.IsBranchesSectionExpanded);  // branches start collapsed
        Assert.True(viewModel.IsLogSectionExpanded);        // log starts expanded
    }

    [Fact]
    public async Task ToggleSection_KeepsUserChoiceAcrossRefresh()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsUnstagedSectionExpanded);

        viewModel.ToggleSectionCommand.Execute("unstaged");
        Assert.False(viewModel.IsUnstagedSectionExpanded);

        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.False(viewModel.IsUnstagedSectionExpanded); // user collapse survives refresh
    }

    [Fact]
    public async Task StagedSection_AutoCollapsesWhenStagedCountDropsToZero()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsStagedSectionExpanded);

        git.Status = SampleStatus() with { StagedChanges = [] };
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.False(viewModel.IsStagedSectionExpanded);
    }

    [Fact]
    public async Task ToggleLogRow_EmptyCommitShowsNoFilesPlaceholder()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        git.Logs = [new GitCommitInfo("a".PadRight(40, '0'), "aaaaaaa", "root", null, "A", "a@x", DateTimeOffset.UtcNow)];
        await viewModel.RefreshCommand.ExecuteAsync(null);

        var row = viewModel.LogRows[^1];
        Assert.False(row.HasNoFiles);
        viewModel.ToggleLogRowCommand.Execute(row);
        await WaitUntilAsync(() => row.IsLoaded);

        Assert.True(row.IsExpanded);
        Assert.True(row.IsLoaded);
        Assert.True(row.HasNoFiles); // 空提交(根提交)展开后显示"无文件更改"占位
        Assert.Empty(row.Files);
    }

    [Fact]
    public void LogRowToolTipText_ContainsAuthorTimeAndFullMessage()
    {
        var commit = new GitCommitInfo(
            "a".PadRight(40, '0'), "aaaaaaa", "fix: subject", "body line 1\nbody line 2",
            "张三", "zhang@example.com", new DateTimeOffset(2024, 6, 1, 12, 30, 0, TimeSpan.FromHours(8)));
        var row = new GitLogRow(commit, null);

        var text = row.ToolTipText;
        Assert.Contains("提交: aaaaaaa", text);
        Assert.Contains("提交人: 张三 <zhang@example.com>", text);
        Assert.Contains("提交时间: 2024-06-01 12:30", text);
        Assert.Contains("fix: subject", text);
        Assert.Contains("body line 1", text);
        Assert.Contains("body line 2", text);

        // %s 会把没有空行分隔的标题和列表折叠为一行；悬浮窗应优先显示 %B 原文。
        var rawMessage = "fix: subject\n- body line 1\n- body line 2";
        var rawRow = new GitLogRow(commit with { Message = rawMessage }, null);
        Assert.Equal(rawMessage, rawRow.FullMessage);
        Assert.EndsWith(rawMessage, rawRow.ToolTipText);

        // 无 body 时提示不追加空行
        var withoutBody = new GitLogRow(commit with { Body = null }, null).ToolTipText;
        Assert.DoesNotContain("\n\n", withoutBody.TrimEnd('\n'));
    }

    [Fact]
    public void LogRow_FormatsCommitAgeAndTagBadge()
    {
        var now = new DateTimeOffset(2025, 1, 10, 12, 0, 0, TimeSpan.FromHours(8));
        var commit = new GitCommitInfo(
            "a".PadRight(40, '0'), "aaaaaaa", "release", null, "张三", "zhang@example.com",
            now.AddDays(-2), Refs: [new GitRefInfo("v1.2.0", GitRefKind.Tag)]);
        var row = new GitLogRow(commit, null);

        Assert.Equal("2 天前", GitLogRow.FormatCommitAge(commit.AuthorDate, now));
        Assert.Equal("v1.2.0", Assert.Single(row.RefBadges).Name);
        Assert.Equal(Codicons.Tag, row.RefBadges[0].Glyph);
        Assert.Equal("InfoAccentBrush", row.RefBadges[0].ColorKey);
        Assert.Contains("距今", row.ToolTipText);
    }

    // ===== Multi-select + clipboard copy commands =====

    [Fact]
    public async Task CopyChangePaths_JoinsMultiSelectionWithoutTrailingNewline()
    {
        var (viewModel, _, _, _, clipboard) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.False(viewModel.CopyChangePathsCommand.CanExecute(null));

        viewModel.SelectedUnstagedChanges.Add(viewModel.UnstagedChanges[0]);
        viewModel.SelectedUnstagedChanges.Add(viewModel.UnstagedChanges[1]);
        Assert.True(viewModel.CopyChangePathsCommand.CanExecute(null));

        viewModel.CopyChangePathsCommand.Execute(null);
        Assert.Equal(string.Join(Environment.NewLine, viewModel.UnstagedChanges.Select(item => item.Path)), clipboard.LastText);
    }

    [Fact]
    public async Task CopyCommands_ShareThePlainTextRowFormattingRules()
    {
        var (viewModel, git, _, _, clipboard) = Create();
        viewModel.RepositoryPath = _repoPath;
        git.Logs = [new GitCommitInfo("a".PadRight(40, '0'), "aaaaaaa", "initial", null, "A", "a@x", DateTimeOffset.UtcNow)];
        git.Branches = [new GitBranchInfo("main", true, "origin/main", 2, 1)];
        git.CommitFiles = [new GitFileChange("src/A.cs", GitChangeStatus.Added, GitChangeStatus.Unmodified)];
        await viewModel.RefreshCommand.ExecuteAsync(null);

        viewModel.SelectedBranches.Add(viewModel.Branches[0]);
        viewModel.CopyBranchNamesCommand.Execute(null);
        Assert.Equal("main", clipboard.LastText);

        // 同步边界分列在历史两端；按普通提交行选择，不依赖其在列表中的固定索引。
        viewModel.SelectedCommits.Add(Assert.Single(viewModel.LogRows, row => !row.IsSyncBoundary));
        viewModel.CopyCommitHashesCommand.Execute(null);
        Assert.Equal("a".PadRight(40, '0'), clipboard.LastText);

        viewModel.CopyCommitSubjectsCommand.Execute(null);
        Assert.Equal("initial", clipboard.LastText);

        // 展开行内文件:复制单个文件路径
        viewModel.CopyLogFilePathCommand.Execute(new LogFileRow(
            Assert.Single(viewModel.LogRows, row => !row.IsSyncBoundary), git.CommitFiles[0]));
        Assert.Equal("src/A.cs", clipboard.LastText);
    }

    // ===== Selected-rows git operations: ONE git call, CanExecute bound to the selection =====

    [Fact]
    public async Task StageSelectedChanges_StagesAllPathsInOneCall()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        viewModel.SelectedUnstagedChanges.Add(viewModel.UnstagedChanges[0]);
        viewModel.SelectedUnstagedChanges.Add(viewModel.UnstagedChanges[1]);
        Assert.True(viewModel.StageSelectedChangesCommand.CanExecute(null));

        await viewModel.StageSelectedChangesCommand.ExecuteAsync(null);
        Assert.Equal(1, git.StageCalls);
        Assert.Equal(viewModel.UnstagedChanges.Select(item => item.Path).ToArray(), git.StagedPaths);
    }

    [Fact]
    public async Task UnstageSelectedChanges_OneCallForSelectedStagedRows()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.False(viewModel.UnstageSelectedChangesCommand.CanExecute(null));

        viewModel.SelectedStagedChanges.Add(viewModel.StagedChanges[0]);
        Assert.True(viewModel.UnstageSelectedChangesCommand.CanExecute(null));

        await viewModel.UnstageSelectedChangesCommand.ExecuteAsync(null);
        Assert.Equal(1, git.UnstageCalls);
        Assert.Equal(["src/B.cs"], git.UnstagedPaths);
    }

    [Fact]
    public async Task DiscardSelectedChanges_ConfirmsOnceAndCallsGitOnce()
    {
        var (viewModel, git, _, confirmation, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.False(viewModel.DiscardSelectedChangesCommand.CanExecute(null));

        // 丢弃只作用于未暂存选中;单独选中已暂存项时命令不可用。
        viewModel.SelectedStagedChanges.Add(viewModel.StagedChanges[0]);
        Assert.False(viewModel.DiscardSelectedChangesCommand.CanExecute(null));
        viewModel.SelectedStagedChanges.Clear();

        viewModel.SelectedUnstagedChanges.Add(viewModel.UnstagedChanges[0]);

        confirmation.Result = false;
        await viewModel.DiscardSelectedChangesCommand.ExecuteAsync(null);
        Assert.Equal(0, git.DiscardCalls);

        confirmation.Result = true;
        await viewModel.DiscardSelectedChangesCommand.ExecuteAsync(null);
        Assert.Equal(1, git.DiscardCalls);
        Assert.Equal([viewModel.UnstagedChanges[0].Path], git.DiscardedPaths);
    }

    // ===== Change-row display derivations (VS Code resource label: name + directory + status) =====

    [Fact]
    public void ChangeItem_ExposesFileNameAndRelativeDirectoryForRowLayout()
    {
        var item = new GitChangeItem(new GitFileChange("src/deep/A.cs", GitChangeStatus.Unmodified, GitChangeStatus.Modified));

        Assert.Equal("A.cs", item.FileName);
        Assert.Equal("src/deep", item.RelativeDirectory);
    }

    [Fact]
    public void ChangeItem_RootLevelFileHasEmptyRelativeDirectory()
    {
        var item = new GitChangeItem(new GitFileChange("README.md", GitChangeStatus.Added, GitChangeStatus.Unmodified));

        Assert.Equal("README.md", item.FileName);
        Assert.Equal(string.Empty, item.RelativeDirectory);
        Assert.Equal("A", item.StatusLetter);
    }

    [Fact]
    public void ChangeItem_PartiallyStagedDeletionShowsTheCorrectStatusPerSection()
    {
        var change = new GitFileChange("docs/guide.md", GitChangeStatus.Added, GitChangeStatus.Deleted);
        var staged = new GitChangeItem(change, IsStagedSection: true);
        var unstaged = new GitChangeItem(change, IsStagedSection: false);

        Assert.Equal("A", staged.StatusLetter);
        Assert.True(staged.IsStaged);
        Assert.Equal("D", unstaged.StatusLetter);
        Assert.False(unstaged.IsStaged);
    }

    [Fact]
    public void ChangeItem_RenameExposesSuffixAndKeepsDisplayPath()
    {
        var item = new GitChangeItem(new GitFileChange("src/New.cs", GitChangeStatus.Renamed, GitChangeStatus.Unmodified, "src/Old.cs"));

        Assert.Equal("New.cs", item.FileName);
        Assert.Equal("src", item.RelativeDirectory);
        Assert.Equal("src/Old.cs", item.RenameSuffix);
        Assert.Equal(Codicons.ArrowLeft, item.RenameSuffixGlyph);
        Assert.Equal("src/New.cs（原路径：src/Old.cs）", item.DisplayPath);
    }

    // ===== Branch / sync status next to the commit box (VS Code SCM) =====

    [Fact]
    public async Task Refresh_PopulatesBranchSyncStatusFromStatus()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.Equal("main", viewModel.CurrentBranch);
        Assert.Equal(2, viewModel.AheadCount);
        Assert.Equal(1, viewModel.BehindCount);
        Assert.True(viewModel.NeedsSync);
    }

    [Fact]
    public async Task Refresh_NonRepositoryResetsBranchSyncStatus()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("main", viewModel.CurrentBranch);

        var (empty, _, _, _, _) = Create(new FakeGitService());
        empty.RepositoryPath = _repoPath;
        await empty.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(string.Empty, empty.CurrentBranch);
        Assert.Equal(0, empty.AheadCount);
        Assert.Equal(0, empty.BehindCount);
        Assert.False(empty.NeedsSync);
    }

    [Fact]
    public async Task Fetch_RefreshesTheGraphStateWithoutChangingTheWorktree()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        await viewModel.FetchCommand.ExecuteAsync(null);

        Assert.Equal(1, git.FetchCalls);
        Assert.Empty(git.StagedPaths);
        Assert.Empty(git.DiscardedPaths);
    }

    [Fact]
    public async Task NonRepository_CollapsesGraphViewUntilARepositoryIsLoaded()
    {
        var (viewModel, _, _, _, _) = Create(new FakeGitService());
        viewModel.RepositoryPath = _repoPath;

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsGraphViewExpanded);
        Assert.True(viewModel.IsChangesViewExpanded);
    }

    // ===== Commit split menu: 提交并推送 / 提交并同步 =====

    [Fact]
    public async Task CommitAndPush_CommitsThenPushesAndClearsMessage()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);
        viewModel.CommitMessage = "release: v1";

        Assert.True(viewModel.CommitAndPushCommand.CanExecute(null));
        await viewModel.CommitAndPushCommand.ExecuteAsync(null);

        Assert.Equal("release: v1", Assert.Single(git.CommitMessages));
        Assert.Equal(1, git.PushCalls);
        Assert.Equal(0, git.PullCalls);
        Assert.Equal(string.Empty, viewModel.CommitMessage);
    }

    [Fact]
    public async Task CommitAndSync_CommitsPullsThenPushes()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);
        viewModel.CommitMessage = "feat: sync";

        await viewModel.CommitAndSyncCommand.ExecuteAsync(null);

        Assert.Equal("feat: sync", Assert.Single(git.CommitMessages));
        Assert.Equal(1, git.PullCalls);
        Assert.Equal(1, git.PushCalls);
        Assert.Equal(string.Empty, viewModel.CommitMessage);
    }

    [Fact]
    public async Task CommitVariants_FollowCommitCanExecute()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.False(viewModel.CommitAndPushCommand.CanExecute(null)); // 没有消息
        viewModel.CommitMessage = "msg";
        Assert.True(viewModel.CommitAndPushCommand.CanExecute(null));
        Assert.True(viewModel.CommitAndSyncCommand.CanExecute(null));
    }

    // ===== Tree layout (VS Code "view as tree") =====

    [Fact]
    public void BuildTreeRows_GroupsByDirectoryWithSortedIndentedRows()
    {
        GitChangeItem Change(string path) =>
            new(new GitFileChange(path, GitChangeStatus.Unmodified, GitChangeStatus.Modified));

        var rows = GitViewModel.BuildTreeRows(
        [
            Change("src/A.cs"),
            Change("notes/todo.txt"),
            Change("README.md"),
        ]).ToArray();

        // 根级文件与目录按名称混排(OrdinalIgnoreCase):notes < README.md < src
        var notes = Assert.IsType<ScmFolderNode>(rows[0]);
        Assert.Equal("notes", notes.Name);
        Assert.Equal(0, notes.Depth);
        Assert.Equal("notes/todo.txt", Assert.IsType<ScmFileNode>(rows[1]).Change.Path);
        Assert.Equal(1, rows[1].Depth);
        Assert.Equal("README.md", Assert.IsType<ScmFileNode>(rows[2]).Change.Path);
        Assert.Equal(0, rows[2].Depth);
        Assert.Equal("src", Assert.IsType<ScmFolderNode>(rows[3]).FolderPath);
        Assert.Equal("src/A.cs", Assert.IsType<ScmFileNode>(rows[4]).Change.Path);
        Assert.Equal(1, rows[4].Depth);
    }

    [Fact]
    public void BuildTreeRows_CollapsedFolderHidesChildren()
    {
        GitChangeItem Change(string path) =>
            new(new GitFileChange(path, GitChangeStatus.Unmodified, GitChangeStatus.Modified));

        var rows = GitViewModel.BuildTreeRows([Change("src/deep/A.cs")], new HashSet<string> { "src" }).ToArray();

        var folder = Assert.Single(rows.OfType<ScmFolderNode>());
        Assert.Equal("src", folder.FolderPath);
        Assert.True(folder.IsCollapsed);
        Assert.Empty(rows.OfType<ScmFileNode>());
    }

    [Fact]
    public void BuildTreeRows_SameNameFolderAndFile_OrdersFolderFirst()
    {
        GitChangeItem Change(string path) =>
            new(new GitFileChange(path, GitChangeStatus.Unmodified, GitChangeStatus.Modified));

        // 同层存在同名目录与文件:混排时目录在前(与旧 OrderBy().ThenBy(IsFolder) 一致)。
        // 这是 FlattenTree 双指针归并的关键边界:目录行展开子文件后,根级同名文件行接续。
        var rows = GitViewModel.BuildTreeRows(
        [
            Change("src/child.cs"),
            Change("src"),
        ]).ToArray();

        Assert.Equal("src", Assert.IsType<ScmFolderNode>(rows[0]).Name);
        Assert.Equal("src/child.cs", Assert.IsType<ScmFileNode>(rows[1]).Change.Path);
        Assert.Equal(1, rows[1].Depth);
        Assert.Equal("src", Assert.IsType<ScmFileNode>(rows[2]).Change.Path);
        Assert.Equal(0, rows[2].Depth);
    }

    [Fact]
    public async Task Refresh_BuildsTreeRowsForBothChangeLists()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        // 未暂存:notes/ + src/ 两个目录、两个文件
        Assert.Equal(["notes", "src"], viewModel.UnstagedTreeRows.OfType<ScmFolderNode>().Select(node => node.Name));
        Assert.Equal(["notes/todo.txt", "src/A.cs"], viewModel.UnstagedTreeRows.OfType<ScmFileNode>().Select(node => node.Change.Path));
        // 已暂存:src/ 一个目录、一个文件
        Assert.Equal(["src"], viewModel.StagedTreeRows.OfType<ScmFolderNode>().Select(node => node.Name));
        Assert.Equal(["src/B.cs"], viewModel.StagedTreeRows.OfType<ScmFileNode>().Select(node => node.Change.Path));
    }

    [Fact]
    public async Task ToggleScmLayout_SwitchesLayoutFlags()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsListLayout);
        viewModel.ToggleScmLayoutCommand.Execute(null);
        Assert.True(viewModel.IsTreeLayout);
        Assert.False(viewModel.IsListLayout);
    }

    [Fact]
    public async Task ViewExpansion_DefaultsToExpandedForBothViews()
    {
        var (viewModel, _, _, _, _) = Create();
        Assert.True(viewModel.IsChangesViewExpanded);
        Assert.True(viewModel.IsGraphViewExpanded);
    }

    [Fact]
    public async Task ToggleSection_ChangesView_TogglesIsChangesViewExpanded()
    {
        var (viewModel, _, _, _, _) = Create();

        viewModel.ToggleSectionCommand.Execute("changesView");
        Assert.False(viewModel.IsChangesViewExpanded);
        Assert.True(viewModel.IsGraphViewExpanded); // 两视图独立折叠,互不影响

        viewModel.ToggleSectionCommand.Execute("changesView");
        Assert.True(viewModel.IsChangesViewExpanded);
    }

    [Fact]
    public async Task ToggleSection_GraphView_TogglesIsGraphViewExpanded()
    {
        var (viewModel, _, _, _, _) = Create();

        viewModel.ToggleSectionCommand.Execute("graphView");
        Assert.False(viewModel.IsGraphViewExpanded);
        Assert.True(viewModel.IsChangesViewExpanded);

        viewModel.ToggleSectionCommand.Execute("graphView");
        Assert.True(viewModel.IsGraphViewExpanded);
    }

    [Fact]
    public async Task ViewBadgeCounts_MirrorChangesAndLogs()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(viewModel.StagedChanges.Count + viewModel.UnstagedChanges.Count, viewModel.ChangesViewBadgeCount);
        Assert.Equal(viewModel.Logs.Count, viewModel.GraphViewBadgeCount);
    }

    [Fact]
    public async Task ToggleFolder_LargeSubtree_BatchesNotificationsAndKeepsOtherRows()
    {
        var git = new FakeGitService
        {
            Status = SampleStatus() with
            {
                UnstagedChanges = Enumerable.Range(0, 5000)
                    .Select(i => new GitFileChange($"large/file{i:D5}.cs", GitChangeStatus.Unmodified, GitChangeStatus.Modified))
                    .Append(new GitFileChange("other/keep.cs", GitChangeStatus.Unmodified, GitChangeStatus.Modified)).ToArray()
            }
        };
        var (vm, _, _, _, _) = Create(git);
        vm.RepositoryPath = _repoPath;
        // 本测试的主题是「一次目录展开只发一次通知」,不是渲染预算;把预算抬到覆盖 5000 行,
        // 否则被测的是「显示更多」而不是批量化(预算本身由 ScmLargeChangesDegradationTests 覆盖)。
        vm.TreeRowRenderLimit = 8_192;
        await vm.RefreshCommand.ExecuteAsync(null);
        var folder = vm.UnstagedTreeRows.OfType<ScmFolderNode>().Single(x => x.Name == "large");
        var unaffected = vm.UnstagedTreeRows.OfType<ScmFileNode>().Single(x => x.Change.Path == "other/keep.cs");
        var staged = vm.StagedTreeRows.ToArray();
        var changes = 0;
        var stagedChanges = 0;
        vm.UnstagedTreeRows.CollectionChanged += (_, _) => changes++;
        vm.StagedTreeRows.CollectionChanged += (_, _) => stagedChanges++;

        vm.ToggleFolderCommand.Execute(folder);
        Assert.Equal(3, vm.UnstagedTreeRows.Count);
        Assert.Equal(1, changes);
        Assert.Same(unaffected, vm.UnstagedTreeRows.OfType<ScmFileNode>().Single());
        vm.ToggleFolderCommand.Execute(folder);
        Assert.Equal(5003, vm.UnstagedTreeRows.Count);
        Assert.Equal(2, changes);
        Assert.Equal(0, stagedChanges);
        Assert.Same(staged[0], vm.StagedTreeRows[0]);
        Assert.Same(unaffected, vm.UnstagedTreeRows.Last());
    }

    [Fact]
    public async Task ToggleFolder_CollapsesAndExpandsTreeDirectory()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        var src = viewModel.UnstagedTreeRows.OfType<ScmFolderNode>().First(node => node.Name == "src");
        viewModel.ToggleFolderCommand.Execute(src);
        Assert.DoesNotContain(viewModel.UnstagedTreeRows, row => row is ScmFileNode file && file.Change.Path == "src/A.cs");

        viewModel.ToggleFolderCommand.Execute(src);
        Assert.Contains(viewModel.UnstagedTreeRows, row => row is ScmFileNode file && file.Change.Path == "src/A.cs");
    }

    [Fact]
    public async Task FolderCommands_RejectTreeFileNodesWithoutThrowing()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        var file = viewModel.UnstagedTreeRows.OfType<ScmFileNode>()
            .First(row => row.Change.Path == "src/A.cs");

        Assert.False(viewModel.StageFolderCommand.CanExecute(file));
        Assert.False(viewModel.DiscardFolderCommand.CanExecute(file));
        await viewModel.StageFolderCommand.ExecuteAsync(file);
        await viewModel.DiscardFolderCommand.ExecuteAsync(file);
    }

    [Fact]
    public async Task TreeRowSelection_RaisesDiffOpenRequested()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        GitDiffRequest? requested = null;
        viewModel.DiffOpenRequested += (_, request) => requested = request;
        viewModel.SelectedUnstagedTreeRow = viewModel.UnstagedTreeRows
            .OfType<ScmFileNode>()
            .First(row => row.Change.Path == "src/A.cs");

        Assert.NotNull(requested);
        Assert.Equal("src/A.cs", requested!.Path);
        Assert.True(requested.IsPreview); // 树状行单击同样是预览 diff
    }

    [Fact]
    public async Task OpenChangeFilePermanent_FlatRow_OpensWorkTreeFileAsPermanentTab()
    {
        // 双击平铺行:工作区文件以常驻标签打开(不进预览槽)。
        var editor = new EditorAreaViewModel(new FakeGitService { Status = SampleStatus(), DiffResult = SampleDiff() }, Log);
        var viewModel = CreateGitViewModel(editor);
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        // 与 OpenChangeFilePermanent 内部 Path.Combine(RepositoryPath, change.Path) 完全同构,
        // 保证 TabKey("file:" + 路径) 一致,不引入分隔符差异。
        var filePath = Path.Combine(_repoPath, "src/A.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        await File.WriteAllTextAsync(filePath, "class A { }");

        var change = viewModel.UnstagedChanges.First(change => change.Path == "src/A.cs");
        viewModel.OpenChangeFilePermanentCommand.Execute(change);
        await WaitUntilAsync(() => editor.OpenTabs.Count == 1);

        var tab = Assert.IsType<FilePreviewTab>(Assert.Single(editor.OpenTabs));
        Assert.Equal(filePath, tab.Path);
        Assert.False(tab.IsPreview);
    }

    [Fact]
    public async Task OpenChangeFilePermanent_TreeRow_OpensWorkTreeFileAsPermanentTab()
    {
        // 双击树状文件行(DataContext 为 ScmFileNode)解析出同一工作区文件。
        var editor = new EditorAreaViewModel(new FakeGitService { Status = SampleStatus(), DiffResult = SampleDiff() }, Log);
        var viewModel = CreateGitViewModel(editor);
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        // 与 OpenChangeFilePermanent 内部 Path.Combine(RepositoryPath, change.Path) 完全同构,
        // 保证 TabKey("file:" + 路径) 一致,不引入分隔符差异。
        var filePath = Path.Combine(_repoPath, "src/A.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        await File.WriteAllTextAsync(filePath, "class A { }");

        var row = viewModel.UnstagedTreeRows.OfType<ScmFileNode>().First(row => row.Change.Path == "src/A.cs");
        viewModel.OpenChangeFilePermanentCommand.Execute(row);
        await WaitUntilAsync(() => editor.OpenTabs.Count == 1);

        var tab = Assert.IsType<FilePreviewTab>(Assert.Single(editor.OpenTabs));
        Assert.Equal(filePath, tab.Path);
        Assert.False(tab.IsPreview);
    }

    [Fact]
    public async Task OpenChangeFilePermanent_PromotesAlreadyOpenFilePreview()
    {
        // 先单击资源管理器式预览、再双击变更行:同一标签就地转正,不新增标签。
        var editor = new EditorAreaViewModel(new FakeGitService { Status = SampleStatus(), DiffResult = SampleDiff() }, Log);
        var viewModel = CreateGitViewModel(editor);
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        // 与 OpenChangeFilePermanent 内部 Path.Combine(RepositoryPath, change.Path) 完全同构,
        // 保证 TabKey("file:" + 路径) 一致,不引入分隔符差异。
        var filePath = Path.Combine(_repoPath, "src/A.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        await File.WriteAllTextAsync(filePath, "class A { }");

        await editor.OpenFileAsync(filePath);
        var preview = Assert.IsType<FilePreviewTab>(Assert.Single(editor.OpenTabs));
        Assert.True(preview.IsPreview);

        var change = viewModel.UnstagedChanges.First(change => change.Path == "src/A.cs");
        viewModel.OpenChangeFilePermanentCommand.Execute(change);
        await WaitUntilAsync(() => !preview.IsPreview);

        Assert.Same(preview, Assert.Single(editor.OpenTabs));
        Assert.False(preview.IsPreview);
    }

    [Fact]
    public async Task StatusRefresh_PushesSideChangeToOpenDiffTab()
    {
        var status = SampleStatus() with
        {
            StagedChanges = [],
            UnstagedChanges =
            [
                new GitFileChange("notes/todo.txt", GitChangeStatus.Unmodified, GitChangeStatus.Untracked)
            ],
        };
        var git = new FakeGitService
        {
            Status = status,
            DiffResultBySide = new()
            {
                [(false, true)] = SideDiff("notes/todo.txt", staged: false, untracked: true, "draft"),
                [(true, false)] = SideDiff("notes/todo.txt", staged: true, untracked: false, "staged"),
            }
        };
        var editor = new EditorAreaViewModel(git, Log);
        // 先打开 Diff,再创建 GitViewModel:后者在构造时绑定更改列表的 ICollectionView,
        // 其线程亲和性要求后续状态刷新与构造在同一线程;OpenDiffAsync 的异步续帖会换线程。
        await editor.OpenDiffAsync(new GitDiffRequest(_repoPath, "notes/todo.txt", false, true));
        var diff = Assert.IsType<DiffTab>(editor.SelectedTab);
        Assert.Equal("未跟踪", diff.SourceLabel);

        var viewModel = new GitViewModel(
            git,
            new FakeFolderPicker { Result = _repoPath },
            new FakeConfirmationService(),
            new FakeTextPromptService(),
            new FakeProjectCatalog(),
            editor,
            Log,
            new FakeClipboardService(),
            Watcher,
            new FakeProjectWorkspaceService(),
            new FakeApplicationStateStore(),
            new FakeSettingsService());
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        // 模拟外部 git add:状态读取把文件从"未跟踪"移到"已暂存"。内部暂存/提交同样走这条
        // 路径(仓库监视器被抑制,文件监视器看不到 index 变化),标签只能靠状态发布刷新。
        git.Status = status with
        {
            StagedChanges =
            [
                new GitFileChange("notes/todo.txt", GitChangeStatus.Added, GitChangeStatus.Unmodified,
                    HeadBlobId: "head-1", IndexBlobId: "index-1")
            ],
            UnstagedChanges = [],
        };
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.Single(viewModel.StagedChanges);
        Assert.Empty(viewModel.UnstagedChanges);

        await WaitUntilAsync(() => diff.SourceLabel == "已暂存"
                && diff.DiffLines.Any(line => line.Text == "staged"),
            "状态变化未把打开的 Diff 切到已暂存侧并重载内容");
    }

    [Fact]
    public async Task StatusRefresh_RestoredSelectionDoesNotReactivateDiffTab()
    {
        var git = new FakeGitService { Status = SampleStatus(), DiffResult = SampleDiff() };
        var editor = new EditorAreaViewModel(git, Log);
        var viewModel = new GitViewModel(
            git,
            new FakeFolderPicker { Result = _repoPath },
            new FakeConfirmationService(),
            new FakeTextPromptService(),
            new FakeProjectCatalog(),
            editor,
            Log,
            new FakeClipboardService(),
            Watcher,
            new FakeProjectWorkspaceService(),
            new FakeApplicationStateStore(),
            new FakeSettingsService());
        viewModel.RepositoryPath = _repoPath;
        // 更改列表绑定 ICollectionView,其线程亲和性要求刷新与构造在同一线程;测试没有 UI
        // 调度器,异步续帖会换线程,故在此同步等待(假服务的任务在调用线程内同步完成)。
#pragma warning disable xUnit1031
        viewModel.RefreshCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Assert.Equal(2, viewModel.UnstagedChanges.Count);

        var opened = 0;
        viewModel.DiffOpenRequested += (_, _) => opened++;
        viewModel.SelectedUnstagedChange = viewModel.UnstagedChanges
            .Single(item => item.Path == "src/A.cs");
        Assert.Equal(1, opened); // 用户选中变更 → 打开预览 diff

        // 状态刷新会按路径重建 GitChangeItem 并恢复选中项:这是程序化维护,不得再次请求
        // 打开 diff(否则会重新激活/重建标签,打断当前阅读)。
        git.Status = SampleStatus() with
        {
            UnstagedChanges =
            [
                new GitFileChange("src/A.cs", GitChangeStatus.Unmodified, GitChangeStatus.Modified,
                    HeadBlobId: "head-2", IndexBlobId: "index-2"),
                new GitFileChange("notes/todo.txt", GitChangeStatus.Unmodified, GitChangeStatus.Untracked),
            ],
        };
        opened = 0;
        viewModel.RefreshCommand.ExecuteAsync(null).GetAwaiter().GetResult();
#pragma warning restore xUnit1031

        Assert.Equal(0, opened);
        Assert.Equal("head-2", viewModel.SelectedUnstagedChange?.Change.HeadBlobId);
    }

    private GitViewModel CreateGitViewModel(EditorAreaViewModel editor) => new(
        new FakeGitService { Status = SampleStatus(), DiffResult = SampleDiff() },
        new FakeFolderPicker { Result = _repoPath },
        new FakeConfirmationService(),
        new FakeTextPromptService(),
        new FakeProjectCatalog(),
        editor,
        Log,
        new FakeClipboardService(),
        Watcher,
        new FakeProjectWorkspaceService(),
        new FakeApplicationStateStore(),
        new FakeSettingsService());

    [Fact]
    public async Task TreeMultiSelection_FeedsBatchCommands()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        var file = viewModel.UnstagedTreeRows.OfType<ScmFileNode>().First(row => row.Change.Path == "src/A.cs");
        viewModel.SelectedUnstagedTreeRows.Add(file);
        Assert.True(viewModel.StageSelectedChangesCommand.CanExecute(null));

        await viewModel.StageSelectedChangesCommand.ExecuteAsync(null);
        Assert.Contains("src/A.cs", git.StagedPaths);
    }

    [Fact]
    public async Task TreeFolderSelection_ExpandsToAllFolderChanges()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        var folder = viewModel.UnstagedTreeRows.OfType<ScmFolderNode>()
            .Single(row => row.FolderPath == "src");
        viewModel.SelectedUnstagedTreeRows.Add(folder);

        Assert.True(viewModel.StageSelectedChangesCommand.CanExecute(null));
        await viewModel.StageSelectedChangesCommand.ExecuteAsync(null);

        Assert.Equal(["src/A.cs"], git.StagedPaths);
    }
    // ===== 回归:筛选视图与集合条数一致(看不到更改类问题的护栏) =====

    [Fact]
    public async Task Refresh_ChangeViewsExposeEveryItem()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(viewModel.UnstagedChanges.Count, viewModel.UnstagedChangesView.OfType<GitChangeItem>().Count());
        Assert.Equal(viewModel.StagedChanges.Count, viewModel.StagedChangesView.OfType<GitChangeItem>().Count());
    }

    // ===== 阶段二:拖放暂存 / 提交消息历史 =====

    [Fact]
    public async Task DroppedChanges_RouteToStageAndUnstage()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        await viewModel.StageDroppedChangesCommand.ExecuteAsync(new[] { "src/A.cs", "notes/todo.txt" });
        Assert.Equal(["src/A.cs", "notes/todo.txt"], git.StagedPaths);

        await viewModel.UnstageDroppedChangesCommand.ExecuteAsync(new[] { "src/B.cs" });
        Assert.Equal(["src/B.cs"], git.UnstagedPaths);
    }

    [Fact]
    public async Task Commit_RecordsMessageHistoryAndApplyReusesIt()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        viewModel.CommitMessage = "fix: first";
        await viewModel.CommitCommand.ExecuteAsync(null);
        viewModel.CommitMessage = "feat: second";
        await viewModel.CommitCommand.ExecuteAsync(null);

        Assert.Equal(["feat: second", "fix: first"], viewModel.RecentCommitMessages);

        viewModel.CommitMessage = string.Empty;
        viewModel.ApplyCommitMessageCommand.Execute("fix: first");
        Assert.Equal("fix: first", viewModel.CommitMessage);
    }

    // ===== 阶段三:提交图形 / 分页 / 传入传出 / 贮藏 =====

    [Fact]
    public void BuildCommitGraph_LinearChainUsesSingleLane()
    {
        var commits = new[]
        {
            new GitCommitInfo("c2", "c2", "t2", null, "A", "a@x", DateTimeOffset.UtcNow, ["c1"]),
            new GitCommitInfo("c1", "c1", "t1", null, "A", "a@x", DateTimeOffset.UtcNow, ["c0"]),
            new GitCommitInfo("c0", "c0", "t0", null, "A", "a@x", DateTimeOffset.UtcNow),
        };

        var rows = GitViewModel.BuildCommitGraph(commits);

        Assert.All(rows, row => Assert.Equal(0, row.DotLane));
        Assert.All(rows, row => Assert.Empty(row.PassLanes));
        Assert.All(rows.Take(2), row => Assert.Equal([new GitGraphLink(0, 0)], row.Links));
        Assert.Empty(rows[2].Links);

        // 一条分支一条线:只有最顶部的提交是新泳道起点,其余行的泳道线从上方延续。
        Assert.False(rows[0].DotLaneContinuesFromAbove);
        Assert.True(rows[1].DotLaneContinuesFromAbove);
        Assert.True(rows[2].DotLaneContinuesFromAbove);
    }

    [Fact]
    public void BuildCommitGraph_BranchAndMergeAssignLanes()
    {
        // m 合并 b、c 两条分支;b、c 都基于 a。
        var commits = new[]
        {
            new GitCommitInfo("m", "m", "merge", null, "A", "a@x", DateTimeOffset.UtcNow, ["b", "c"]),
            new GitCommitInfo("b", "b", "branch b", null, "A", "a@x", DateTimeOffset.UtcNow, ["a"]),
            new GitCommitInfo("c", "c", "branch c", null, "A", "a@x", DateTimeOffset.UtcNow, ["a"]),
            new GitCommitInfo("a", "a", "root", null, "A", "a@x", DateTimeOffset.UtcNow),
        };

        var rows = GitViewModel.BuildCommitGraph(commits);

        // m:圆点泳道 0,首父 b 延续泳道 0,c 分叉到泳道 1
        Assert.Equal(0, rows[0].DotLane);
        Assert.Equal([new GitGraphLink(0, 0), new GitGraphLink(0, 1)], rows[0].Links);
        Assert.False(rows[0].DotLaneContinuesFromAbove); // 顶部合并提交:泳道从本点才开始
        // b:泳道 0 圆点,泳道 1(c)竖线穿过;泳道 0 从 m 延续
        Assert.Equal(0, rows[1].DotLane);
        Assert.Equal([1], rows[1].PassLanes);
        Assert.True(rows[1].DotLaneContinuesFromAbove);
        // c:泳道 1 圆点,父 a 已在泳道 0 → 合并曲线 (1→0);泳道 1 从 m 的分叉延续
        Assert.Equal(1, rows[2].DotLane);
        Assert.Equal([new GitGraphLink(1, 0)], rows[2].Links);
        Assert.True(rows[2].DotLaneContinuesFromAbove);
        // a:回到泳道 0,无父;泳道 0 从 b/c 延续到根部
        Assert.Equal(0, rows[3].DotLane);
        Assert.Empty(rows[3].Links);
        Assert.True(rows[3].DotLaneContinuesFromAbove);
        Assert.Equal(2, rows[0].LaneCount);
    }

    [Fact]
    public void BuildCommitGraph_InterleavedSiblingKeepsMainLineOnOneLane()
    {
        // 分支上的提交按拓扑序插入主线显示之间(E,D,F,C,B,A):主线 E→D→C→B→A 必须始终
        // 一条线(泳道 0),分叉提交 F 独立一条线并在其行内以合并曲线(1→0)汇回主线。
        var commits = new[]
        {
            new GitCommitInfo("e", "e", "E", null, "A", "a@x", DateTimeOffset.UtcNow, ["d"]),
            new GitCommitInfo("d", "d", "D", null, "A", "a@x", DateTimeOffset.UtcNow, ["c"]),
            new GitCommitInfo("f", "f", "F", null, "A", "a@x", DateTimeOffset.UtcNow, ["c"]),
            new GitCommitInfo("c", "c", "C", null, "A", "a@x", DateTimeOffset.UtcNow, ["b"]),
            new GitCommitInfo("b", "b", "B", null, "A", "a@x", DateTimeOffset.UtcNow, ["a"]),
            new GitCommitInfo("a", "a", "A", null, "A", "a@x", DateTimeOffset.UtcNow),
        };

        var rows = GitViewModel.BuildCommitGraph(commits);

        // 主线 E,D,C,B,A 全部落在泳道 0(不是每提交一个新泳道的"阶梯")。
        Assert.All(new[] { 0, 1, 3, 4, 5 }, i => Assert.Equal(0, rows[i].DotLane));
        Assert.False(rows[0].DotLaneContinuesFromAbove); // 只有顶部 E 是新泳道起点
        Assert.All(new[] { 1, 3, 4, 5 }, i => Assert.True(rows[i].DotLaneContinuesFromAbove, $"row {i} 应延续泳道 0"));

        // F 独立泳道 1,行内含主线贯穿 + 合并曲线 (1→0) 汇回主线。
        Assert.Equal(1, rows[2].DotLane);
        Assert.False(rows[2].DotLaneContinuesFromAbove);
        Assert.Contains(new GitGraphLink(1, 0), rows[2].Links);
        Assert.Contains(0, rows[2].PassLanes);
    }

    [Fact]
    public void BuildCommitGraph_SecondParentDisplayedFirst_KeepsMergeBaseOnFirstParentLane()
    {
        // git log --topo-order 显示顺序为 m, c, b, a(二父链先显示):
        // 首父 b 处理时发现其父 a 被二父 c 的侧线占位,必须把 a 接回主线泳道 0,
        // 原侧线(泳道 1)在 b 的行内以 MergeFromLanes 汇入 —— 否则合并基 a 会掉到侧线,
        // 主线 m→b→a 被画成两段("一条分支多根线")。
        var commits = new[]
        {
            new GitCommitInfo("m", "m", "merge", null, "A", "a@x", DateTimeOffset.UtcNow, ["b", "c"]),
            new GitCommitInfo("c", "c", "branch c", null, "A", "a@x", DateTimeOffset.UtcNow, ["a"]),
            new GitCommitInfo("b", "b", "branch b", null, "A", "a@x", DateTimeOffset.UtcNow, ["a"]),
            new GitCommitInfo("a", "a", "root", null, "A", "a@x", DateTimeOffset.UtcNow),
        };

        var rows = GitViewModel.BuildCommitGraph(commits);

        // m:泳道 0 圆点,分叉到泳道 1(c)。
        Assert.Equal(0, rows[0].DotLane);
        Assert.Equal([new GitGraphLink(0, 0), new GitGraphLink(0, 1)], rows[0].Links);
        // c:泳道 1(侧线),主线 0 贯穿,首父 a 暂放泳道 1(同线延续)。
        Assert.Equal(1, rows[1].DotLane);
        Assert.Equal([0], rows[1].PassLanes);
        Assert.Equal([new GitGraphLink(1, 1)], rows[1].Links);
        Assert.Empty(rows[1].MergeFromLanes ?? []);
        // b:主线 0 圆点,把 a 接回收缩泳道 0,原侧线 1 在本行汇入主线。
        Assert.Equal(0, rows[2].DotLane);
        Assert.Equal([new GitGraphLink(0, 0)], rows[2].Links);
        Assert.Equal([1], rows[2].MergeFromLanes ?? []);
        Assert.Empty(rows[2].PassLanes);
        // a(合并基):回到主线 0,整条首父链 m→b→a 一条线。
        Assert.Equal(0, rows[3].DotLane);
        Assert.True(rows[3].DotLaneContinuesFromAbove);
        Assert.Empty(rows[3].Links);
    }

    [Fact]
    public async Task LoadMoreCommits_AppendsNextPageAndStopsWhenExhausted()
    {
        var commits = Enumerable.Range(0, 40).Select(i =>
            new GitCommitInfo($"c{i}", $"c{i}", $"t{i}", null, "A", "a@x", DateTimeOffset.UtcNow, i > 0 ? [$"c{i - 1}"] : null)).ToArray();
        var (viewModel, git, _, _, _) = Create();
        git.Logs = commits;
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(30, viewModel.Logs.Count);
        // ahead / behind 各生成一个同步边界，分列在本地历史的两端。
        Assert.Equal(32, viewModel.LogRows.Count);
        Assert.True(viewModel.CanLoadMoreCommits);

        await viewModel.LoadMoreCommitsCommand.ExecuteAsync(null);
        Assert.Equal(40, viewModel.Logs.Count);
        Assert.Equal(42, viewModel.LogRows.Count);
        Assert.False(viewModel.CanLoadMoreCommits);
    }

    [Fact]
    public async Task Refresh_LoadsRemoteSectionsAndOutgoingRowsExpandInlineFiles()
    {
        var outgoing = new GitCommitInfo("o1".PadRight(40, '0'), "o1", "outgoing", null, "A", "a@x", DateTimeOffset.UtcNow);
        var incoming = new GitCommitInfo("i1".PadRight(40, '0'), "i1", "incoming", null, "A", "a@x", DateTimeOffset.UtcNow);
        var (viewModel, git, _, _, _) = Create();
        git.OutgoingCommits = [outgoing];
        git.IncomingCommits = [incoming];
        git.CommitFiles = [new GitFileChange("src/A.cs", GitChangeStatus.Added, GitChangeStatus.Unmodified)];
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.True(viewModel.HasOutgoing);
        Assert.True(viewModel.HasIncoming);
        Assert.Same(outgoing, Assert.Single(viewModel.OutgoingCommits).Commit);
        Assert.Same(incoming, Assert.Single(viewModel.IncomingCommits).Commit);

        // 传出/传入行不带泳道图,但同样是可折叠提交栏
        var outgoingRow = Assert.Single(viewModel.OutgoingCommits);
        Assert.Null(outgoingRow.Graph);

        viewModel.ToggleLogRowCommand.Execute(outgoingRow);
        await WaitUntilAsync(() => outgoingRow.IsLoaded);
        Assert.Single(outgoingRow.Files);
        Assert.Equal("src/A.cs", outgoingRow.Files[0].Path);
    }

    [Fact]
    public async Task Refresh_BuildsSyncBoundariesAroundRealLocalAndRemoteCommits()
    {
        var (viewModel, git, _, _, _) = Create();
        git.Logs = [new GitCommitInfo("h1".PadRight(40, '0'), "h1", "local tip", null, "A", "a@x", DateTimeOffset.UtcNow)];
        git.OutgoingCommits = [new GitCommitInfo("o1".PadRight(40, '0'), "o1", "outgoing", null, "A", "a@x", DateTimeOffset.UtcNow)];
        git.IncomingCommits = [new GitCommitInfo("i1".PadRight(40, '0'), "i1", "incoming", null, "A", "a@x", DateTimeOffset.UtcNow)];
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        // 传出边界 → 真实本地提交 → 本地历史 → 传入边界 → 真实远端提交。
        Assert.Equal(5, viewModel.LogRows.Count);
        Assert.Equal("传出的更改", viewModel.LogRows[0].Commit.Subject);
        Assert.Equal("main", viewModel.LogRows[0].SyncTarget);
        Assert.Equal("origin/main...HEAD", viewModel.LogRows[0].Commit.Hash);
        Assert.True(viewModel.LogRows[0].Graph!.DotHollow);
        Assert.True(viewModel.LogRows[0].Graph!.DotDashed);
        Assert.False(viewModel.LogRows[0].Graph!.DotLaneContinuesFromAbove);

        Assert.Equal("outgoing", viewModel.LogRows[1].Commit.Subject);
        Assert.False(viewModel.LogRows[1].IsSyncBoundary);
        Assert.Equal("local tip", viewModel.LogRows[2].Commit.Subject);

        var firstCommit = viewModel.LogRows[1];
        Assert.True(firstCommit.Graph!.DotLaneContinuesFromAbove);
        Assert.Equal(["GraphCurrentBranchBrush"], firstCommit.Graph.LaneIncomingColorKeys!);

        Assert.Equal("incoming", viewModel.LogRows[3].Commit.Subject);
        Assert.Equal("传入的更改", viewModel.LogRows[4].Commit.Subject);
        Assert.Equal("origin/main", viewModel.LogRows[4].SyncTarget);
        Assert.Equal("HEAD...origin/main", viewModel.LogRows[4].Commit.Hash);
        Assert.True(viewModel.LogRows[4].Graph!.DotDashed);
        Assert.True(viewModel.LogRows[4].Graph!.DotLaneContinuesFromAbove);
    }

    [Fact]
    public async Task SyncGraph_StillShowsRealCommitsWhenTheLocalLogIsEmpty()
    {
        var (viewModel, git, _, _, _) = Create();
        git.Logs = [];
        git.OutgoingCommits =
        [
            new GitCommitInfo("o2".PadRight(40, '0'), "o2", "outgoing two", null, "A", "a@x", DateTimeOffset.UtcNow),
            new GitCommitInfo("o1".PadRight(40, '0'), "o1", "outgoing one", null, "A", "a@x", DateTimeOffset.UtcNow),
        ];
        git.IncomingCommits =
        [
            new GitCommitInfo("i1".PadRight(40, '0'), "i1", "incoming one", null, "A", "a@x", DateTimeOffset.UtcNow),
        ];
        viewModel.RepositoryPath = _repoPath;

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(
            ["传出的更改", "outgoing two", "outgoing one", "incoming one", "传入的更改"],
            viewModel.LogRows.Select(row => row.Commit.Subject));
        Assert.All(viewModel.LogRows.Where(row => !row.IsSyncBoundary), row => Assert.NotNull(row.Graph));
    }

    [Fact]
    public async Task SyncGraph_DrawsIncomingAndOutgoingAsTwoBranchesThatJoinAtCommonHistory()
    {
        var common = new GitCommitInfo("c1", "c1", "common", null, "A", "a@x", DateTimeOffset.UtcNow);
        var outgoing = new GitCommitInfo("o1", "o1", "outgoing", null, "A", "a@x", DateTimeOffset.UtcNow, ["c1"]);
        var incoming = new GitCommitInfo("i1", "i1", "incoming", null, "A", "a@x", DateTimeOffset.UtcNow, ["c1"]);
        var git = new FakeGitService
        {
            Status = SampleStatus() with { AheadCount = 1, BehindCount = 1 },
            DiffResult = SampleDiff(),
            Logs = [outgoing, common],
            OutgoingCommits = [outgoing],
            IncomingCommits = [incoming],
            Branches = [new GitBranchInfo("main", true, "origin/main", 1, 1, TipHash: "o1")],
            RemoteBranches = [new GitBranchInfo("origin/main", false, IsRemote: true, TipHash: "i1")],
        };
        var (viewModel, _, _, _, _) = Create(git);
        viewModel.RepositoryPath = _repoPath;

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(
            ["传出的更改", "outgoing", "incoming", "传入的更改", "common"],
            viewModel.LogRows.Select(row => row.Commit.Subject));
        var outgoingBoundary = viewModel.LogRows[0].Graph!;
        var incomingBoundary = viewModel.LogRows[3].Graph!;
        Assert.Equal(0, outgoingBoundary.DotLane);
        Assert.Equal(1, incomingBoundary.DotLane);
        Assert.True(incomingBoundary.DotLaneContinuesFromAbove);
        Assert.Contains(0, incomingBoundary.PassLanes);
        Assert.Contains(new GitGraphLink(1, 0), incomingBoundary.Links);
        Assert.Equal(0, viewModel.LogRows[4].Graph!.DotLane);
    }

    [Fact]
    public void UpstreamColorKey_MapsRemoteUpstreamToRemotePalette()
    {
        var branches = new[]
        {
            new GitBranchInfo("origin/main", IsCurrent: false, IsRemote: true, TipHash: "c1"),
        };

        Assert.StartsWith("GraphRemote", GitViewModel.UpstreamColorKey("origin/main", branches), StringComparison.Ordinal);
        Assert.Equal("GraphCurrentBranchBrush", GitViewModel.UpstreamColorKey("unknown/branch", branches));
        Assert.Equal("GraphCurrentBranchBrush", GitViewModel.UpstreamColorKey(null, branches));
    }

    [Fact]
    public async Task SyncGroupRows_ExpandMergedFileImpactWithSingleClick()
    {
        var (viewModel, git, _, _, _) = Create();
        git.Logs = [new GitCommitInfo("h1".PadRight(40, '0'), "h1", "tip", null, "A", "a@x", DateTimeOffset.UtcNow)];
        git.IncomingCommits = [new GitCommitInfo("i1".PadRight(40, '0'), "i1", "incoming", null, "A", "a@x", DateTimeOffset.UtcNow)];
        git.CommitFiles =
        [
            new GitFileChange("src/A.cs", GitChangeStatus.Modified, GitChangeStatus.Unmodified),
            new GitFileChange("src/B.cs", GitChangeStatus.Added, GitChangeStatus.Unmodified),
        ];
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);

        // 单击「传入的更改」行:与提交行同一展开机制,懒加载 diff 范围(HEAD...origin/main)
        // 的合并文件影响;收起再展开不重复请求
        var incomingRow = Assert.Single(viewModel.LogRows, row => row.Commit.Subject == "传入的更改");

        viewModel.ToggleLogRowCommand.Execute(incomingRow);
        Assert.True(incomingRow.IsExpanded);
        await WaitUntilAsync(() => incomingRow.IsLoaded);
        Assert.Equal(2, incomingRow.Files.Count);
        Assert.Equal("HEAD...origin/main", Assert.Single(git.CommitFileListRequests));

        viewModel.ToggleLogRowCommand.Execute(incomingRow);
        viewModel.ToggleLogRowCommand.Execute(incomingRow);
        Assert.True(incomingRow.IsExpanded);
        Assert.Equal(1, git.CommitFileListCalls);
    }

    [Fact]
    public async Task StashCommands_RouteToService()
    {
        var (viewModel, git, _, confirmation, _) = Create();
        git.Stashes = [new GitStashInfo(0, "wip: spike"), new GitStashInfo(1, "wip: docs")];
        viewModel.RepositoryPath = _repoPath;
        await viewModel.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(2, viewModel.Stashes.Count);

        await viewModel.PopStashCommand.ExecuteAsync(viewModel.Stashes[0]);
        Assert.Equal([0], git.PoppedStashes);

        confirmation.Result = false;
        await viewModel.DropStashCommand.ExecuteAsync(viewModel.Stashes[1]);
        Assert.Empty(git.DroppedStashes);

        confirmation.Result = true;
        await viewModel.DropStashCommand.ExecuteAsync(viewModel.Stashes[1]);
        Assert.Equal([1], git.DroppedStashes);

        Assert.True(viewModel.StashAllChangesCommand.CanExecute(null));
        await viewModel.StashAllChangesCommand.ExecuteAsync(null);
        Assert.Equal(1, git.StashPushCalls);
    }

    // ===== Git 标签右键菜单:操作项携带标签名 + 选中变化联动通知 =====

    private static GitLogRow TaggedRow(string tagName) => new(
        new GitCommitInfo("a".PadRight(40, '0'), "aaaaaaa", "tagged", null, "A", "a@x", DateTimeOffset.UtcNow,
            Refs: [new GitRefInfo(tagName, GitRefKind.Tag)]), null);

    [Fact]
    public void TagMenuNodes_CarryTagNameOnEveryAction()
    {
        var (viewModel, _, _, _, _) = Create();
        var row = TaggedRow("v1.0");
        viewModel.LogRows.Add(row);
        viewModel.SelectedLogRow = row;

        var tagNode = Assert.Single(viewModel.SelectedLogRowTagMenus);
        Assert.Equal("v1.0", tagNode.TagName);
        // 参数随条目携带:嵌套弹出层内 AncestorType 查找不跨 Popup 边界(会解析为 null,
        // 命令静默无操作——删除标签点击无反应的根因)。
        Assert.All(tagNode.Actions, item =>
        {
            Assert.Equal("v1.0", item.TagName);
            Assert.True(item.Command.CanExecute(item.TagName));
        });
    }

    [Fact]
    public void SelectedLogRowChange_NotifiesDerivedTagMenuProperties()
    {
        var (viewModel, _, _, _, _) = Create();
        viewModel.LogRows.Add(TaggedRow("v1.0"));
        viewModel.LogRows.Add(TaggedRow("v2.0"));
        viewModel.SelectedLogRow = viewModel.LogRows[0];

        var notified = new List<string?>();
        viewModel.PropertyChanged += (_, e) => notified.Add(e.PropertyName);
        viewModel.SelectedLogRow = viewModel.LogRows[1];

        // 缺少联动通知时,ContextMenu 子树绑定只在首次打开时求值,子菜单永远停留在
        // 首次快照(过期标签/空菜单)。
        Assert.Contains(nameof(GitViewModel.SelectedLogRowTags), notified);
        Assert.Contains(nameof(GitViewModel.SelectedLogRowTagMenus), notified);
        Assert.Equal("v2.0", Assert.Single(viewModel.SelectedLogRowTagMenus).TagName);
    }

    [Fact]
    public async Task DeleteTagCommand_DeletesThroughGitServiceAfterConfirmation()
    {
        var (viewModel, git, _, confirmation, _) = Create();
        confirmation.Result = true;
        viewModel.RepositoryPath = _repoPath;

        await viewModel.DeleteTagCommand.ExecuteAsync("v1.0");

        Assert.Equal(1, confirmation.Calls);
        Assert.Equal(["v1.0"], git.DeletedTags);
    }

    [Fact]
    public async Task DeleteTagCommand_WithoutTagName_IsSilentlyIgnored()
    {
        var (viewModel, git, _, confirmation, _) = Create();

        await viewModel.DeleteTagCommand.ExecuteAsync(null);

        // CommandParameter 绑定失败的旧缺陷形态:参数为 null → 静默返回(无确认、无删除)。
        Assert.Equal(0, confirmation.Calls);
        Assert.Empty(git.DeletedTags);
    }

    [Fact]
    public async Task OpenFileHistory_LoadsFirstPageAndSignalsMore()
    {
        var (viewModel, git, _, _, _) = Create();
        viewModel.RepositoryPath = _repoPath;
        git.Logs = Enumerable.Range(0, 60).Select(i =>
            new GitCommitInfo(i.ToString().PadLeft(40, '0'), i.ToString("d7"), $"c{i}", null, "A", "a@x", DateTimeOffset.UtcNow)).ToArray();
        await viewModel.RefreshCommand.ExecuteAsync(null); // IsRepository 由状态装载置位

        await viewModel.OpenFileHistoryCommand.ExecuteAsync(new GitChangeItem(new GitFileChange("src/A.cs", GitChangeStatus.Modified, GitChangeStatus.Unmodified)));

        Assert.True(viewModel.HasFileHistory);
        Assert.Equal("src/A.cs", viewModel.FileHistoryPath);
        Assert.Equal(50, viewModel.FileHistoryCommits.Count); // 页大小 50
        Assert.True(viewModel.CanLoadMoreFileHistory);

        await viewModel.LoadMoreFileHistoryCommand.ExecuteAsync(null);
        Assert.Equal(60, viewModel.FileHistoryCommits.Count); // 60 条全量到货
        Assert.False(viewModel.CanLoadMoreFileHistory);

        viewModel.CloseFileHistoryCommand.Execute(null);
        Assert.False(viewModel.HasFileHistory);
        Assert.Empty(viewModel.FileHistoryCommits);
    }

    [Fact]
    public async Task OpenFileHistory_RequiresRepository()
    {
        var (viewModel, _, _, _, _) = Create();

        await viewModel.OpenFileHistoryCommand.ExecuteAsync(new GitChangeItem(new GitFileChange("a.cs", GitChangeStatus.Modified, GitChangeStatus.Unmodified)));

        // 无仓库:静默返回,分区不出现。
        Assert.False(viewModel.HasFileHistory);
    }
}
