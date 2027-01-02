using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SmartPhoto.Core.Cartoon;

namespace SmartPhoto.Platform;

/// <summary>显卡的专用显存（DXGI）和物理内存（卡通化用，docs/design/cartoon-generative.md 第 5 节）。</summary>
internal static unsafe class SystemHardware
{
    /// <summary>读不到时是空的。</summary>
    public static IReadOnlyList<GpuAdapter> GpuAdapters()
    {
        var found = new List<GpuAdapter>();
        var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");   // IDXGIFactory1
        if (CreateDXGIFactory1(&iid, out void* factory) < 0) return found;
        try
        {
            // IDXGIFactory1::EnumAdapters1 是第 12 个，IDXGIAdapter1::GetDesc1 是第 10 个，IUnknown::Release 是第 2 个
            var enumerate = (delegate* unmanaged[Stdcall]<void*, uint, void**, int>)(*(void***)factory)[12];
            for (uint i = 0; i < 32; i++)
            {
                void* adapter;
                if (enumerate(factory, i, &adapter) < 0) break;
                AdapterDescription d;
                if (((delegate* unmanaged[Stdcall]<void*, AdapterDescription*, int>)(*(void***)adapter)[10])(adapter, &d) >= 0)
                    found.Add(new GpuAdapter(new string(d.Description), (long)d.DedicatedVideoMemory));
                Release(adapter);
            }
        }
        finally { Release(factory); }
        return found;
    }

    /// <summary>读不到时为 0。</summary>
    public static long TotalMemory()
    {
        var s = new MemoryStatus { Length = (uint)sizeof(MemoryStatus) };
        return GlobalMemoryStatusEx(&s) ? (long)s.TotalPhysical : 0;
    }

    private static void Release(void* unknown) => ((delegate* unmanaged[Stdcall]<void*, uint>)(*(void***)unknown)[2])(unknown);

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterDescription
    {
        public fixed char Description[128];
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public long Luid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)] private static extern int CreateDXGIFactory1(Guid* iid, out void* factory);
    [DllImport("kernel32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GlobalMemoryStatusEx(MemoryStatus* status);
}
