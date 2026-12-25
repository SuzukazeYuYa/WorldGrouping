# 世界分组（WorldGrouping）

<img src="docs/icon.png" width="128" alt="世界分组图标">

国服《最终幻想14》卫月（Dalamud）插件，把服务器按 **陆行鸟 / 莫古力 / 猫小胖 / 豆豆柴** 四个大区分组展示，缓解服务器过多、难以查找的问题。覆盖两处游戏界面：

- **角色选择界面**：用 AddonToolkit 原生界面覆盖层按四大区分组显示服务器，支持大区下拉切换，并可隐藏当前无人的世界。
- **跨界传送界面**：在游戏加载 / 读取 World 表时改写大区字段，让游戏自带的跨界传送窗口重新按四大区分组。

![游戏原生跨界传送窗口显示大区分组与服务器列表](docs/native-grouping.png)

## 功能

- **选人覆盖层分组**：角色选择界面按四大区排列服务器，头部下拉切换大区；可勾选隐藏无人世界；可独立开关。
- **跨界传送分组**：Hook 两个 World 表加载函数，并在后台扫描已有数据页作为兜底；关闭或卸载插件时自动把字段还原为合并后的原值，不修改任何游戏文件。
- **冲突自动让位**：检测到 DailyRoutines 加载了同类服务器选择功能时，可自动收起本插件的选人覆盖层，避免两套界面同时作用于同一 Addon。
- **状态与设置窗**：游戏内查看钩子、数据页、缓存状态，以及 DailyRoutines 加载状态；各项开关即时生效并持久化保存。

## 安装

1. 将 `WorldGrouping.dll`、`WorldGrouping.json`、`WorldGrouping.deps.json` 和 `images` 文件夹放到同一个目录。
2. 游戏内 `/xlsettings` →「实验性功能」→「开发插件位置」，选择该目录里的 `WorldGrouping.dll`。
3. `/xlplugins` 里启用「世界分组」。
4. 刚启用跨界传送分组后，关闭并重新打开一次「跨界传送」窗口，让游戏按新数据重建列表。

## 配置

配置文件位于 `%APPDATA%\XIVLauncherCN\pluginConfigs\WorldGrouping.json`，对应设置窗中的开关：

| 配置项 | 说明 | 默认 |
| --- | --- | --- |
| `Enabled` | 跨界传送分组补丁开关（改写 World 表大区字段） | 开 |
| `EnableServerSelect` | 角色选择界面服务器分组覆盖层开关 | 开 |
| `AutoDisableOnDrConflict` | 检测到 DailyRoutines 同类功能加载时自动收起选人覆盖层 | 开 |
| `HideEmptyWorlds` | 分组列表中隐藏当前无人的世界 | 开 |

## 命令

| 命令 | 作用 |
| --- | --- |
| `/wg` | 打开 / 关闭状态与设置窗口 |
| `/wg status` | 在聊天栏输出当前运行状态 |
| `/wg refresh` | 立即复检 World 数据页，页面已释放时重新扫描 |
| `/wg on` / `/wg off` | 启用 / 关闭跨界传送分组补丁并还原字段 |
| `/wg debug` | 把诊断信息写入 `/xllog` |

## 工作原理

- 选人覆盖层通过 AddonToolkit 挂载到 `_CharaSelectWorldServer` Addon，监听其生命周期事件后重建分组列表；关闭时还原原生列表。
- 跨界传送分组通过 Dalamud `IGameInteropProvider` 挂钩 `ResourceHandle` 的两个加载函数，在 `exd/world_*.exd` 数据页返回后改写 `DataCenter` / `LogicalDataCenter` 字段；后台扫描与 `WorldHelper` 缓存同步作为兜底。

实现细节、规则表、图标机制、测试与排错见 [docs/development.md](docs/development.md)。

## 第三方依赖

| 依赖 | 用途 | 来源 / 许可 |
| --- | --- | --- |
| Dalamud 框架（API 15） | 插件宿主、服务注入、钩子、命令、ImGui 绑定 | [goatcorp/Dalamud](https://github.com/goatcorp/Dalamud)，卫月框架 |
| AddonToolkit | 原生界面节点 / 组件封装（选人覆盖层） | AtmoOmen，[MIT](https://github.com/AtmoOmen)；源自 MidoriKami 的 KamiToolKit（MIT） |
| OmenTools | 游戏数据与互操作封装，AddonToolkit 的运行依赖 | AtmoOmen |
| FFXIVClientStructs.Expansion | FFXIV 客户端结构体互操作 | AtmoOmen |
| Newtonsoft.Json | 插件配置序列化 | MIT |
| DalamudPackager | 构建期插件清单打包（仅构建工具） | MIT |
| DotNet.ReproducibleBuilds | 可复现构建（仅构建工具） | MIT / Apache-2.0 |

> 运行目录下随插件分发的 Harmony、Reloaded.Hooks、Serilog、SQLitePCLRaw、Microsoft.Extensions 等 DLL，均为上述框架与库的间接传递依赖，本插件不直接调用。

## 参考代码来源

- **XivWorldGrouping**（ACT 插件，作者 Souma）：World.exd 的行布局、字段偏移、校验列以及 23 条服务器改写规则参考自该项目；本插件在此基础上做了面向 Dalamud API 15 的独立重写。
- **DailyRoutines** 模块 `OptimizedCharaSelectWorldServer`（作者 AtmoOmen）：选人世界服务器 Addon 的生命周期挂载、覆盖层交互以及 AddonToolkit / OmenTools 用法参考自该模块；其所使用的 AddonToolkit、OmenTools、FFXIVClientStructs.Expansion 即上表第三方依赖。

## 注意事项

- 请勿与其它修改 World 表大区字段的插件同时启用，它们会争抢同一批内存值，关闭其中一个时可能把另一个刚写入的值覆盖回去。
- 跨界传送分组会影响所有读取 World 表的游戏界面（跨界传送、角色列表、排队信息等）。

## 免责声明

- 本项目为个人兴趣作品，与 Square Enix、盛趣游戏及卫月（Dalamud）官方均无关联。
- 插件通过 Hook 与内存改写实现功能，**使用风险由使用者自行承担**；请自行确认是否符合游戏服务条款及所在平台的插件使用规定。
- 因使用本插件导致的账号处罚、客户端异常、数据损失等后果，作者不承担责任。
- 游戏更新可能导致插件失效或行为异常，请及时停用并反馈。

## 开发

构建方式、实现原理、规则表、图标机制、测试与排错请看 [docs/development.md](docs/development.md)。
