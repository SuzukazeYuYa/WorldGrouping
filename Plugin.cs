using AddonToolkit;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using OmenTools;
using WorldGrouping.UI;

namespace WorldGrouping;

public sealed class Plugin : IDalamudPlugin
{
    internal const string CommandName = "/wg";
    internal const string CommandHelp =
        "打开世界分组窗口；参数：status / refresh / on / off / debug";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly Configuration config;
    private readonly WorldGroupingController controller;
    private readonly MainWindow window;
    private readonly CharaSelectWorldGroupOverlay? overlay;
    private readonly DrConflictDetector drDetector;
    private bool? lastDrConflictActive;
    private long lastUpdateErrorLogAt;

    public Plugin(IDalamudPluginInterface pluginInterface)
    {
        this.pluginInterface = pluginInterface;
        pluginInterface.Create<Services>();

        config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        config.Initialize(pluginInterface);

        controller = new WorldGroupingController();
        drDetector = new DrConflictDetector(pluginInterface);
        overlay = new CharaSelectWorldGroupOverlay(config, drDetector);
        window = new MainWindow(controller, config, overlay, drDetector);

        _ = InitOverlayFrameworkAsync();

        Services.Framework.Update += OnFrameworkUpdate;
        Services.Commands.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = CommandHelp,
        });
        pluginInterface.UiBuilder.Draw += window.Draw;
        pluginInterface.UiBuilder.OpenConfigUi += window.Toggle;
        pluginInterface.UiBuilder.OpenMainUi += window.Toggle;

        if (config.Enabled)
            controller.Enable();

        Services.Log.Information("已加载，补丁默认启用={Enabled}", config.Enabled);
    }

    public void Dispose()
    {
        Services.Framework.Update -= OnFrameworkUpdate;
        Services.Commands.RemoveHandler(CommandName);
        pluginInterface.UiBuilder.Draw -= window.Draw;
        pluginInterface.UiBuilder.OpenConfigUi -= window.Toggle;
        pluginInterface.UiBuilder.OpenMainUi -= window.Toggle;

        overlay?.Dispose();
        DisposeOverlayFramework();

        controller.Dispose();
        Services.Log.Information("已卸载");
    }

    private async Task InitOverlayFrameworkAsync()
    {
        try
        {
            await DService.InitAsync(pluginInterface);
            await AddonToolkitLibrary.InitAsync();
            overlay?.RefreshOverlay();
        }
        catch (Exception ex)
        {
            Services.Log.Error(ex, "分组覆盖层框架初始化失败，角色选择世界列表可能保持原生样式。");
        }
    }

    private void DisposeOverlayFramework()
    {
        // 不同步阻塞等待异步释放：这些方法会回调度到框架线程，主线程自等待会死锁。
        _ = DisposeOverlayFrameworkAsync();
    }

    private async Task DisposeOverlayFrameworkAsync()
    {
        try
        {
            await AddonToolkitLibrary.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Services.Log.Debug(ex, "AddonToolkit 释放异常。");
        }

        try
        {
            await DService.UninitAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Services.Log.Debug(ex, "OmenTools 释放异常。");
        }
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        try
        {
            controller.Update();

            var conflictActive = config.AutoDisableOnDrConflict
                && drDetector.GetState() == DrConflictState.Active;
            if (conflictActive != lastDrConflictActive)
            {
                lastDrConflictActive = conflictActive;
                overlay?.ReevaluateConflict();
            }
        }
        catch (Exception ex)
        {
            var now = Environment.TickCount64;
            if (now - lastUpdateErrorLogAt >= 5000)
            {
                lastUpdateErrorLogAt = now;
                Services.Log.Error(ex, "更新循环异常");
            }
        }
    }

    private void OnCommand(string command, string arguments)
    {
        var args = arguments.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (args.Length == 0)
        {
            window.Toggle();
            return;
        }

        switch (args[0].ToLowerInvariant())
        {
            case "status":
            {
                var snapshot = controller.GetSnapshot();
                var text = snapshot.Enabled
                    ? $"补丁=开启；钩子={snapshot.HookSummary}；数据页={snapshot.PageStatus}；缓存={snapshot.CacheStatus}"
                    : "补丁=关闭";
                Services.Chat.Print($"[世界分组] {text}");
                break;
            }

            case "refresh":
                controller.Refresh();
                Services.Chat.Print("[世界分组] 已请求重新检查 World 数据页。");
                break;

            case "on":
            case "enable":
                config.Enabled = true;
                config.Save();
                controller.Enable();
                Services.Chat.Print("[世界分组] 已启用分组补丁，请关闭并重新打开跨界传送窗口。");
                break;

            case "off":
            case "disable":
                config.Enabled = false;
                config.Save();
                controller.Disable();
                Services.Chat.Print("[世界分组] 已关闭分组补丁，并恢复规则涉及的字段。");
                break;

            case "debug":
                LogDebug();
                Services.Chat.Print("[世界分组] 诊断信息已写入 /xllog。");
                break;

            default:
                Services.Chat.Print($"[世界分组] /wg {CommandHelp}");
                break;
        }
    }

    private void LogDebug()
    {
        var snapshot = controller.GetSnapshot();
        Services.Log.Information(
            "[debug] Enabled={Enabled} Hook={Hook} PageFound={PageFound} Page={Page} "
            + "PageStatus={PageStatus} Cache={Cache} CacheAvailable={CacheAvailable} Scanning={Scanning} Progress={Progress}",
            snapshot.Enabled,
            snapshot.HookSummary,
            snapshot.PageFound,
            snapshot.PageAddress.ToInt64(),
            snapshot.PageStatus,
            snapshot.CacheStatus,
            snapshot.CacheAvailable,
            snapshot.Scanning,
            snapshot.ScanProgress);
        Services.Log.Information("[debug] {CacheDescribe}", RuntimeWorldCache.Describe());

        foreach (var status in snapshot.Rows)
        {
            Services.Log.Information(
                "[debug] row {RowId} {Name}: dc={DataCenter} ldc={LogicalDataCenter} note={Note}",
                status.Rule.RowId,
                status.Rule.DisplayName,
                status.DataCenter,
                status.LogicalDataCenter,
                status.Note);
        }

        try
        {
            var sheet = Services.Data.Excel.GetSheet<World>();
            if (sheet == null)
            {
                Services.Log.Warning("[debug] Lumina World 表不可用");
                return;
            }

            foreach (var rule in WorldRules.All)
            {
                if (!sheet.TryGetRow(rule.RowId, out var world))
                {
                    Services.Log.Warning(
                        "[debug] Lumina row {RowId} {Name}: 不存在",
                        rule.RowId,
                        rule.DisplayName);
                    continue;
                }

                Services.Log.Information(
                    "[debug] Lumina row {RowId} {Name}: dc={DataCenter}",
                    rule.RowId,
                    rule.DisplayName,
                    world.DataCenter.RowId);
            }
        }
        catch (Exception ex)
        {
            Services.Log.Warning(ex, "[debug] 读取 Lumina World 表失败");
        }
    }
}
