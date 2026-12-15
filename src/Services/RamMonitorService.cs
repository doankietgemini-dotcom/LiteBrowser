using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LiteBrowser.Services;

public static class RamMonitorService
{
    private const uint TH32CS_SNAPPROCESS = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>
    /// Computes total Working Set in MB for LiteBrowser + all child/descendant msedgewebview2 processes.
    /// Uses fast Win32 Toolhelp32 snapshot (< 0.5 ms, zero WMI overhead).
    /// </summary>
    public static (long TotalMb, long ShellMb, int ChildProcessCount) GetMemoryUsage()
    {
        int rootPid = Environment.ProcessId;
        long shellBytes = 0;
        long childrenBytes = 0;
        int childCount = 0;

        try
        {
            using var self = Process.GetCurrentProcess();
            shellBytes = self.WorkingSet64;
        }
        catch { }

        var childrenMap = new Dictionary<uint, List<uint>>();
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap != IntPtr.Zero && snap != new IntPtr(-1))
        {
            try
            {
                var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
                if (Process32FirstW(snap, ref entry))
                {
                    do
                    {
                        if (!childrenMap.TryGetValue(entry.th32ParentProcessID, out var list))
                        {
                            list = new List<uint>(4);
                            childrenMap[entry.th32ParentProcessID] = list;
                        }
                        list.Add(entry.th32ProcessID);
                    } while (Process32NextW(snap, ref entry));
                }
            }
            finally
            {
                CloseHandle(snap);
            }
        }

        // BFS from rootPid to collect all descendant processes (WebView2 browser/renderer/GPU subprocesses)
        var queue = new Queue<uint>();
        var visited = new HashSet<uint> { (uint)rootPid };
        queue.Enqueue((uint)rootPid);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!childrenMap.TryGetValue(current, out var kids)) continue;

            foreach (var kid in kids)
            {
                if (!visited.Add(kid)) continue;
                queue.Enqueue(kid);
                try
                {
                    using var p = Process.GetProcessById((int)kid);
                    childrenBytes += p.WorkingSet64;
                    childCount++;
                }
                catch { }
            }
        }

        long shellMb = shellBytes / (1024 * 1024);
        long totalMb = (shellBytes + childrenBytes) / (1024 * 1024);
        return (totalMb, shellMb, childCount);
    }
}
