using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Memory;
using Windows.Win32.System.Threading;

namespace FolderDeck.Shell;

/// <summary>
/// What the process's memory is made of, for the memory line of app.log
/// (<see cref="Services.AppServices.DescribeMemory"/>). The working set alone cannot tell a leak
/// from pages that Windows will trim (a log showed 950 MB falling to 150 MB with nothing closed):
/// this adds the private bytes (commit charge), the committed address space by kind — image (DLLs
/// and the exe), mapped (file mappings, shared sections: also GPU memory shared with the CPU),
/// private (native heaps, the GC heap, thread stacks) — the GC's own commit, and the handle, GDI,
/// USER and thread counts. A leak grows the private part; a big image part points at loaded
/// extensions, a big mapped part at file mappings or the GPU driver.
/// Any thread; a walk of the address space (a few thousand regions, about a millisecond). Never throws.
/// </summary>
internal static class ProcessMemory
{
    private const long Mb = 1024 * 1024;

    public static unsafe string Describe()
    {
        try
        {
            long image = 0, mapped = 0, privateBytes = 0;
            nuint address = 0;
            MEMORY_BASIC_INFORMATION info;
            nuint size = (nuint)sizeof(MEMORY_BASIC_INFORMATION);
            while (PInvoke.VirtualQuery((void*)address, &info, size) != 0)
            {
                if (info.State == VIRTUAL_ALLOCATION_TYPE.MEM_COMMIT)
                {
                    long bytes = (long)info.RegionSize;
                    switch (info.Type)
                    {
                        case PAGE_TYPE.MEM_IMAGE:
                            image += bytes;
                            break;
                        case PAGE_TYPE.MEM_MAPPED:
                            mapped += bytes;
                            break;
                        case PAGE_TYPE.MEM_PRIVATE:
                            privateBytes += bytes;
                            break;
                    }
                }

                nuint next = (nuint)info.BaseAddress + info.RegionSize;
                if (next <= address)
                {
                    break;
                }

                address = next;
            }

            using var self = Process.GetCurrentProcess();
            var current = new HANDLE(self.Handle);
            uint gdi = PInvoke.GetGuiResources(current, GET_GUI_RESOURCES_FLAGS.GR_GDIOBJECTS);
            uint user = PInvoke.GetGuiResources(current, GET_GUI_RESOURCES_FLAGS.GR_USEROBJECTS);
            long gcCommitted = GC.GetGCMemoryInfo().TotalCommittedBytes;
            return $"private {self.PrivateMemorySize64 / Mb} MB, committed image {image / Mb} / mapped {mapped / Mb} / private {privateBytes / Mb} MB, "
                + $"gc committed {gcCommitted / Mb} MB, handles {self.HandleCount}, gdi {gdi}, user {user}, threads {self.Threads.Count}";
        }
        catch (Exception ex)
        {
            return $"breakdown unavailable ({ex.GetType().Name})";
        }
    }

    /// <summary>
    /// Whose threads the process runs, for the <c>memory detail:</c> line: each thread is counted
    /// under the DLL its start address lies in (a thread pool of an extension or of security
    /// software shows under that DLL; the runtime's own threads under coreclr.dll). Any thread
    /// but the UI thread (a snapshot of the system's processes: some milliseconds). Never throws.
    /// </summary>
    public static string DescribeThreads()
    {
        try
        {
            var modules = ModuleMap.Capture();
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int total = 0;
            using var self = Process.GetCurrentProcess();
            foreach (ProcessThread thread in self.Threads)
            {
                total++;
                string owner = modules.NameOf(StartAddressOf(thread.Id));
                counts[owner] = counts.GetValueOrDefault(owner) + 1;
            }

            var top = counts.OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.OrdinalIgnoreCase).ToList();
            string parts = string.Join(", ", top.Take(10).Select(c => $"{c.Key} {c.Value}"));
            int rest = top.Skip(10).Sum(c => c.Value);
            return $"threads {total} by start module ({parts}{(rest > 0 ? $", others {rest}" : "")})";
        }
        catch (Exception ex)
        {
            return $"threads unavailable ({ex.GetType().Name})";
        }
    }

    /// <summary>
    /// The largest private allocations (<c>VirtualAlloc</c> blocks: committed of reserved), how many
    /// there are and the number of native heaps, for the <c>memory detail:</c> line. One block of
    /// hundreds of MB points at one component's buffer; many middle-sized ones at heaps that grew.
    /// Any thread. Never throws.
    /// </summary>
    public static unsafe string DescribePrivate()
    {
        try
        {
            var blocks = new Dictionary<nuint, (long Committed, long Reserved)>();
            nuint address = 0;
            MEMORY_BASIC_INFORMATION info;
            nuint size = (nuint)sizeof(MEMORY_BASIC_INFORMATION);
            while (PInvoke.VirtualQuery((void*)address, &info, size) != 0)
            {
                if (info.Type == PAGE_TYPE.MEM_PRIVATE && info.State != VIRTUAL_ALLOCATION_TYPE.MEM_FREE)
                {
                    nuint key = (nuint)info.AllocationBase;
                    var block = blocks.GetValueOrDefault(key);
                    long bytes = (long)info.RegionSize;
                    blocks[key] = (block.Committed + (info.State == VIRTUAL_ALLOCATION_TYPE.MEM_COMMIT ? bytes : 0), block.Reserved + bytes);
                }

                nuint next = (nuint)info.BaseAddress + info.RegionSize;
                if (next <= address)
                {
                    break;
                }

                address = next;
            }

            var largest = blocks.OrderByDescending(b => b.Value.Committed).Take(8)
                .Select(b => $"0x{(ulong)b.Key:x} {b.Value.Committed / Mb} of {b.Value.Reserved / Mb} MB");
            int big = blocks.Count(b => b.Value.Committed >= 16 * Mb);
            long bigBytes = blocks.Where(b => b.Value.Committed >= 16 * Mb).Sum(b => b.Value.Committed);
            uint heaps = Native.GetProcessHeaps(0, null);
            return $"private allocations {blocks.Count} ({big} of 16 MB or more: {bigBytes / Mb} MB), native heaps {heaps}, largest: {string.Join(", ", largest)}";
        }
        catch (Exception ex)
        {
            return $"private allocations unavailable ({ex.GetType().Name})";
        }
    }

    /// <summary>"thread 1234 "Overlays-2" (starts in coreclr.dll)": for a line about one thread. Never throws.</summary>
    public static string ThreadLabel(uint threadId, ModuleMap? modules = null)
    {
        string name = "";
        nint start = 0;
        nint handle = Native.OpenThread(Native.ThreadQueryInformation, false, threadId);
        if (handle != 0)
        {
            try
            {
                if (Native.GetThreadDescription(handle, out nint text) >= 0 && text != 0)
                {
                    name = Marshal.PtrToStringUni(text) ?? "";
                    Native.LocalFree(text);
                }

                start = StartAddressOf(handle);
            }
            finally
            {
                Native.CloseHandle(handle);
            }
        }

        string module;
        try
        {
            module = (modules ?? ModuleMap.Capture()).NameOf(start);
        }
        catch (Exception)
        {
            module = "?";
        }

        return $"thread {threadId}{(name.Length > 0 ? $" \"{name}\"" : "")} (starts in {module})";
    }

    private static nint StartAddressOf(int threadId)
    {
        nint handle = Native.OpenThread(Native.ThreadQueryInformation, false, (uint)threadId);
        if (handle == 0)
        {
            return 0;
        }

        try
        {
            return StartAddressOf(handle);
        }
        finally
        {
            Native.CloseHandle(handle);
        }
    }

    private static unsafe nint StartAddressOf(nint thread)
    {
        nint start = 0;
        return Native.NtQueryInformationThread(thread, Native.ThreadQuerySetWin32StartAddress, &start, (uint)sizeof(nint), null) >= 0 ? start : 0;
    }

    /// <summary>The loaded DLLs by address: which one an address (a thread's start) lies in.</summary>
    internal sealed class ModuleMap
    {
        private readonly List<(long Start, long End, string Name)> _modules = [];

        public static ModuleMap Capture()
        {
            var map = new ModuleMap();
            using var self = Process.GetCurrentProcess();
            foreach (ProcessModule module in self.Modules)
            {
                long start = module.BaseAddress;
                map._modules.Add((start, start + module.ModuleMemorySize, module.ModuleName ?? "?"));
            }

            return map;
        }

        /// <summary>The DLL's file name; "(no module)" for code outside every DLL (JIT-compiled), "?" when unknown.</summary>
        public string NameOf(nint address)
        {
            if (address == 0)
            {
                return "?";
            }

            long at = address;
            foreach (var (start, end, name) in _modules)
            {
                if (at >= start && at < end)
                {
                    return name;
                }
            }

            return "(no module)";
        }
    }

    private static unsafe class Native
    {
        public const uint ThreadQueryInformation = 0x0040;
        public const int ThreadQuerySetWin32StartAddress = 9;

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern nint OpenThread(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint threadId);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(nint handle);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern int GetThreadDescription(nint thread, out nint description);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern nint LocalFree(nint memory);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern uint GetProcessHeaps(uint count, nint* heaps);

        [DllImport("ntdll.dll", ExactSpelling = true)]
        public static extern int NtQueryInformationThread(nint thread, int informationClass, void* information, uint length, uint* returned);
    }
}
