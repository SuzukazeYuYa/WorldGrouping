namespace WorldGrouping;

/// <summary>供界面读取的一致状态快照。</summary>
internal sealed class GroupingSnapshot
{
    internal bool Enabled { get; init; }
    internal string HookSummary { get; init; } = "";
    internal bool PageFound { get; init; }
    internal nint PageAddress { get; init; }
    internal string PageStatus { get; init; } = "";
    internal IReadOnlyList<WorldRowStatus> Rows { get; init; } = [];
    internal bool Scanning { get; init; }
    internal int ScanProgress { get; init; }
    internal string ScanStatus { get; init; } = "";
    internal bool CacheAvailable { get; init; }
    internal string CacheStatus { get; init; } = "";
    internal bool Validated { get; init; }
}

/// <summary>
/// 分组补丁的总控制器：
/// 1. 安装 World 资源加载入口钩子，加载完成时同步改写；
/// 2. 后台扫描已经驻留内存的 World 数据页；
/// 3. 定期复检数据页并由主线程同步游戏运行时缓存；
/// 4. 关闭/卸载时把规则涉及的字段恢复为合并后的原值。
/// </summary>
internal sealed class WorldGroupingController : IDisposable
{
    private readonly object gate = new();
    private readonly WorldPageScanner scanner = new();
    private readonly Dictionary<nint, long> pendingHandles = new();

    private WorldLoadHooks? hooks;
    private WorldExdfPage? page;
    private WorldPatchResult lastResult = CreateEmptyResult("尚未检测");
    private bool enabled;
    private bool everValidated;
    private bool scannerWasRunning;
    private bool disposed;
    private long nextScanAt;
    private long lastPendingAttemptAt;
    private long lastPageCheckAt;
    private long lastCacheSyncAt;
    private long lastNoPageLogAt;
    private string hookSummary = "未安装";
    private string pageStatus = "尚未开始";
    private string cacheStatus = "尚未同步";
    private bool cacheAvailable;

    internal void Enable()
    {
        string summary;
        lock (gate)
        {
            if (enabled || disposed)
                return;

            enabled = true;
            page = null;
            everValidated = false;
            scannerWasRunning = false;
            nextScanAt = 0;
            lastPendingAttemptAt = 0;
            lastPageCheckAt = 0;
            lastCacheSyncAt = 0;
            lastNoPageLogAt = 0;
            pendingHandles.Clear();
            lastResult = CreateEmptyResult("等待定位 World 数据页");
            pageStatus = "正在扫描游戏内的 World 数据页…";
            cacheStatus = "等待 World 数据页验证";
            cacheAvailable = false;

            var newHooks = new WorldLoadHooks(OnWorldResourceLoaded);
            hooks = newHooks;
            newHooks.TryInstall();
            summary = newHooks.Summary;
            hookSummary = summary;
            scanner.Start();
            scannerWasRunning = true;
        }

        Services.Log.Information("大区分组补丁已启用：{Summary}", summary);
    }

    internal void Disable()
    {
        WorldLoadHooks? oldHooks;
        WorldExdfPage? oldPage;
        lock (gate)
        {
            if (!enabled)
                return;

            enabled = false;
            oldHooks = hooks;
            hooks = null;
            oldPage = page;
            page = null;
            pendingHandles.Clear();
            everValidated = false;
            hookSummary = "已停止";
            lastResult = CreateEmptyResult("补丁已关闭");
            pageStatus = "补丁已关闭";
            cacheStatus = "正在还原";
            cacheAvailable = false;
        }

        oldHooks?.Dispose();
        scanner.Stop();

        var restoredPageRows = 0;
        if (oldPage != null)
        {
            try
            {
                restoredPageRows = oldPage.RestoreRules(WorldRules.All);
            }
            catch (Exception ex)
            {
                Services.Log.Warning(ex, "还原 World 数据页失败");
            }
        }

        var cacheOk = RuntimeWorldCache.TrySync(
            WorldRules.All,
            restore: true,
            out var restoredCacheFields,
            out var cacheNote);

        lock (gate)
        {
            if (!enabled)
            {
                cacheAvailable = cacheOk;
                cacheStatus = cacheNote;
            }
        }

        Services.Log.Information(
            "补丁已关闭：数据页恢复 {PageRows} 行，运行时缓存恢复 {CacheFields} 个字段（{CacheNote}）",
            restoredPageRows,
            restoredCacheFields,
            cacheNote);
    }

    /// <summary>手动触发一次复检；数据页还在时直接重写，否则重新开始扫描。</summary>
    internal void Refresh()
    {
        lock (gate)
        {
            if (!enabled)
                return;

            pendingHandles.Clear();
            if (page != null)
            {
                if (page.IsAlive())
                {
                    ApplyPageLocked(page, "手动刷新");
                    lastCacheSyncAt = 0;
                    return;
                }

                page = null;
            }

            scanner.Stop();
            scanner.Start();
            scannerWasRunning = true;
            nextScanAt = long.MaxValue;
            lastResult = CreateEmptyResult("正在重新扫描游戏内存");
            pageStatus = "正在重新扫描游戏内的 World 数据页…";
        }
    }

    internal GroupingSnapshot GetSnapshot()
    {
        lock (gate)
        {
            return new GroupingSnapshot
            {
                Enabled = enabled,
                HookSummary = hookSummary,
                PageFound = page != null,
                PageAddress = page?.Address ?? nint.Zero,
                PageStatus = pageStatus,
                Rows = lastResult.RowStatuses,
                Scanning = scanner.IsRunning,
                ScanProgress = scanner.ProgressPercent,
                ScanStatus = scanner.Status,
                CacheAvailable = cacheAvailable,
                CacheStatus = cacheStatus,
                Validated = everValidated,
            };
        }
    }

    /// <summary>由 IFramework.Update 驱动的轻量主线程处理。</summary>
    internal void Update()
    {
        lock (gate)
        {
            if (!enabled)
                return;

            var now = Environment.TickCount64;
            if (hooks != null)
                hookSummary = hooks.Summary;

            ProcessPendingHandlesLocked(now);

            if (page != null && now - lastPageCheckAt >= 1500)
            {
                if (page.IsAlive())
                {
                    ApplyPageLocked(page, "定时复检");
                }
                else
                {
                    page = null;
                    lastResult = CreateEmptyResult("World 数据页已释放，等待重新加载");
                    pageStatus = "World 数据页已释放，等待游戏重新加载…";
                    nextScanAt = 0;
                    lastCacheSyncAt = 0;
                }
            }

            HandleScannerLocked(now);

            if (everValidated && now - lastCacheSyncAt >= 1000)
            {
                lastCacheSyncAt = now;
                SyncRuntimeCacheLocked();
            }
        }
    }

    private void OnWorldResourceLoaded(nint handle, bool synchronous)
    {
        try
        {
            lock (gate)
            {
                if (!enabled || handle == nint.Zero)
                    return;

                if (WorldPageLocator.TryOpenFromHandle(handle, out var found) && found != null)
                {
                    ApplyPageLocked(found, synchronous ? "加载拦截" : "异步加载");
                }
                else
                {
                    pendingHandles[handle] = Environment.TickCount64 + 5000;
                }
            }
        }
        catch (Exception ex)
        {
            // 从游戏资源加载调用栈进入托管代码，异常必须在这里消化。
            Services.Log.Error(ex, "World 资源加载回调处理失败");
        }
    }

    private void ProcessPendingHandlesLocked(long now)
    {
        if (pendingHandles.Count == 0 || now - lastPendingAttemptAt < 25)
            return;

        lastPendingAttemptAt = now;
        List<nint>? remove = null;
        foreach (var (handle, deadline) in pendingHandles)
        {
            if (now >= deadline)
            {
                remove ??= [];
                remove.Add(handle);
                continue;
            }

            if (WorldPageLocator.TryOpenFromHandle(handle, out var found) && found != null)
            {
                if (page == null)
                    ApplyPageLocked(found, "延迟加载");

                remove ??= [];
                remove.Add(handle);
            }
        }

        if (remove != null)
        {
            foreach (var handle in remove)
                pendingHandles.Remove(handle);
        }
    }

    private void HandleScannerLocked(long now)
    {
        var running = scanner.IsRunning;
        if (running)
            scannerWasRunning = true;

        if (scannerWasRunning && !running)
        {
            scannerWasRunning = false;
            var found = scanner.TakeFoundPage();
            if (found != null)
            {
                if (page == null)
                {
                    if (found.IsAlive())
                    {
                        ApplyPageLocked(found, "内存扫描");
                    }
                    else
                    {
                        pageStatus = "找到的数据页已失效，准备重新扫描";
                        nextScanAt = now + 5_000;
                    }
                }
            }
            else if (page == null)
            {
                pageStatus = scanner.Status;
                nextScanAt = now + 15_000;
                if (now - lastNoPageLogAt >= 60_000)
                {
                    lastNoPageLogAt = now;
                    Services.Log.Warning("{Status}，稍后重试", scanner.Status);
                }
            }
        }

        if (page == null && !scanner.IsRunning && now >= nextScanAt)
        {
            scanner.Start();
            scannerWasRunning = true;
            nextScanAt = long.MaxValue;
            pageStatus = "正在扫描游戏内的 World 数据页…";
        }
    }

    private void ApplyPageLocked(WorldExdfPage newPage, string source)
    {
        var pageChanged = page == null || page.Address != newPage.Address;
        if (pageChanged)
        {
            Services.Log.Information(
                "{Source}定位到 World 数据页 0x{Address:X}",
                source,
                newPage.Address.ToInt64());
        }

        page = newPage;
        everValidated = true;

        var previousUpdated = lastResult.UpdatedRows;
        var previousFailed = lastResult.FailedRows;
        var result = newPage.ApplyRules(WorldRules.All);
        lastResult = result;
        pageStatus = result.Summary;
        lastPageCheckAt = Environment.TickCount64;
        lastCacheSyncAt = 0;

        if (result.FailedRows > 0 && previousFailed == 0)
        {
            Services.Log.Warning(
                "{Source}改写部分失败：{Summary}",
                source,
                result.Summary);
        }
        else if (result.UpdatedRows > 0 && previousUpdated == 0)
        {
            Services.Log.Information(
                "{Source}已改写 World 表：{Summary}",
                source,
                result.Summary);
        }
    }

    private void SyncRuntimeCacheLocked()
    {
        if (RuntimeWorldCache.TrySync(
                WorldRules.All,
                restore: false,
                out var changedFields,
                out var note))
        {
            cacheAvailable = true;
            cacheStatus = note;
            if (changedFields > 0)
                Services.Log.Information("已同步 WorldHelper：{Note}", note);
        }
        else
        {
            cacheAvailable = false;
            cacheStatus = note;
        }
    }

    private static WorldPatchResult CreateEmptyResult(string summary)
    {
        return new WorldPatchResult
        {
            RowStatuses = [],
            Summary = summary,
        };
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        Disable();
        scanner.Dispose();
    }
}
