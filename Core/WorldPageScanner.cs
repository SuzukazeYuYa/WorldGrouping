namespace WorldGrouping;

/// <summary>
/// 在后台线程里寻找已经存在于本进程中的 World.exd 数据页。
/// 插件在游戏启动后才加载，而此时 World 表可能早已读完；扫描是「加载拦截」之外的第二条补丁路径。
/// 扫描只读私有可读内存，不写入；找到的页由主线程验证后再改写。
/// </summary>
internal sealed class WorldPageScanner : IDisposable
{
    private const int ChunkSize = 4 * 1024 * 1024;
    private const int HeaderOverlap = WorldExdfPage.HeaderSize;
    private const long MaxRegionSize = 128L * 1024 * 1024;
    private static ReadOnlySpan<byte> Magic => "EXDF"u8;

    private readonly object gate = new();
    private CancellationTokenSource? cancellation;
    private Thread? thread;
    private WorldExdfPage? foundPage;
    private volatile bool running;
    private volatile int progressPercent;
    private volatile string status = "尚未开始";
    private long scannedBytes;
    private long totalBytes;
    private long startedAt;

    internal bool IsRunning => running;
    internal int ProgressPercent => progressPercent;
    internal string Status
    {
        get
        {
            lock (gate)
                return status;
        }
    }

    /// <summary>开始一轮扫描；已有扫描进行中时直接返回。</summary>
    internal void Start()
    {
        lock (gate)
        {
            if (running)
                return;

            cancellation?.Dispose();
            cancellation = new CancellationTokenSource();
            var token = cancellation.Token;
            foundPage = null;
            scannedBytes = 0;
            totalBytes = 0;
            progressPercent = 0;
            startedAt = Environment.TickCount64;
            status = "正在定位 World 数据页…";
            running = true;
            thread = new Thread(() => ScanLoop(token))
            {
                IsBackground = true,
                Name = "WorldGrouping-WorldScanner",
                Priority = ThreadPriority.BelowNormal,
            };
            thread.Start();
        }
    }

    /// <summary>取走扫描到的页；取走后扫描线程已结束。</summary>
    internal WorldExdfPage? TakeFoundPage()
    {
        lock (gate)
        {
            var page = foundPage;
            foundPage = null;
            return page;
        }
    }

    /// <summary>停止当前扫描并清空结果。</summary>
    internal void Stop()
    {
        Thread? toJoin;
        lock (gate)
        {
            cancellation?.Cancel();
            toJoin = thread;
            thread = null;
            foundPage = null;
            running = false;
            status = "已停止";
        }

        if (toJoin != null && toJoin != Thread.CurrentThread)
            toJoin.Join(2000);
    }

    private void ScanLoop(CancellationToken token)
    {
        try
        {
            var regions = MemoryUtil.EnumerateReadablePrivateRegions(MaxRegionSize);
            totalBytes = regions.Sum(region => region.Size);

            for (var regionIndex = 0; regionIndex < regions.Count; regionIndex++)
            {
                if (token.IsCancellationRequested)
                    return;

                var (baseAddress, regionSize) = regions[regionIndex];
                for (long offset = 0; offset < regionSize; offset += ChunkSize)
                {
                    if (token.IsCancellationRequested)
                        return;

                    var readLength = (int)Math.Min(ChunkSize + HeaderOverlap, regionSize - offset);
                    if (readLength < WorldExdfPage.HeaderSize)
                        break;

                    var chunkAddress = baseAddress + (nint)offset;
                    var buffer = MemoryUtil.ReadBytes(chunkAddress, readLength);
                    if (buffer != null)
                    {
                        var page = FindPageInBuffer(chunkAddress, buffer);
                        if (page != null)
                        {
                            lock (gate)
                            {
                                if (!token.IsCancellationRequested)
                                    foundPage = page;
                                status = $"已找到 World 数据页（{Environment.TickCount64 - startedAt} ms）";
                                progressPercent = 100;
                                running = false;
                            }

                            return;
                        }
                    }

                    scannedBytes += readLength;
                    if (totalBytes > 0)
                        progressPercent = (int)Math.Clamp(scannedBytes * 100 / totalBytes, 0, 100);
                }
            }

            lock (gate)
            {
                if (!token.IsCancellationRequested)
                {
                    status = $"扫描完成，未找到 World 数据页（{Environment.TickCount64 - startedAt} ms）";
                    running = false;
                }
            }
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                if (!token.IsCancellationRequested)
                {
                    status = $"扫描异常：{ex.Message}";
                    running = false;
                }
            }
        }
    }

    /// <summary>在一个内存块中搜索并解析 EXDF 页。扫描器与测试共用。</summary>
    internal static WorldExdfPage? FindPageInBuffer(nint bufferAddress, byte[] buffer)
    {
        var span = buffer.AsSpan();
        var consumed = 0;
        while (consumed <= span.Length - Magic.Length)
        {
            var index = span[consumed..].IndexOf(Magic);
            if (index < 0)
                return null;

            consumed += index;
            if (consumed <= span.Length - WorldExdfPage.HeaderSize
                && WorldExdfPage.TryOpen(bufferAddress + consumed, out var page)
                && page != null)
            {
                return page;
            }

            consumed += 4;
        }

        return null;
    }

    public void Dispose()
    {
        Stop();
        lock (gate)
        {
            cancellation?.Dispose();
            cancellation = null;
        }
    }
}
