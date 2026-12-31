using System.Diagnostics;
using System.Runtime.InteropServices;
using Hub.Core;

namespace Hub.App;

/// <summary>This PC's process parents (one Toolhelp snapshot per look) and processor use and power (performance counters).</summary>
internal static class PcInfo
{
    private const uint TH32CS_SNAPPROCESS = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID; public nint th32DefaultHeapID; public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(nint snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(nint snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint h);

    /// <summary>For each pid: its running parents, parent first (ProcessTree.Chain guards against reused pids).</summary>
    public static IReadOnlyDictionary<int, IReadOnlyList<int>> Ancestors(int[] pids)
    {
        var parentOf = new Dictionary<int, int>();
        var snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == -1 || snap == 0) return new Dictionary<int, IReadOnlyList<int>>();
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (var ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                parentOf[(int)e.th32ProcessID] = (int)e.th32ParentProcessID;
        }
        finally { CloseHandle(snap); }
        var started = new Dictionary<int, DateTimeOffset?>();
        DateTimeOffset? Started(int pid)
        {
            if (started.TryGetValue(pid, out var t)) return t;
            try { using var p = Process.GetProcessById(pid); t = new DateTimeOffset(p.StartTime); }
            catch (Exception) { t = null; }   // gone, or a system process this app can't read
            return started[pid] = t;
        }
        return pids.Distinct().ToDictionary(p => p, p => ProcessTree.Chain(p, parentOf, Started));
    }

    // ---- processor: Windows performance counters (no install): use as Task Manager shows it, package power (RAPL) ----

    [StructLayout(LayoutKind.Explicit)] private struct PDH_FMT_COUNTERVALUE { [FieldOffset(0)] public uint CStatus; [FieldOffset(8)] public double Value; }
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQueryW(string? source, nint user, out nint query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounterW(nint query, string path, nint user, out nint counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(nint query);
    [StructLayout(LayoutKind.Sequential)] private struct MEMORYSTATUSEX
    { public uint dwLength, dwMemoryLoad; public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual; }
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterValue(nint counter, uint format, out uint type, out PDH_FMT_COUNTERVALUE value);
    private const uint PDH_FMT_DOUBLE = 0x200, PDH_FMT_NOCAP100 = 0x8000;

    private static readonly object CpuGate = new();
    private static nint query, useCounter, powerCounter;
    private static bool opened;

    private static void Open()
    {
        opened = true;
        if (PdhOpenQueryW(null, 0, out query) != 0) { query = 0; return; }
        if (PdhAddEnglishCounterW(query, @"\Processor Information(_Total)\% Processor Utility", 0, out useCounter) != 0) useCounter = 0;
        if (PdhAddEnglishCounterW(query, @"\Energy Meter(RAPL_Package0_PKG)\Power", 0, out powerCounter) != 0) powerCounter = 0;   // milliwatts
        PdhCollectQueryData(query);
    }

    private static double? Value(nint counter, uint format)
    {
        if (counter == 0) return null;
        return PdhGetFormattedCounterValue(counter, format, out _, out var v) == 0 && v.CStatus <= 1 ? v.Value : null;
    }

    private static (double? Used, double? Total) Ram()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref m) || m.ullTotalPhys == 0) return (null, null);
        const double Gb = 1024.0 * 1024 * 1024;
        return (Math.Round((m.ullTotalPhys - m.ullAvailPhys) / Gb, 1), Math.Round(m.ullTotalPhys / Gb, 1));
    }

    // ---- graphics memory per program (desktop programs such as editors and games): Windows' GPU Process Memory counter ----

    [StructLayout(LayoutKind.Sequential)] private struct PDH_FMT_COUNTERVALUE_ITEM_W { public nint szName; public PDH_FMT_COUNTERVALUE FmtValue; }
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint bufferSize, out uint itemCount, nint buffer);
    private const uint PDH_MORE_DATA = 0x800007D2;

    private static readonly object GpuGate = new();
    private static nint gpuQuery, gpuCounter;
    private static bool gpuOpened;

    /// <summary>GB of graphics memory each program holds (Parse.GpuMemByPid: the most on any one card). Throws when Windows
    /// has no such counter, so the look shows compute programs only.</summary>
    public static IReadOnlyDictionary<int, double> GpuMem()
    {
        lock (GpuGate)
        {
            if (!gpuOpened)
            {
                gpuOpened = true;
                if (PdhOpenQueryW(null, 0, out gpuQuery) != 0) gpuQuery = 0;
                else if (PdhAddEnglishCounterW(gpuQuery, @"\GPU Process Memory(*)\Dedicated Usage", 0, out gpuCounter) != 0) gpuCounter = 0;
            }
            if (gpuQuery == 0 || gpuCounter == 0) throw new InvalidOperationException("Windows has no GPU Process Memory counter");
            if (PdhCollectQueryData(gpuQuery) != 0) throw new InvalidOperationException("GPU Process Memory: no reading");
            uint size = 0;
            var rc = PdhGetFormattedCounterArrayW(gpuCounter, PDH_FMT_DOUBLE, ref size, out _, 0);
            if (rc != PDH_MORE_DATA || size == 0) return new Dictionary<int, double>();
            var buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArrayW(gpuCounter, PDH_FMT_DOUBLE, ref size, out var count, buf) != 0)
                    throw new InvalidOperationException("GPU Process Memory: no values");
                var step = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_W>();
                var items = new List<(string, double)>((int)count);
                for (var i = 0; i < count; i++)
                {
                    var it = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM_W>(buf + i * step);
                    if (it.FmtValue.CStatus <= 1) items.Add((Marshal.PtrToStringUni(it.szName) ?? "", it.FmtValue.Value));
                }
                return Parse.GpuMemByPid(items);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }

    // ---- every program's processor time and memory: one call to Windows, also for programs this app may not open ----

    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int what, nint buffer, int size, out int needed);
    private const int SystemProcessInformation = 5, STATUS_INFO_LENGTH_MISMATCH = unchecked((int)0xC0000004);

    /// <summary>All programs running now; null when Windows doesn't answer. Offsets: SYSTEM_PROCESS_INFORMATION, 64-bit.</summary>
    private static IReadOnlyList<CpuProc>? Programs()
    {
        var size = 1 << 20;
        for (var tries = 0; tries < 5; tries++)
        {
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                var rc = NtQuerySystemInformation(SystemProcessInformation, buf, size, out var needed);
                if (rc == STATUS_INFO_LENGTH_MISMATCH) { size = Math.Max(size * 2, needed + (1 << 16)); continue; }
                if (rc != 0) return null;
                var res = new List<CpuProc>();
                for (var at = buf; ;)
                {
                    var pid = (int)Marshal.ReadIntPtr(at, 0x50);
                    var chars = (ushort)Marshal.ReadInt16(at, 0x38) / 2;
                    var name = Marshal.ReadIntPtr(at, 0x40);
                    if (pid != 0)   // 0 is Windows' idle time
                        res.Add(new CpuProc(pid, chars > 0 && name != 0 ? Marshal.PtrToStringUni(name, chars) : "System",
                            new DateTimeOffset(DateTime.FromFileTimeUtc(Math.Max(0, Marshal.ReadInt64(at, 0x20)))),
                            TimeSpan.FromTicks(Marshal.ReadInt64(at, 0x28) + Marshal.ReadInt64(at, 0x30)),
                            (int)Marshal.ReadIntPtr(at, 0x58), Marshal.ReadInt64(at, 0x08) / (1024.0 * 1024 * 1024)));
                    var next = Marshal.ReadInt32(at, 0);
                    if (next == 0) return res;
                    at += next;
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        return null;
    }

    /// <summary>Use % since the previous call, package watts and memory (RAM) in use / in all. No temperature: Windows lists no thermal sensor on this
    /// PC (the processor's own sensor needs a separate reader program).</summary>
    public static CpuNow? Cpu()
    {
        lock (CpuGate)
        {
            var first = !opened;   // the first look has no span to average over: use and power start at the next one
            if (!opened) Open();
            if (query == 0 || PdhCollectQueryData(query) != 0) return null;
            var use = first ? null : Value(useCounter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100);
            var mw = first ? null : Value(powerCounter, PDH_FMT_DOUBLE);
            var ram = Ram();
            return new CpuNow(use is double u ? Math.Round(Math.Clamp(u, 0, 100), 1) : null,
                mw is double w && w > 0 ? Math.Round(w / 1000, 1) : null, null, ram.Used, ram.Total) { Programs = Programs() };
        }
    }
}
