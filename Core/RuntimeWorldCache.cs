using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.STD;

namespace WorldGrouping;

/// <summary>
/// 同步游戏运行时的世界缓存。
/// WorldHelper 在登录时从 World 表生成拷贝；Dalamud 插件在游戏启动后才加载时，
/// 即使改写了 EXD 数据页，已有缓存仍保存旧的大区字段。这里按同一份规则表更新缓存副本，
/// 让原生「跨界传送」界面拿到一致的数据。
/// </summary>
internal static unsafe class RuntimeWorldCache
{
    private const int DataCenterOffset = 2;
    private const int LogicalDataCenterOffset = 3;

    internal static bool TrySync(
        IReadOnlyList<WorldPatchRule> rules,
        bool restore,
        out int changed,
        out string note)
    {
        changed = 0;
        try
        {
            var helper = WorldHelper.Instance();
            if (helper == null)
            {
                note = "WorldHelper 尚未就绪";
                return false;
            }

            if (!helper->IsLoaded)
            {
                note = "WorldHelper 尚未加载";
                return false;
            }

            foreach (var rule in rules)
            {
                var mapTarget = restore ? rule.ExpectedDataCenter : rule.TargetDataCenter;
                var ruleChanged = UpdateWorldCacheEntry(
                    helper->AllWorlds,
                    rule.RowId,
                    mapTarget,
                    restore,
                    rule.TargetDataCenter);
                ruleChanged += UpdateWorldCacheEntry(
                    helper->DataCenterWorlds,
                    rule.RowId,
                    mapTarget,
                    restore,
                    rule.TargetDataCenter);

                changed += ruleChanged;
            }

            note = restore
                ? $"缓存还原 {changed} 个字段"
                : changed > 0
                    ? $"缓存同步 {changed} 个字段"
                    : "缓存已一致";
            return true;
        }
        catch (Exception ex)
        {
            note = $"缓存同步异常：{ex.Message}";
            Services.Log.Warning(ex, "同步 WorldHelper 缓存失败");
            return false;
        }
    }

    /// <summary>供 /wg debug 使用：读出游戏当前持有的缓存概况。</summary>
    internal static string Describe()
    {
        try
        {
            var helper = WorldHelper.Instance();
            if (helper == null)
                return "WorldHelper=null";
            if (!helper->IsLoaded)
                return $"WorldHelper.IsLoaded=false AllWorlds={helper->AllWorlds.Count} DataCenterWorlds={helper->DataCenterWorlds.Count}";

            var dcHelper = DataCenterHelper.Instance();
            var centers = dcHelper == null ? "DataCenterHelper=null" : $"DataCenterHelper.DataCenters={dcHelper->DataCenters.Count}";
            return $"WorldHelper.IsLoaded=true AllWorlds={helper->AllWorlds.Count} "
                   + $"DataCenterWorlds={helper->DataCenterWorlds.Count}; {centers}";
        }
        catch (Exception ex)
        {
            return $"读取缓存概况失败：{ex.Message}";
        }
    }

    private static int UpdateWorldCacheEntry(
        StdMap<ushort, WorldHelper.World> map,
        uint rowId,
        byte value,
        bool onlyIfCurrentIsTarget,
        byte targetToUndo)
    {
        if (rowId > ushort.MaxValue)
            return 0;

        if (!map.TryGetValuePointer((ushort)rowId, out var world) || world == null)
            return 0;

        var bytes = (byte*)world;
        var changed = 0;

        // WorldHelper.World 的 +2 / +3 字节对应 World 表的 DataCenter / LogicalDataCenter。
        // 只改 +2 时，界面仍会按 +3 的旧值把所有服务器判成同一个大区。
        if (!onlyIfCurrentIsTarget || bytes[DataCenterOffset] == targetToUndo)
        {
            if (bytes[DataCenterOffset] != value)
            {
                bytes[DataCenterOffset] = value;
                changed++;
            }
        }

        if (!onlyIfCurrentIsTarget || bytes[LogicalDataCenterOffset] == targetToUndo)
        {
            if (bytes[LogicalDataCenterOffset] != value)
            {
                bytes[LogicalDataCenterOffset] = value;
                changed++;
            }
        }

        return changed;
    }
}
