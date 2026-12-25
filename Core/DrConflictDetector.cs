using Dalamud.Plugin;

namespace WorldGrouping;

/// <summary>DR（DailyRoutines）潜在冲突状态。</summary>
internal enum DrConflictState
{
    /// <summary>读取失败或状态无法判断。</summary>
    Unknown,

    /// <summary>DR 插件未安装或未加载。</summary>
    NotInstalled,

    /// <summary>DR 已加载（与本插件覆盖层存在潜在冲突）。</summary>
    Active,
}

/// <summary>
/// 检测 DailyRoutines 插件本体是否已加载。
/// 卫月公开 API 只能读到插件整体是否加载，无法可靠区分 DR 内部具体模块的开关；
/// 按方案 A：只要 DR 本体已加载即视为潜在冲突，由调用方决定是否收起我方覆盖层。
/// 任何枚举异常都降级为 <see cref="DrConflictState.Unknown"/>，不影响主流程。
/// </summary>
internal sealed class DrConflictDetector
{
    private const string DailyRoutinesInternalName = "DailyRoutines";
    private static readonly TimeSpan CacheInterval = TimeSpan.FromSeconds(1);

    private readonly IDalamudPluginInterface pluginInterface;
    private DrConflictState cached = DrConflictState.Unknown;
    private DateTime cachedAt = DateTime.MinValue;
    private DrConflictState lastLoggedState = DrConflictState.Unknown;

    /// <summary>最近一次解析的诊断信息，便于在日志/界面排查。</summary>
    public string Diagnostic { get; private set; } = "";

    public DrConflictDetector(IDalamudPluginInterface pluginInterface)
    {
        this.pluginInterface = pluginInterface;
    }

    public DrConflictState GetState()
    {
        if (cached != DrConflictState.Unknown && DateTime.UtcNow - cachedAt < CacheInterval)
            return cached;

        cached = Resolve();
        cachedAt = DateTime.UtcNow;

        // 只在状态发生跳变时写日志，避免每秒刷屏；首帧与恢复/冲突切换都能留痕。
        if (cached != lastLoggedState)
        {
            lastLoggedState = cached;
            Services.Log.Warning("[DR检测] {State} | {Diagnostic}", cached, Diagnostic);
        }

        return cached;
    }

    private DrConflictState Resolve()
    {
        try
        {
            var installed = pluginInterface.InstalledPlugins.ToList();
            var dr = installed.FirstOrDefault(p => p.InternalName == DailyRoutinesInternalName);
            var loaded = dr is { IsLoaded: true };
            Diagnostic = $"installed={installed.Count}; DR IsLoaded={loaded}";
            return loaded ? DrConflictState.Active : DrConflictState.NotInstalled;
        }
        catch (Exception ex)
        {
            Diagnostic = $"异常: {ex.GetType().Name}: {ex.Message}";
            return DrConflictState.Unknown;
        }
    }
}
