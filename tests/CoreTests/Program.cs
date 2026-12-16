using System.Runtime.InteropServices;
using System.Text;

namespace WorldGrouping;

internal static class Program
{
    private static int failures;

    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        TestRoundTrip();
        TestRepeatedApply();
        TestOwnedRestore();
        TestRejectsChangedDisplayName();
        TestRejectsUnexpectedCurrentValue();
        TestRejectsInvalidHeader();
        TestFindsPageInBuffer();
        TestFindsPageThroughHandle();
        TestAlternateFingerprint();

        Console.WriteLine(failures == 0 ? "ALL TESTS PASSED" : $"{failures} TEST(S) FAILED");
        return failures == 0 ? 0 : 1;
    }

    private static void TestRoundTrip()
    {
        using var page = SyntheticWorldPage.Create();
        Check(WorldExdfPage.TryOpen(page.Address, out var parsed) && parsed != null, "parse synthetic page");
        if (parsed == null)
            return;

        var result = parsed.ApplyRules(WorldRules.All);
        Check(result.UpdatedRows == WorldRules.All.Count, $"initial patch updates {WorldRules.All.Count} rows (actual {result.UpdatedRows})");
        Check(result.AlreadyMatchedRows == 0, "initial patch has no already-matched rows");
        Check(result.SkippedRows == 0 && result.FailedRows == 0, "initial patch has no skipped/failed rows");

        var restored = parsed.RestoreRules(WorldRules.All);
        Check(restored == WorldRules.All.Count, $"restore updates {WorldRules.All.Count} rows (actual {restored})");
    }

    private static void TestRepeatedApply()
    {
        using var page = SyntheticWorldPage.Create();
        Check(WorldExdfPage.TryOpen(page.Address, out var parsed) && parsed != null, "parse page for repeat test");
        if (parsed == null)
            return;

        _ = parsed.ApplyRules(WorldRules.All);
        var second = parsed.ApplyRules(WorldRules.All);
        Check(second.UpdatedRows == 0, "second patch writes nothing");
        Check(second.AlreadyMatchedRows == WorldRules.All.Count, "second patch sees every row active");
    }

    private static void TestOwnedRestore()
    {
        using var page = SyntheticWorldPage.Create();
        Check(WorldExdfPage.TryOpen(page.Address, out var parsed) && parsed != null, "parse page for ownership test");
        if (parsed == null)
            return;

        var rule = WorldRules.All[0];
        _ = parsed.ApplyRules(WorldRules.All);
        var restored = parsed.RestoreRules(WorldRules.All, new HashSet<uint> { rule.RowId });
        Check(restored == 1, "owned restore only restores the owned row");

        var second = parsed.ApplyRules(WorldRules.All);
        Check(second.UpdatedRows == 1 && second.AlreadyMatchedRows == WorldRules.All.Count - 1,
            "owned restore leaves other rows untouched");
    }

    private static void TestRejectsChangedDisplayName()
    {
        using var page = SyntheticWorldPage.Create();
        var row = page.RowOffsets[1106];
        var fixedStart = row + 6;
        var displayOffset = page.ReadUInt32BigEndianAt(fixedStart + 4);
        var displayStart = fixedStart + 16 + (int)displayOffset;
        page.WriteBytes(displayStart, Encoding.UTF8.GetBytes("Changed\0"));

        Check(WorldExdfPage.TryOpen(page.Address, out var parsed) && parsed != null, "parse page with changed display name");
        if (parsed == null)
            return;

        var result = parsed.ApplyRules(WorldRules.All);
        Check(result.SkippedRows == 1, "changed display name causes one skipped row");
        Check(result.UpdatedRows == WorldRules.All.Count - 1, "changed display name row is not written");
        var status = result.RowStatuses.Single(x => x.Rule.RowId == 1106);
        Check(status.Note == "表结构已变更", "changed display name maps to table-changed note");
    }

    private static void TestRejectsUnexpectedCurrentValue()
    {
        using var page = SyntheticWorldPage.Create();
        var row = page.RowOffsets[1170];
        page.WriteBytes(row + 6 + 8, [99]);

        Check(WorldExdfPage.TryOpen(page.Address, out var parsed) && parsed != null, "parse page with unexpected DC");
        if (parsed == null)
            return;

        var result = parsed.ApplyRules(WorldRules.All);
        Check(result.SkippedRows == 1, "unexpected DC causes one skipped row");
        var status = result.RowStatuses.Single(x => x.Rule.RowId == 1170);
        Check(status.Note == "原值不匹配", "unexpected DC maps to original-value-mismatch note");
    }

    private static void TestRejectsInvalidHeader()
    {
        var memory = Marshal.AllocHGlobal(0x1000);
        try
        {
            var data = new byte[0x1000];
            data[0] = (byte)'E';
            data[1] = (byte)'X';
            data[2] = (byte)'D';
            data[3] = (byte)'G';
            Marshal.Copy(data, 0, memory, data.Length);
            Check(!WorldExdfPage.TryOpen(memory, out _), "invalid magic is rejected");
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
        }
    }

    private static void TestFindsPageInBuffer()
    {
        using var page = SyntheticWorldPage.Create();
        var bytes = page.ToArray();
        var memory = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, memory, bytes.Length);
            var found = WorldPageScanner.FindPageInBuffer(memory, bytes);
            Check(found != null && found.Address == memory, "page scanner finds page in a raw buffer");
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
        }
    }

    private static void TestFindsPageThroughHandle()
    {
        using var page = SyntheticWorldPage.Create();
        var handle = Marshal.AllocHGlobal(0x200);
        try
        {
            var data = new byte[0x200];
            BitConverter.GetBytes((long)page.Address).CopyTo(data, 0);
            Marshal.Copy(data, 0, handle, data.Length);
            var found = WorldPageLocator.TryOpenFromHandle(handle, out var located);
            Check(found && located != null && located.Address == page.Address, "page locator follows first-level handle pointer");
        }
        finally
        {
            Marshal.FreeHGlobal(handle);
        }
    }

    private static void TestAlternateFingerprint()
    {
        using var page = SyntheticWorldPage.Create(includeRule168: false, includeChocoboFingerprint: true);
        Check(WorldExdfPage.TryOpen(page.Address, out var parsed) && parsed != null, "alternate world fingerprint is accepted");
        if (parsed == null)
            return;

        var result = parsed.ApplyRules(WorldRules.All);
        Check(result.SkippedRows == 1, "alternate page missing row 168 skips one row");
        Check(result.UpdatedRows == WorldRules.All.Count - 1, "alternate page patches remaining rows");
    }

    private static void Check(bool condition, string description)
    {
        if (condition)
        {
            Console.WriteLine($"PASS  {description}");
            return;
        }

        failures++;
        Console.WriteLine($"FAIL  {description}");
    }

    private sealed class SyntheticWorldPage : IDisposable
    {
        private SyntheticWorldPage(nint address, byte[] bytes, Dictionary<uint, int> rowOffsets)
        {
            Address = address;
            Bytes = bytes;
            RowOffsets = rowOffsets;
        }

        internal nint Address { get; }
        internal byte[] Bytes { get; }
        internal Dictionary<uint, int> RowOffsets { get; }

        internal static SyntheticWorldPage Create(
            bool includeRule168 = true,
            bool includeChocoboFingerprint = false)
        {
            const int headerSize = 0x20;
            const int rowHeaderSize = 6;
            const int fixedSize = 16;

            var rows = new List<(uint RowId, string InternalName, string DisplayName, byte Unknown11)>
            {
                (0, "crossworld", "Crossworld", 0),
            };

            if (includeRule168)
            {
                foreach (var rule in WorldRules.All)
                    rows.Add((rule.RowId, rule.InternalName, rule.DisplayName, rule.ExpectedUnknown11));
            }
            else
            {
                foreach (var rule in WorldRules.All.Where(rule => rule.RowId != 168))
                    rows.Add((rule.RowId, rule.InternalName, rule.DisplayName, rule.ExpectedUnknown11));
            }

            if (includeChocoboFingerprint)
            {
                rows.Add((1042, "LaNuoXiYa", "拉诺西亚", 2));
                rows.Add((1044, "HuanYingQuanDao", "幻影群岛", 2));
            }

            rows.Sort((left, right) => left.RowId.CompareTo(right.RowId));
            var indexSize = rows.Count * 8;
            var dataStart = headerSize + indexSize;
            var body = new List<byte>(64 * 1024);
            var offsets = new Dictionary<uint, int>();
            foreach (var row in rows)
            {
                offsets[row.RowId] = dataStart + body.Count;
                body.AddRange(new byte[rowHeaderSize]);

                var fixedFields = new byte[fixedSize];
                var internalBytes = Encoding.UTF8.GetBytes(row.InternalName + "\0");
                var displayBytes = Encoding.UTF8.GetBytes(row.DisplayName + "\0");
                WriteUInt32BigEndian(fixedFields, 0, 0);
                WriteUInt32BigEndian(fixedFields, 4, (uint)internalBytes.Length);
                fixedFields[8] = 101;
                fixedFields[9] = 101;
                fixedFields[10] = 101;
                fixedFields[11] = row.Unknown11;
                fixedFields[12] = 2;
                fixedFields[13] = 0;

                body.AddRange(fixedFields);
                body.AddRange(internalBytes);
                body.AddRange(displayBytes);
                while (body.Count % 4 != 0)
                    body.Add(0);
            }

            var totalSize = dataStart + body.Count;
            var bytes = new byte[totalSize];
            bytes[0] = (byte)'E';
            bytes[1] = (byte)'X';
            bytes[2] = (byte)'D';
            bytes[3] = (byte)'F';
            bytes[4] = 0;
            bytes[5] = 2;
            WriteUInt32BigEndian(bytes, 8, (uint)indexSize);
            WriteUInt32BigEndian(bytes, 12, (uint)body.Count);

            for (var i = 0; i < rows.Count; i++)
            {
                var entry = headerSize + i * 8;
                WriteUInt32BigEndian(bytes, entry, rows[i].RowId);
                WriteUInt32BigEndian(bytes, entry + 4, (uint)offsets[rows[i].RowId]);
            }

            body.CopyTo(bytes, dataStart);
            var address = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, address, bytes.Length);
            return new SyntheticWorldPage(address, bytes, offsets);
        }

        internal uint ReadUInt32BigEndianAt(int offset)
        {
            return ((uint)Bytes[offset] << 24)
                   | ((uint)Bytes[offset + 1] << 16)
                   | ((uint)Bytes[offset + 2] << 8)
                   | Bytes[offset + 3];
        }

        internal void WriteBytes(int offset, byte[] data)
        {
            data.CopyTo(Bytes, offset);
            Marshal.Copy(Bytes, 0, Address, Bytes.Length);
        }

        internal byte[] ToArray() => (byte[])Bytes.Clone();

        public void Dispose()
        {
            Marshal.FreeHGlobal(Address);
        }

        private static void WriteUInt32BigEndian(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)(value >> 24);
            buffer[offset + 1] = (byte)(value >> 16);
            buffer[offset + 2] = (byte)(value >> 8);
            buffer[offset + 3] = (byte)value;
        }
    }
}
