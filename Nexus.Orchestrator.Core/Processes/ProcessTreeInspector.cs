using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Nexus.Orchestrator.Core.Processes;

/// <summary>
/// Enumerates a root process and every descendant. Needed because `mvn spring-boot:run` and
/// `npm run dev` fork: the launcher PID is not the process that serves traffic.
/// </summary>
public static class ProcessTreeInspector
{
    private const uint SnapshotProcess = 0x00000002;

    /// <summary>
    /// Returns the root PID plus every descendant still alive. Unknown parents and inaccessible
    /// processes are omitted rather than failing the whole sample.
    /// </summary>
    public static IReadOnlyList<int> GetProcessIds(int? rootProcessId)
    {
        if (rootProcessId is not int root || root <= 0)
        {
            return Array.Empty<int>();
        }

        var processes = SnapshotProcesses();
        if (processes.Count == 0)
        {
            return Array.Empty<int>();
        }

        var childrenByParent = new Dictionary<int, List<int>>();
        foreach (var process in processes)
        {
            if (!childrenByParent.TryGetValue(process.ParentProcessId, out var children))
            {
                children = new List<int>();
                childrenByParent[process.ParentProcessId] = children;
            }

            children.Add(process.ProcessId);
        }

        var result = new List<int> { root };
        var queue = new Queue<int>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var parent = queue.Dequeue();

            if (!childrenByParent.TryGetValue(parent, out var children))
            {
                continue;
            }

            foreach (var child in children)
            {
                if (result.Contains(child))
                {
                    continue;
                }

                result.Add(child);
                queue.Enqueue(child);
            }
        }

        return result;
    }

    private static List<ProcessEntry> SnapshotProcesses()
    {
        var result = new List<ProcessEntry>();
        var snapshot = CreateToolhelp32Snapshot(SnapshotProcess, 0);

        if (snapshot == IntPtr.Zero || snapshot == INVALID_HANDLE_VALUE)
        {
            return result;
        }

        try
        {
            var entry = new ProcessEntry32
            {
                Size = Marshal.SizeOf<ProcessEntry32>()
            };

            if (!Process32First(snapshot, ref entry))
            {
                return result;
            }

            do
            {
                result.Add(new ProcessEntry(entry.ProcessId, entry.ParentProcessId));
                entry.Size = Marshal.SizeOf<ProcessEntry32>();
            }
            while (Process32Next(snapshot, ref entry));
        }
        catch (Exception ex) when (ex is Win32Exception or NotSupportedException or ExternalException)
        {
            // A partial snapshot is still useful for the processes already collected.
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return result;
    }

    private readonly record struct ProcessEntry(int ProcessId, int ParentProcessId);

    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public int Size;
        public uint UsageCount;
        public int ProcessId;
        public IntPtr DefaultHeapId;
        public int ModuleId;
        public int Threads;
        public int ParentProcessId;
        public int PriorityClassBase;
        public int UsageFlags;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 520)]
        public byte[] ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}