using System.Runtime.InteropServices;
using Dalamud.Hooking;

namespace WorldGrouping;

/// <summary>
/// 通过 Dalamud 官方 IGameInteropProvider，在 ResourceHandle 的两个加载函数入口挂钩。
/// 特征码所在调用点的主目标实际是 GetExplicitAsync，附近第二个调用点的目标是 GetSync；
/// 两个函数都需要拦截，才能覆盖游戏加载 World.exd 的同步与预加载路径。
/// 与 ACT 版在调用点写机器码跳板不同：这里让 Dalamud/Reloaded 管理可执行跳板，
/// 原函数仍由挂钩库的 Original 委托调用；检测到 exd/world_*.exd 并拿到返回值后，
/// 在游戏继续构建服务器列表之前完成同步改写。
/// </summary>
internal sealed class WorldLoadHooks : IDisposable
{
    // 与原插件相同的调用点特征，只用于识别两个加载函数入口。
    private const string LoadCallSignature =
        "4C 8D 44 24 70 48 89 7C 24 20 48 8D 54 24 68 48 8B C8 E8 ?? ?? ?? ?? 48 89 43 20";

    private const int CallOffsetInSignature = 18;
    private const int AsyncSearchOffset = 0x30;
    private const int AsyncSearchLength = 0x80;

    // 以下签名与当前客户端 / FFXIVClientStructs 的 ResourceHandle 加载函数一致：
    //   GetSync(CStringPointer path, nint unknown, nint debugPtr, uint debugInt)
    //   GetExplicitAsync(ResourceCategory* category, uint* type, CStringPointer path,
    //                    nint unknown, nint debugPtr, uint debugInt)
    // 路径均按指针宽度传入；GetSync 的路径在第 1 个参数，GetExplicitAsync 在第 3 个参数。
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint ResourceGetSyncDelegate(nint path, nint unknown, nint debugPtr, uint debugInt);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint ResourceGetExplicitAsyncDelegate(
        nint category,
        nint type,
        nint path,
        nint unknown,
        nint debugPtr,
        uint debugInt);

    private readonly object gate = new();
    private readonly Action<nint, bool> onWorldResourceLoaded;
    private Hook<ResourceGetSyncDelegate>? syncHook;
    private Hook<ResourceGetExplicitAsyncDelegate>? asyncHook;
    private bool attempted;
    private bool disposed;
    private string summary = "尚未安装";

    internal WorldLoadHooks(Action<nint, bool> onWorldResourceLoaded)
    {
        this.onWorldResourceLoaded = onWorldResourceLoaded;
    }

    internal string Summary
    {
        get
        {
            lock (gate)
                return summary;
        }
    }

    internal bool Installed
    {
        get
        {
            lock (gate)
                return syncHook != null || asyncHook != null;
        }
    }

    /// <summary>安装同步/异步资源加载入口钩子。安装失败不会抛出，状态可从 Summary 读取。</summary>
    internal bool TryInstall()
    {
        lock (gate)
        {
            if (disposed || syncHook != null || asyncHook != null)
                return syncHook != null || asyncHook != null;
            if (attempted)
                return false;

            attempted = true;
            try
            {
                if (!Services.SigScanner.TryScanText(LoadCallSignature, out var signatureStart))
                {
                    summary = "特征码未命中（游戏版本可能已变化）";
                    Services.Log.Warning("{Message}", summary);
                    return false;
                }

                var primaryCallSite = signatureStart + CallOffsetInSignature;
                if (!TryReadTarget(primaryCallSite, out var asyncTarget))
                {
                    summary = "读取 GetExplicitAsync 函数地址失败";
                    Services.Log.Warning("{Message}", summary);
                    return false;
                }

                var syncTarget = nint.Zero;
                var secondaryCallSite = FindAsyncCallSite(signatureStart);
                if (secondaryCallSite != nint.Zero
                    && TryReadTarget(secondaryCallSite, out var candidate)
                    && candidate != asyncTarget)
                {
                    syncTarget = candidate;
                }

                var errors = new List<string>();
                try
                {
                    asyncHook = Services.GameInterop
                        .HookFromAddress<ResourceGetExplicitAsyncDelegate>(asyncTarget, AsyncDetour);
                    asyncHook.Enable();
                }
                catch (Exception ex)
                {
                    asyncHook = null;
                    errors.Add($"GetExplicitAsync: {ex.Message}");
                    Services.Log.Warning(ex, "GetExplicitAsync 钩子安装失败");
                }

                if (syncTarget != nint.Zero)
                {
                    try
                    {
                        syncHook = Services.GameInterop.HookFromAddress<ResourceGetSyncDelegate>(syncTarget, SyncDetour);
                        syncHook.Enable();
                    }
                    catch (Exception ex)
                    {
                        syncHook = null;
                        errors.Add($"GetSync: {ex.Message}");
                        Services.Log.Warning(ex, "GetSync 钩子安装失败");
                    }
                }

                if (syncHook == null && asyncHook == null)
                {
                    summary = $"安装失败：{string.Join("；", errors)}";
                    return false;
                }

                summary = (syncHook, asyncHook) switch
                {
                    (not null, not null) => "GetSync + GetExplicitAsync 已挂钩",
                    (not null, null) => "GetSync 已挂钩（GetExplicitAsync 安装失败）",
                    (null, not null) => "GetExplicitAsync 已挂钩（GetSync 安装失败）",
                    _ => "尚未安装",
                };
                Services.Log.Information("{Message}", summary);
                return true;
            }
            catch (Exception ex)
            {
                summary = $"安装失败：{ex.Message}";
                DisposeHooksLocked();
                Services.Log.Error(ex, "World 加载钩子安装失败");
                return false;
            }
        }
    }

    internal void Uninstall()
    {
        lock (gate)
        {
            if (disposed)
                return;

            DisposeHooksLocked();
            summary = "已停止";
        }
    }

    private void DisposeHooksLocked()
    {
        if (syncHook != null)
        {
            try
            {
                syncHook.Disable();
            }
            catch
            {
                // 卸载过程中尽量摘除；Dispose 仍会释放挂钩资源。
            }

            syncHook.Dispose();
            syncHook = null;
        }

        if (asyncHook != null)
        {
            try
            {
                asyncHook.Disable();
            }
            catch
            {
            }

            asyncHook.Dispose();
            asyncHook = null;
        }
    }

    private nint SyncDetour(nint path, nint unknown, nint debugPtr, uint debugInt)
    {
        var isWorld = IsWorldExdPath(path);
        var hook = syncHook;
        if (hook == null)
            return nint.Zero;

        var handle = hook.Original(path, unknown, debugPtr, debugInt);
        if (isWorld && handle != nint.Zero)
            NotifyLoaded(handle, true);
        return handle;
    }

    private nint AsyncDetour(nint category, nint type, nint path, nint unknown, nint debugPtr, uint debugInt)
    {
        var isWorld = IsWorldExdPath(path);
        var hook = asyncHook;
        if (hook == null)
            return nint.Zero;

        var handle = hook.Original(category, type, path, unknown, debugPtr, debugInt);
        if (isWorld && handle != nint.Zero)
            NotifyLoaded(handle, false);
        return handle;
    }

    private void NotifyLoaded(nint handle, bool synchronous)
    {
        try
        {
            onWorldResourceLoaded(handle, synchronous);
        }
        catch (Exception ex)
        {
            // 不能把异常抛回游戏的资源加载调用栈。
            Services.Log.Error(ex, "处理 World 资源加载回调时发生异常");
        }
    }

    private static bool TryReadTarget(nint callSite, out nint target)
    {
        target = nint.Zero;
        Span<byte> relative = stackalloc byte[4];
        if (!MemoryUtil.TryRead(callSite + 1, relative))
            return false;

        target = callSite + 5 + BitConverter.ToInt32(relative);
        return target != nint.Zero;
    }

    private static nint FindAsyncCallSite(nint signatureStart)
    {
        var window = MemoryUtil.ReadBytes(signatureStart + AsyncSearchOffset, AsyncSearchLength);
        if (window == null)
            return nint.Zero;

        for (var i = 0; i <= window.Length - 9; i++)
        {
            if (window[i] == 0xE8
                && window[i + 5] == 0x48
                && window[i + 6] == 0x89
                && window[i + 7] == 0x43
                && window[i + 8] == 0x20)
            {
                return signatureStart + AsyncSearchOffset + i;
            }
        }

        return nint.Zero;
    }

    /// <summary>只接受 exd/world_*.exd，避免误改 exd/world.exh 表头加载。</summary>
    internal static bool IsWorldExdPath(nint path)
    {
        if (path == nint.Zero)
            return false;

        Span<byte> buffer = stackalloc byte[10];
        if (!MemoryUtil.TryRead(path, buffer))
            return false;

        ReadOnlySpan<byte> prefix = "exd/world_"u8;
        for (var i = 0; i < prefix.Length; i++)
        {
            var actual = i == prefix.Length - 1
                ? buffer[i]
                : (byte)(buffer[i] | 0x20);
            if (actual != prefix[i])
                return false;
        }

        return true;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            DisposeHooksLocked();
            summary = "已释放";
        }
    }
}
