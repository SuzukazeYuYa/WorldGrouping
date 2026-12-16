using System.Text;

namespace WorldGrouping;

/// <summary>逐行记录一次改写/检测的结果。</summary>
internal sealed record WorldRowStatus(
    WorldPatchRule Rule,
    byte DataCenter,
    byte LogicalDataCenter,
    string Note)
{
    internal bool IsPatched =>
        DataCenter == Rule.TargetDataCenter
        && LogicalDataCenter == Rule.TargetLogicalDataCenter;
}

internal sealed class WorldPatchResult
{
    internal bool PageFound { get; init; }
    internal nint PageAddress { get; init; }
    internal int UpdatedRows { get; set; }
    internal int AlreadyMatchedRows { get; set; }
    internal int SkippedRows { get; set; }
    internal int FailedRows { get; set; }
    internal IReadOnlyList<WorldRowStatus> RowStatuses { get; set; } = [];
    internal string Summary { get; set; } = "";
}

/// <summary>
/// 内存中的一个 World.exd 数据页。
/// 解析、字段校验和写入均基于原始 EXD 字节布局：
/// 0x20 字节页头 → 8 字节索引项（rowId / 行偏移，均为大端）→ 行头(6) → 定长列区 → 字符串池。
/// </summary>
internal sealed class WorldExdfPage
{
    internal const int HeaderSize = 0x20;
    private const int RowHeaderSize = 6;
    private const int InternalNameOffset = 0;
    private const int DisplayNameOffset = 4;
    private const int DataCenterOffset = 8;
    private const int LogicalDataCenterOffset = 9;
    private const int UserTypeOffset = 10;
    private const int Unknown11Offset = 11;
    private const int RegionOffset = 12;
    private const int PackedBool13Offset = 13;

    private const int MinIndexSize = 8;
    private const int MaxIndexSize = 2_000_000;
    private const int MinDataSize = 64;
    private const int MaxDataSize = 32_000_000;
    private const int MaxPageSize = 32_000_000;
    private const int MinimumFixedDataSize = 14;
    private const int MaximumFixedDataSize = 32;

    private WorldExdfPage(
        nint address,
        int indexSize,
        int dataSize,
        int totalSize,
        int fixedDataSize,
        Dictionary<uint, int> rowOffsets)
    {
        Address = address;
        IndexSize = indexSize;
        DataSize = dataSize;
        TotalSize = totalSize;
        FixedDataSize = fixedDataSize;
        RowOffsets = rowOffsets;
    }

    internal nint Address { get; }
    internal int IndexSize { get; }
    internal int DataSize { get; }
    internal int TotalSize { get; }
    internal int FixedDataSize { get; }
    internal IReadOnlyDictionary<uint, int> RowOffsets { get; }

    /// <summary>解析并校验一个候选地址；不是 World.exd 页时返回 false。</summary>
    internal static bool TryOpen(nint address, out WorldExdfPage? page)
    {
        page = null;
        if (address < 0x10000)
            return false;

        Span<byte> header = stackalloc byte[HeaderSize];
        if (!MemoryUtil.TryRead(address, header))
            return false;

        if (header[0] != (byte)'E'
            || header[1] != (byte)'X'
            || header[2] != (byte)'D'
            || header[3] != (byte)'F')
        {
            return false;
        }

        var version = (header[4] << 8) | header[5];
        if (version is < 1 or > 8)
            return false;

        var indexSize = MemoryUtil.ReadUInt32BigEndian(header.Slice(8, 4));
        var dataSize = MemoryUtil.ReadUInt32BigEndian(header.Slice(12, 4));
        if (indexSize < MinIndexSize || indexSize > MaxIndexSize || indexSize % 8 != 0)
            return false;
        if (dataSize < MinDataSize || dataSize > MaxDataSize)
            return false;

        var totalSizeLong = (long)HeaderSize + indexSize + dataSize;
        if (totalSizeLong > MaxPageSize || totalSizeLong > int.MaxValue)
            return false;

        var totalSize = (int)totalSizeLong;
        var index = MemoryUtil.ReadBytes(address + HeaderSize, (int)indexSize);
        if (index == null)
            return false;

        var count = (int)(indexSize / 8);
        var rows = new Dictionary<uint, int>(count);
        var minimumRowOffset = HeaderSize + (int)indexSize;
        for (var i = 0; i < count; i++)
        {
            var entry = i * 8;
            var rowId = MemoryUtil.ReadUInt32BigEndian(index.AsSpan(entry, 4));
            var rowOffset = MemoryUtil.ReadUInt32BigEndian(index.AsSpan(entry + 4, 4));
            if (rowOffset < minimumRowOffset)
                continue;
            if ((long)rowOffset + RowHeaderSize + MinimumFixedDataSize > totalSize)
                continue;

            rows[rowId] = (int)rowOffset;
        }

        var fixedDataSize = DetectFixedDataSize(address, totalSize, rows);
        if (fixedDataSize < 0)
            return false;

        // 索引表里至少要有能命中规则表的行，否则不是当前的 World 数据页。
        if (!WorldRules.All.Any(rule => rows.ContainsKey(rule.RowId)))
            return false;

        page = new WorldExdfPage(address, (int)indexSize, (int)dataSize, totalSize, fixedDataSize, rows);
        return true;
    }

    /// <summary>
    /// 根据规则改写目标行。只改写「原值为 101、目标为 102/103/104」的行，
    /// 并在写入前校验服务器名、用户类型、区域与打包布尔列，避免误改其它表。
    /// </summary>
    internal WorldPatchResult ApplyRules(IReadOnlyList<WorldPatchRule> rules)
    {
        var statuses = new List<WorldRowStatus>(rules.Count);
        var result = new WorldPatchResult
        {
            PageFound = true,
            PageAddress = Address,
            RowStatuses = statuses,
        };

        foreach (var rule in rules)
        {
            if (!RowOffsets.TryGetValue(rule.RowId, out var rowOffset))
            {
                statuses.Add(new WorldRowStatus(rule, 0, 0, "未找到 RowId"));
                result.SkippedRows++;
                continue;
            }

            var fixedStart = rowOffset + RowHeaderSize;
            if (fixedStart + FixedDataSize > TotalSize)
            {
                statuses.Add(new WorldRowStatus(rule, 0, 0, "行边界越界"));
                result.SkippedRows++;
                continue;
            }

            var absoluteFixedStart = Address + fixedStart;
            if (!MemoryUtil.TryReadByte(absoluteFixedStart + DataCenterOffset, out var currentDc)
                || !MemoryUtil.TryReadByte(absoluteFixedStart + LogicalDataCenterOffset, out var currentLdc))
            {
                statuses.Add(new WorldRowStatus(rule, 0, 0, "读取失败"));
                result.FailedRows++;
                continue;
            }

            if (!VerifyStaticColumns(rule, fixedStart))
            {
                statuses.Add(new WorldRowStatus(rule, currentDc, currentLdc, "表结构已变更"));
                result.SkippedRows++;
                continue;
            }

            if (currentDc == rule.TargetDataCenter && currentLdc == rule.TargetLogicalDataCenter)
            {
                statuses.Add(new WorldRowStatus(rule, currentDc, currentLdc, "已生效"));
                result.AlreadyMatchedRows++;
                continue;
            }

            if (currentDc != rule.ExpectedDataCenter || currentLdc != rule.ExpectedLogicalDataCenter)
            {
                statuses.Add(new WorldRowStatus(rule, currentDc, currentLdc, "原值不匹配"));
                result.SkippedRows++;
                continue;
            }

            ReadOnlySpan<byte> target = [rule.TargetDataCenter, rule.TargetLogicalDataCenter];
            if (!MemoryUtil.TryWrite(absoluteFixedStart + DataCenterOffset, target))
            {
                statuses.Add(new WorldRowStatus(rule, currentDc, currentLdc, "写入失败"));
                result.FailedRows++;
                continue;
            }

            statuses.Add(new WorldRowStatus(rule, rule.TargetDataCenter, rule.TargetLogicalDataCenter, "已修补"));
            result.UpdatedRows++;
        }

        result.Summary = BuildSummary(result);
        return result;
    }

    /// <summary>把当前值仍为目标值的规则行恢复为合并后的原值。返回恢复的行数。</summary>
    internal int RestoreRules(IReadOnlyList<WorldPatchRule> rules, IReadOnlySet<uint>? onlyRows = null)
    {
        var restored = 0;
        foreach (var rule in rules)
        {
            if (onlyRows != null && !onlyRows.Contains(rule.RowId))
                continue;

            if (!RowOffsets.TryGetValue(rule.RowId, out var rowOffset))
                continue;

            var fixedStart = rowOffset + RowHeaderSize;
            if (fixedStart + FixedDataSize > TotalSize)
                continue;

            var absoluteFixedStart = Address + fixedStart;
            if (!MemoryUtil.TryReadByte(absoluteFixedStart + DataCenterOffset, out var currentDc)
                || !MemoryUtil.TryReadByte(absoluteFixedStart + LogicalDataCenterOffset, out var currentLdc))
            {
                continue;
            }

            if (currentDc != rule.TargetDataCenter || currentLdc != rule.TargetLogicalDataCenter)
                continue;

            if (!VerifyStaticColumns(rule, fixedStart))
                continue;

            ReadOnlySpan<byte> expected = [rule.ExpectedDataCenter, rule.ExpectedLogicalDataCenter];
            if (MemoryUtil.TryWrite(absoluteFixedStart + DataCenterOffset, expected))
                restored++;
        }

        return restored;
    }

    internal bool IsAlive()
    {
        return TryOpen(Address, out var current)
               && current != null
               && current.FixedDataSize == FixedDataSize;
    }

    private static string BuildSummary(WorldPatchResult result)
    {
        var parts = new List<string>(4);
        if (result.UpdatedRows > 0)
            parts.Add($"已修补 {result.UpdatedRows} 项");
        if (result.AlreadyMatchedRows > 0)
            parts.Add($"已生效 {result.AlreadyMatchedRows} 项");
        if (result.SkippedRows > 0)
            parts.Add($"跳过 {result.SkippedRows} 项");
        if (result.FailedRows > 0)
            parts.Add($"失败 {result.FailedRows} 项");
        return parts.Count > 0 ? string.Join(" · ", parts) : "没有需要处理的行";
    }

    private bool VerifyStaticColumns(WorldPatchRule rule, int fixedStart)
    {
        if (fixedStart < 0 || fixedStart + FixedDataSize > TotalSize)
            return false;

        if (!StringEquals(fixedStart, InternalNameOffset, rule.InternalName)
            || !StringEquals(fixedStart, DisplayNameOffset, rule.DisplayName))
        {
            return false;
        }

        var address = Address + fixedStart;
        if (!MemoryUtil.TryReadByte(address + UserTypeOffset, out var userType)
            || !MemoryUtil.TryReadByte(address + Unknown11Offset, out var unknown11)
            || !MemoryUtil.TryReadByte(address + RegionOffset, out var region)
            || !MemoryUtil.TryReadByte(address + PackedBool13Offset, out var packedBool))
        {
            return false;
        }

        return userType == rule.ExpectedUserType
               && unknown11 == rule.ExpectedUnknown11
               && region == rule.ExpectedRegion
               && (packedBool & 0x03) == (rule.ExpectedPackedBool13 & 0x03);
    }

    private bool StringEquals(int fixedStart, int fieldOffset, string expected)
    {
        var fieldAddress = Address + fixedStart + fieldOffset;
        if (!MemoryUtil.TryReadUInt32BigEndian(fieldAddress, out var relativeOffset))
            return false;

        var stringStart = (long)fixedStart + FixedDataSize + relativeOffset;
        if (stringStart < 0 || stringStart >= TotalSize)
            return false;

        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        if (stringStart + expectedBytes.Length >= TotalSize)
            return false;

        var buffer = new byte[expectedBytes.Length + 1];
        if (!MemoryUtil.TryRead(Address + (nint)stringStart, buffer))
            return false;

        if (buffer[expectedBytes.Length] != 0)
            return false;

        return buffer.AsSpan(0, expectedBytes.Length).SequenceEqual(expectedBytes);
    }

    private static int DetectFixedDataSize(nint address, int totalSize, IReadOnlyDictionary<uint, int> rows)
    {
        var row0 = 0;
        var row168 = 0;
        var row1042 = 0;
        var row1044 = 0;
        var hasFirstFingerprint = rows.TryGetValue(0, out row0)
                                  && rows.TryGetValue(168, out row168);
        var hasSecondFingerprint = rows.TryGetValue(1042, out row1042)
                                   && rows.TryGetValue(1044, out row1044);

        for (var candidate = MinimumFixedDataSize; candidate <= MaximumFixedDataSize; candidate += 2)
        {
            if (hasFirstFingerprint
                && StringEqualsAt(address, totalSize, row0, candidate, InternalNameOffset, "crossworld")
                && StringEqualsAt(address, totalSize, row168, candidate, InternalNameOffset, "Namazu"))
            {
                return candidate;
            }

            if (hasSecondFingerprint
                && StringEqualsAt(address, totalSize, row1042, candidate, InternalNameOffset, "LaNuoXiYa")
                && StringEqualsAt(address, totalSize, row1044, candidate, InternalNameOffset, "HuanYingQuanDao"))
            {
                return candidate;
            }
        }

        return -1;
    }

    private static bool StringEqualsAt(
        nint address,
        int totalSize,
        int rowOffset,
        int fixedDataSize,
        int fieldOffset,
        string expected)
    {
        var fixedStart = rowOffset + RowHeaderSize;
        if (fixedStart < 0 || fixedStart + fixedDataSize > totalSize)
            return false;

        if (!MemoryUtil.TryReadUInt32BigEndian(address + fixedStart + fieldOffset, out var relativeOffset))
            return false;

        var stringStart = (long)fixedStart + fixedDataSize + relativeOffset;
        if (stringStart < 0 || stringStart >= totalSize)
            return false;

        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        if (stringStart + expectedBytes.Length >= totalSize)
            return false;

        var buffer = new byte[expectedBytes.Length + 1];
        if (!MemoryUtil.TryRead(address + (nint)stringStart, buffer))
            return false;

        return buffer[expectedBytes.Length] == 0
               && buffer.AsSpan(0, expectedBytes.Length).SequenceEqual(expectedBytes);
    }
}

/// <summary>从 ExdModule 返回的资源句柄结构里定位 World.exd 数据页。</summary>
internal static class WorldPageLocator
{
    internal static bool TryOpenFromHandle(nint handle, out WorldExdfPage? page)
    {
        page = null;
        if (handle == 0)
            return false;

        if (WorldExdfPage.TryOpen(handle, out page) && page != null)
            return true;

        var handleBytes = MemoryUtil.ReadBytes(handle, 0x200);
        if (handleBytes == null)
            return false;

        var firstLevel = new List<nint>(64);
        for (var offset = 0; offset <= handleBytes.Length - 8; offset += 8)
        {
            var value = BitConverter.ToInt64(handleBytes, offset);
            if (!LooksLikePointer(value))
                continue;

            var pointer = (nint)value;
            if (WorldExdfPage.TryOpen(pointer, out page) && page != null)
                return true;

            firstLevel.Add(pointer);
        }

        // 有些加载路径把数据页指针包在第二层对象里。
        var inner = new byte[0x100];
        foreach (var pointer in firstLevel)
        {
            if (!MemoryUtil.TryRead(pointer, inner))
                continue;

            for (var offset = 0; offset <= inner.Length - 8; offset += 8)
            {
                var deeper = BitConverter.ToInt64(inner, offset);
                if (!LooksLikePointer(deeper))
                    continue;
                if (WorldExdfPage.TryOpen((nint)deeper, out page) && page != null)
                    return true;
            }
        }

        page = null;
        return false;
    }

    private static bool LooksLikePointer(long value)
    {
        return value >= 0x10000
               && value <= 0x7FFF_FFFF_FFFF
               && (value & 7) == 0;
    }
}
