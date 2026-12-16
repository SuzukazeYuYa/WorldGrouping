using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace WorldGrouping;

internal sealed class MainWindow
{
    private static readonly Vector4 Green = new(0.43f, 0.84f, 0.50f, 1f);
    private static readonly Vector4 Yellow = new(0.96f, 0.74f, 0.35f, 1f);
    private static readonly Vector4 Red = new(0.95f, 0.43f, 0.43f, 1f);
    private static readonly Vector4 Gray = new(0.64f, 0.65f, 0.68f, 1f);

    private readonly WorldGroupingController controller;
    private readonly Configuration config;
    private bool isOpen;
    private bool resetScroll;

    internal MainWindow(WorldGroupingController controller, Configuration config)
    {
        this.controller = controller;
        this.config = config;
    }

    internal void Toggle()
    {
        if (isOpen)
        {
            isOpen = false;
            return;
        }

        isOpen = true;
        resetScroll = true;
    }

    internal void Draw()
    {
        if (!isOpen)
            return;

        var displaySize = ImGui.GetIO().DisplaySize;
        var maxWindowSize = new Vector2(
            MathF.Max(520f, displaySize.X - 40f),
            MathF.Max(360f, displaySize.Y - 80f));
        ImGui.SetNextWindowSize(new Vector2(MathF.Min(680f, maxWindowSize.X), MathF.Min(680f, maxWindowSize.Y)), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSizeConstraints(new Vector2(520f, 320f), maxWindowSize);
        var visible = ImGui.Begin("世界分组", ref isOpen);
        if (!visible)
        {
            ImGui.End();
            return;
        }

        if (resetScroll)
        {
            ImGui.SetScrollY(0f);
            resetScroll = false;
        }

        ImGui.TextWrapped(
            "在游戏加载或读取 World 表时，把服务器的 DataCenter / LogicalDataCenter 从合并值 101 "
            + "恢复为各自的大区，让游戏自带的「跨界传送」窗口重新显示大区分组。"
            + "补丁只改写游戏内存，不修改游戏文件。");

        ImGui.Separator();

        var enabled = config.Enabled;
        if (ImGui.Checkbox("启用大区分组补丁", ref enabled))
        {
            config.Enabled = enabled;
            config.Save();
            if (enabled)
                controller.Enable();
            else
                controller.Disable();
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip(
                "开启后需要关闭并重新打开「跨界传送」窗口，才能让游戏按新数据重建列表。\n"
                + "关闭时会尝试把规则涉及的字段恢复为合并后的原值；如果界面没有立即恢复，请重开窗口或重启游戏。");
        }

        var snapshot = controller.GetSnapshot();

        if (!snapshot.Enabled)
        {
            ImGui.Separator();
            ImGui.TextColored(Gray, "补丁当前已关闭。");
        }

        if (snapshot.Scanning)
        {
            ImGui.TextColored(Yellow, $"正在扫描游戏内存：{snapshot.ScanProgress}%");
        }

        ImGui.Separator();
        ImGui.TextUnformatted("运行状态");

        if (ImGui.BeginTable(
                "##wg-status",
                2,
                ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH))
        {
            ImGui.TableSetupColumn("项目", ImGuiTableColumnFlags.WidthFixed, 110f);
            ImGui.TableSetupColumn("当前状态", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();

            DrawStatusRow("加载钩子", snapshot.HookSummary, HookColor(snapshot));
            DrawStatusRow("World 数据页", snapshot.PageStatus, PageColor(snapshot));
            DrawStatusRow("运行时缓存", snapshot.CacheStatus, snapshot.CacheAvailable ? Green : Gray);
            ImGui.EndTable();
        }

        if (snapshot.Enabled && snapshot.Validated && !snapshot.PageFound)
        {
            ImGui.TextColored(
                Yellow,
                "数据页尚未定位完成；后台扫描通常需要数秒。也可以进入角色选择/登录界面，让游戏重新加载数据。");
        }

        ImGui.Separator();
        ImGui.TextWrapped(
            "服务器的原值为 101（合并后的陆行鸟大区）。下表只列出需要恢复到莫古力 / 猫小胖 / 豆豆柴的服务器；"
            + "陆行鸟的服务器保持 101，无需改写。");

        var statusByRow = new Dictionary<uint, WorldRowStatus>();
        foreach (var rowStatus in snapshot.Rows)
            statusByRow[rowStatus.Rule.RowId] = rowStatus;

        foreach (var dataCenterId in WorldRules.TargetDataCenters)
        {
            ImGui.Separator();
            ImGui.TextUnformatted(WorldRules.DataCenterName(dataCenterId));

            var tableId = $"##wg-dc-{dataCenterId}";
            if (!ImGui.BeginTable(
                    tableId,
                    3,
                    ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH))
            {
                continue;
            }

            ImGui.TableSetupColumn("服务器", ImGuiTableColumnFlags.WidthStretch, 1.0f);
            ImGui.TableSetupColumn("当前大区", ImGuiTableColumnFlags.WidthStretch, 1.5f);
            ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthStretch, 1.1f);
            ImGui.TableHeadersRow();

            foreach (var rule in WorldRules.All)
            {
                if (rule.TargetDataCenter != dataCenterId)
                    continue;

                statusByRow.TryGetValue(rule.RowId, out var rowStatus);
                ImGui.TableNextRow();

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(rule.DisplayName);

                ImGui.TableNextColumn();
                var currentText = rowStatus == null
                    ? "-"
                    : WorldRules.CurrentDataCenterText(rowStatus.DataCenter, rowStatus.LogicalDataCenter);
                ImGui.TextUnformatted(currentText);

                ImGui.TableNextColumn();
                var (stateText, stateColor) = DescribeState(rowStatus, snapshot);
                ImGui.TextColored(stateColor, stateText);
            }

            ImGui.EndTable();
        }

        ImGui.Separator();

        if (ImGui.Button("立即复检"))
            controller.Refresh();

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("重新检查当前 World 数据页；如果数据页已释放，会重新扫描游戏内存。");
        }

        ImGui.SameLine();
        ImGui.TextColored(
            Gray,
            snapshot.PageFound
                ? $"已定位页面：0x{snapshot.PageAddress.ToInt64():X}，已生效 {snapshot.Rows.Count(row => row.IsPatched)}/{WorldRules.All.Count} 项"
                : $"尚未定位数据页，共 {WorldRules.All.Count} 条规则");

        ImGui.Separator();
        ImGui.TextWrapped(
            "注意：这会影响所有读取 World 表的游戏界面（跨界传送、角色列表、排队信息等），并可能与其它修改 World 表的插件冲突。"
            + "请勿与其它大区补丁同时启用。");
        ImGui.TextWrapped("命令：/wg 打开窗口；/wg status 查看状态；/wg refresh 复检；/wg on|off 启停。");

        ImGui.End();
    }

    private static void DrawStatusRow(string label, string value, Vector4 color)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(label);
        ImGui.TableNextColumn();
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        ImGui.TextWrapped(value);
        ImGui.PopStyleColor();
    }

    private static Vector4 HookColor(GroupingSnapshot snapshot)
    {
        if (!snapshot.Enabled)
            return Gray;
        return snapshot.HookSummary.Contains("已挂钩", StringComparison.Ordinal)
            ? Green
            : Yellow;
    }

    private static Vector4 PageColor(GroupingSnapshot snapshot)
    {
        if (!snapshot.Enabled)
            return Gray;
        if (snapshot.PageFound)
            return snapshot.Rows.Any(row => row.IsPatched) ? Green : Yellow;
        return Yellow;
    }

    private static (string Text, Vector4 Color) DescribeState(
        WorldRowStatus? status,
        GroupingSnapshot snapshot)
    {
        if (!snapshot.Enabled)
            return ("补丁已关闭", Gray);
        if (status == null)
            return (snapshot.PageFound ? "等待检测" : "等待数据页", Gray);
        if (status.IsPatched)
            return ("已生效", Green);

        var note = status.Note;
        return note switch
        {
            "写入失败" or "读取失败" => (note, Red),
            "表结构已变更" => ("已跳过（表结构变化）", Yellow),
            "原值不匹配" => ("已跳过（原值不同）", Yellow),
            "未找到 RowId" => ("未找到该行", Yellow),
            "行边界越界" => ("已跳过（越界）", Yellow),
            _ => (note, Yellow),
        };
    }
}
