using System.Numerics;
using Dalamud.Bindings.ImGui;
using WorldGrouping.UI;

namespace WorldGrouping;

internal sealed class MainWindow
{
    private static readonly Vector4 Green = new(0.43f, 0.84f, 0.50f, 1f);
    private static readonly Vector4 Yellow = new(0.96f, 0.74f, 0.35f, 1f);
    private static readonly Vector4 Red = new(0.95f, 0.43f, 0.43f, 1f);
    private static readonly Vector4 Gray = new(0.64f, 0.65f, 0.68f, 1f);
    private static readonly Vector4 SectionTitle = new(0.55f, 0.78f, 0.98f, 1f);

    private readonly WorldGroupingController controller;
    private readonly Configuration config;
    private readonly CharaSelectWorldGroupOverlay? overlay;
    private readonly DrConflictDetector detector;
    private bool isOpen;
    private bool resetScroll;

    internal MainWindow(
        WorldGroupingController controller,
        Configuration config,
        CharaSelectWorldGroupOverlay? overlay,
        DrConflictDetector detector)
    {
        this.controller = controller;
        this.config = config;
        this.overlay = overlay;
        this.detector = detector;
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

        var snapshot = controller.GetSnapshot();
        var drState = detector.GetState();

        // ===== 角色选择 =====
        DrawSectionTitle("角色选择");
        ImGui.Indent();

        var serverSelect = config.EnableServerSelect;
        if (ImGui.Checkbox("开启服务器分组", ref serverSelect))
        {
            config.EnableServerSelect = serverSelect;
            config.Save();
            overlay?.SetServerSelect(serverSelect);
        }

        // 主分组开关未开启时，不允许操作「自动关闭 DR 冲突」选项。
        if (!config.EnableServerSelect)
            ImGui.BeginDisabled(true);
        var autoDisable = config.AutoDisableOnDrConflict;
        if (ImGui.Checkbox("DailyRoutines 加载时自动关闭分组", ref autoDisable))
        {
            config.AutoDisableOnDrConflict = autoDisable;
            config.Save();
            overlay?.ReevaluateConflict();
        }
        if (!config.EnableServerSelect)
            ImGui.EndDisabled();

        // DR 状态行仅在开启「自动关闭 DR 冲突」后才展示。
        if (config.AutoDisableOnDrConflict)
        {
            var (drText, drColor) = DrStatus(drState);
            ImGui.TextUnformatted("DailyRoutines 状态：");
            ImGui.SameLine();
            ImGui.TextColored(drColor, drText);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(detector.Diagnostic);
        }

        ImGui.Unindent();
        ImGui.Separator();

        // ===== 跨界传送 =====
        DrawSectionTitle("跨界传送");
        ImGui.Indent();

        var enabled = config.Enabled;
        if (ImGui.Checkbox("开启服务器分组", ref enabled))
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

        DrawStatusLine("钩子", snapshot.HookSummary, HookColor(snapshot));
        DrawStatusLine("数据页", snapshot.PageStatus, PageColor(snapshot));
        DrawStatusLine("缓存", snapshot.CacheStatus, snapshot.CacheAvailable ? Green : Gray);

        if (ImGui.Button("立即复检"))
            controller.Refresh();

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("重新检查当前 World 数据页；如果数据页已释放，会重新扫描游戏内存。");
        }

        ImGui.TextWrapped("复检：重新检查当前 World 数据页；如果数据页已释放，会重新扫描游戏内存。");

        ImGui.Unindent();
        ImGui.Separator();

        // ===== 注意事项 =====
        DrawSectionTitle("注意事项");
        ImGui.Indent();
        ImGui.TextWrapped(
            "注意：这会影响所有读取 World 表的游戏界面（跨界传送、角色列表、排队信息等），并可能与其它修改 World 表的插件冲突。"
            + "请勿与其它大区补丁同时启用。");
        ImGui.Unindent();
        ImGui.Separator();

        // ===== 命令行 =====
        DrawSectionTitle("命令行");
        ImGui.Indent();
        ImGui.TextWrapped("命令：/wg 打开窗口；/wg status 查看状态；/wg refresh 复检；/wg on|off 启停。");
        ImGui.Unindent();

        ImGui.End();
    }

    private static void DrawSectionTitle(string text)
    {
        ImGui.TextColored(SectionTitle, text);
    }

    private static void DrawStatusLine(string label, string value, Vector4 color)
    {
        ImGui.TextUnformatted($"{label}：");
        ImGui.SameLine();
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        ImGui.TextWrapped(value);
        ImGui.PopStyleColor();
    }

    private static (string Text, Vector4 Color) DrStatus(DrConflictState state) => state switch
    {
        DrConflictState.Active => ("已加载（冲突）", Red),
        DrConflictState.NotInstalled => ("未加载", Green),
        _ => ("状态未知", Yellow),
    };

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
}
