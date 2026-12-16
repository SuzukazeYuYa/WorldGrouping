# 世界分组（WorldGrouping）

<img src="docs/icon.png" width="128" alt="世界分组图标">

国服《最终幻想14》卫月（Dalamud）插件：恢复游戏原生「跨界传送」窗口的四大区分组。

![游戏原生跨界传送窗口显示大区分组与服务器列表](docs/native-grouping.png)

## 实现方式

1. 通过 Dalamud 官方 `IGameInteropProvider` 挂钩 `ResourceHandle` 的两个加载函数：
   - `GetSync(CStringPointer, IntPtr, IntPtr, UInt32)`
   - `GetExplicitAsync(ResourceCategory*, UInt32*, CStringPointer, IntPtr, IntPtr, UInt32)`

   当资源路径是 `exd/world_*.exd` 时，在函数返回后、游戏继续使用数据之前，直接改写 `World.exd` 内存页中的 `DataCenter` 与 `LogicalDataCenter` 字段。不修改任何游戏文件。
2. 由于 Dalamud 插件通常在游戏启动之后才加载，插件还会在后台安全扫描游戏进程中已有的 World EXDF 数据页，作为加载钩子之外的兜底。
3. 游戏登录时会从 World 表生成 `WorldHelper` 缓存。插件会同时同步缓存中每个服务器的 `DataCenter` 与 `LogicalDataCenter` 字节；只改 `DataCenter` 时，原生界面仍会用旧的大区值把列表平铺显示。
4. 约每 1.5 秒复检一次当前数据页与 `WorldHelper`，游戏重载 World 表后会自动恢复分组。
5. 关闭插件或卸载插件时，把规则涉及、且当前值仍为改写后目标值的数据页与缓存字段恢复为合并后的原值 `101`。

`World.exd` 的行格式、字段偏移、校验列和 23 条规则来自 XivWorldGrouping。插件在写入前会校验服务器名、用户类型、区域和标志位；游戏更新导致表结构不匹配时，对应行会被跳过并显示在状态窗口里，而不是强行写入。

## 规则范围

- 目标大区：莫古力 `102`、猫小胖 `103`、豆豆柴 `104`。
- 规则表中的 23 行包含 3 个历史保留服务器行：`168 鲶鱼精`、`190 豆豆柴`、`1200 亚马乌罗提`。当前公开可选的 28 台服务器中需要改写的只有 20 台；陆行鸟的 8 台服务器保持 `101`，因此不会出现在状态列表里。
- 规则表硬编码在 `Core/WorldRules.cs`。如果国服后续调整服务器归属或新增服务器，需要同步更新该表。

## 环境要求

- 国服《最终幻想14》客户端（规则按中文客户端 World 表字段校验）。
- 卫月 API 15 / .NET 10 / Windows x64。本次构建使用的卫月程序集版本为 15.0.4.2。
- 游戏更新后，特征码或行结构可能变化；钩子安装失败或规则校验失败时，日志和状态窗口会给出提示。
- 不要与其它修改 World 表的事后补丁插件同时使用。

## 构建

```powershell
cd D:\Projects\Dalamud\WorldGrouping
dotnet build WorldGrouping.csproj -c Release
```

生成：

```text
bin\Release\WorldGrouping.dll
bin\Release\WorldGrouping.json
bin\Release\WorldGrouping.deps.json
bin\Release\WorldGrouping\latest.zip     ← 打包好的发版 zip
```

开发机上的 `DalamudLibPath` 指向 `%APPDATA%\XIVLauncherCN\addon\Hooks\dev\`。其他机器可在命令行覆盖：

```powershell
dotnet build WorldGrouping.csproj -c Release -p:DalamudLibPath="<你的 Dalamud dev 目录>\"
```

清单文件必须与 `AssemblyName` 同名（`WorldGrouping.json`），否则 DalamudPackager 会报 `Plugin name is required in your manifest`。

## 图标

插件列表里的图标不走网络，直接读 dll 同目录的 `images\icon.png`：

| 位置 | 说明 |
| --- | --- |
| `docs\icon.png` | 唯一源图，512×512 正方形（卫月按 `requireSquare` 校验，上限 512） |
| `bin\Release\images\icon.png` | 构建时由 `docs\icon.png` 经 `Link="images\icon.png"` 拷出，**卫月实际读取的就是这个文件** |
| 清单 `IconUrl` | 兜底：开发插件读不到本地 `images\icon.png` 时才回退到它；正式仓库/自定义源分发时也用它 |

卫月 `PluginImageCache.DownloadPluginIconAsync` 的分支是「开发插件（`IsDev`）先找 `<dll 目录>\images\icon.png`，没有才下载 `IconUrl`」。所以本地调试换图只需替换这个文件，不需要联网，也不需要清单里出现本地路径。改了图之后重启游戏或重新加载开发插件，卫月不会自己刷新已缓存的纹理。

## 安装

推荐作为开发插件加载：

1. 把 `bin\Release` 下的 dll、json、deps.json 连同 `images\icon.png` 一起放到一个固定目录，例如：

   ```text
   F:\FF14\XIVLauncherTestPlugin\WorldGrouping\
   ├─ WorldGrouping.dll
   ├─ WorldGrouping.json
   ├─ WorldGrouping.deps.json
   └─ images\icon.png
   ```

2. 游戏内执行 `/xlsettings`，进入「实验性功能」→「开发插件位置」，选择该目录里的 `WorldGrouping.dll`。
3. 执行 `/xlplugins`，启用「世界分组」。

也可以把 `bin\Release\WorldGrouping\latest.zip` 解压到任意目录后，按同样的步骤添加其中的 DLL。

插件默认启用。加载后请关闭并重新打开游戏原生的「跨界传送」窗口；如果当前角色已经登录了一段时间，后台定位 World 数据页通常需要数秒，偶尔可能接近二十秒。

> 从旧版 `DCGroup2` 升级时注意：插件标识已改为 `WorldGrouping`，卫月会把它当作新插件，需要在 `/xlplugins` 里重新添加；配置文件也变成新的路径，旧的 `Enabled` 设置不会继承。

## 使用

在聊天栏执行：

| 命令 | 作用 |
| --- | --- |
| `/wg` | 打开/关闭状态与设置窗口 |
| `/wg status` | 在聊天栏输出钩子、数据页和运行时缓存状态 |
| `/wg refresh` | 立即复检当前数据页；页面已释放时重新扫描 |
| `/wg on` | 启用补丁并保存配置 |
| `/wg off` | 关闭补丁，把规则涉及的数据页与缓存字段恢复为合并后的原值 |
| `/wg debug` | 把当前规则行、`WorldHelper` 概况以及 Lumina 能读到的 World 值写入 `/xllog` |

状态窗口会显示：

- 两个 ResourceHandle 加载函数的挂钩状态；
- 是否定位到 World 数据页，以及 23 条规则中已生效/跳过的项目；
- `WorldHelper` 缓存是否已同步；
- 每条服务器规则当前的大区字段值和状态。

配置文件位于：

```text
%APPDATA%\XIVLauncherCN\pluginConfigs\WorldGrouping.json
```

主要配置项只有 `Enabled`（默认 `true`）。

## 验证

当前版本在国服客户端上完成了以下验证：

- World 表第 1170 行（潮风亭）在读回时为 `DataCenter=102`、`LogicalDataCenter=102`；
- `WorldHelper.AllWorlds` 中对应条目 `+2` 与 `+3` 字节都为 `102`；
- 通过游戏原生 `AgentWorldTravel` 打开「跨界传送」时，窗口显示「陆行鸟」下拉、切换箭头和 8 个陆行鸟服务器；
- `/wg off` 后，World 表与 `WorldHelper` 都恢复为 `101`；再次 `/wg on` 后重新变为目标值；
- 插件重载、关闭/重新打开以及后台扫描兜底路径均已在游戏中执行。

核心 EXDF 解析、规则校验、改写和回滚逻辑有独立的无游戏测试工程：

```powershell
dotnet run -c Debug --project tests\CoreTests\CoreTests.csproj
```

测试会构造标准 EXDF 数据页，覆盖解析、字段校验、重复运行、回滚、非法表头、缓冲区扫描以及资源句柄定位等路径。

## 排错

- **原生窗口仍是平铺列表**：先关闭并重新打开「跨界传送」。如果刚启用插件，等状态窗口出现「已生效」后再打开；如果启用时游戏已经登录很久，给后台扫描留出数秒到二十秒，再重试。
- **提示钩子安装失败**：说明游戏版本改变了加载函数特征码。此时仍可能通过后台扫描和缓存同步生效；可执行 `/wg refresh`。若日志里提示某行「表结构已变更」，说明 World 表布局或服务器信息变了，需要更新 `Core/WorldRules.cs`。
- **关闭插件后界面没变**：数据已尽量写回 `101`，但游戏已经构建好的列表、`WorldHelper` 的其他派生态或已打开的窗口不一定自动刷新；关闭并重新打开窗口，或重启游戏。
- **不要同时运行其它 World 表补丁**：这些插件会争抢同一批内存字段，关闭其中一个时可能把另一个刚写入的值覆盖回去。

## 目录

```text
Core/
  MemoryUtil.cs              本进程安全内存读写与区域枚举
  WorldRules.cs              23 条服务器改写规则
  WorldExdf.cs               EXDF 页解析、规则校验、改写、回滚与资源句柄定位
  WorldPageScanner.cs        后台扫描已有 World 数据页
  WorldLoadHooks.cs          使用 Dalamud API 挂钩两个 ResourceHandle 加载函数
  RuntimeWorldCache.cs       同步 WorldHelper 中的两个大区字段
  WorldGroupingController.cs 启停、周期复检、缓存同步与状态
UI/
  MainWindow.cs              状态/设置窗口
Plugin.cs                    插件入口与命令
Configuration.cs             配置模型
Services.cs                  卫月服务注入
WorldGrouping.json           插件清单（InternalName = WorldGrouping）
tests/CoreTests/             不依赖游戏的 EXDF 核心测试
docs/native-grouping.png     游戏内原生界面验证截图
```

## 声明

原 ACT 插件 XivWorldGrouping 的作者为 Souma。本项目是面向 Dalamud API 15 的独立重写版本，未声明额外许可证；使用前请自行确认游戏服务条款和插件分发要求。
