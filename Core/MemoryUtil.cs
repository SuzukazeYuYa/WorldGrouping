using System.Runtime.InteropServices;

namespace WorldGrouping;

/// <summary>
/// 本进程内存的只读/受保护写入工具。
/// 所有对外读写都经过 ReadProcessMemory / WriteProcessMemory，
/// 遇到已释放或不可访问的地址时返回 false，而不是触发访问违例。
/// </summary>
internal static class MemoryUtil
{
    private const uint MemCommit = 0x1000;
    private const uint MemPrivate = 0x20000;

    private const uint PageNoAccess = 0x01;
    private const uint PageReadOnly = 0x02;
    private const uint PageReadWrite = 0x04;
    private const uint PageWriteCopy = 0x08;
    private const uint PageExecuteRead = 0x20;
    private const uint PageExecuteReadWrite = 0x40;
    private const uint PageExecuteWriteCopy = 0x80;
    private const uint PageGuard = 0x100;

    private static readonly nint CurrentProcess = GetCurrentProcess();

    internal static bool TryRead(nint address, Span<byte> destination)
    {
        if (address == 0 || destination.Length == 0)
            return destination.Length == 0;

        unsafe
        {
            fixed (byte* buffer = destination)
            {
                if (!ReadProcessMemory(
                        CurrentProcess,
                        (void*)address,
                        buffer,
                        (nuint)destination.Length,
                        out var bytesRead))
                {
                    return false;
                }

                return bytesRead == (nuint)destination.Length;
            }
        }
    }

    internal static byte[]? ReadBytes(nint address, int length)
    {
        if (length <= 0)
            return [];

        var buffer = new byte[length];
        return TryRead(address, buffer) ? buffer : null;
    }

    internal static bool TryReadByte(nint address, out byte value)
    {
        value = 0;
        Span<byte> one = stackalloc byte[1];
        if (!TryRead(address, one))
            return false;

        value = one[0];
        return true;
    }

    internal static bool TryReadUInt32BigEndian(nint address, out uint value)
    {
        value = 0;
        Span<byte> four = stackalloc byte[4];
        if (!TryRead(address, four))
            return false;

        value = ReadUInt32BigEndian(four);
        return true;
    }

    internal static uint ReadUInt32BigEndian(ReadOnlySpan<byte> bytes)
    {
        return ((uint)bytes[0] << 24)
             | ((uint)bytes[1] << 16)
             | ((uint)bytes[2] << 8)
             | bytes[3];
    }

    internal static bool TryWrite(nint address, ReadOnlySpan<byte> source)
    {
        if (address == 0 || source.Length == 0)
            return false;

        unsafe
        {
            if (!VirtualProtect(
                    (void*)address,
                    (nuint)source.Length,
                    PageReadWrite,
                    out var oldProtection))
            {
                return false;
            }

            try
            {
                fixed (byte* buffer = source)
                {
                    if (!WriteProcessMemory(
                            CurrentProcess,
                            (void*)address,
                            buffer,
                            (nuint)source.Length,
                            out var bytesWritten))
                    {
                        return false;
                    }

                    return bytesWritten == (nuint)source.Length;
                }
            }
            finally
            {
                VirtualProtect((void*)address, (nuint)source.Length, oldProtection, out _);
            }
        }
    }

    /// <summary>
    /// 枚举本进程内已提交、可读、非保护页的私有内存区域，并按区域大小升序排列。
    /// World.exd 数据页通常位于较小的堆块中，先扫小区域能更快命中。
    /// </summary>
    internal static List<(nint Base, long Size)> EnumerateReadablePrivateRegions(long maxRegionSize)
    {
        var regions = new List<(nint Base, long Size)>(1024);
        long address = 0x10000;
        const long maxUserAddress = 0x7FFF_FFFF_FFFF;
        var infoSize = (nuint)Marshal.SizeOf<MemoryBasicInformation>();

        while (address < maxUserAddress)
        {
            unsafe
            {
                if (VirtualQuery((void*)address, out var info, infoSize) == 0)
                {
                    // 地址空洞继续向后探测，不能在这里结束整轮枚举。
                    address += 0x10000;
                    continue;
                }

                var regionBase = (long)info.BaseAddress;
                var regionSize = (long)info.RegionSize;
                if (regionSize <= 0)
                    break;

                var readable = (info.Protect & (PageNoAccess | PageGuard)) == 0
                               && (info.Protect & (PageReadOnly | PageReadWrite | PageWriteCopy
                                                   | PageExecuteRead | PageExecuteReadWrite
                                                   | PageExecuteWriteCopy)) != 0;

                if (info.State == MemCommit
                    && info.Type == MemPrivate
                    && readable
                    && regionSize >= 4096
                    && (maxRegionSize <= 0 || regionSize <= maxRegionSize))
                {
                    regions.Add((info.BaseAddress, regionSize));
                }

                var next = regionBase + regionSize;
                if (next <= address)
                    break;

                address = next;
            }
        }

        regions.Sort(static (left, right) => left.Size.CompareTo(right.Size));
        return regions;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool ReadProcessMemory(
        nint process,
        void* baseAddress,
        void* buffer,
        nuint size,
        out nuint bytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool WriteProcessMemory(
        nint process,
        void* baseAddress,
        void* buffer,
        nuint size,
        out nuint bytesWritten);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool VirtualProtect(
        void* address,
        nuint size,
        uint newProtection,
        out uint oldProtection);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe nuint VirtualQuery(
        void* address,
        out MemoryBasicInformation buffer,
        nuint length);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public uint PartitionId;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }
}
