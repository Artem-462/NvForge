using System.Runtime.InteropServices;

namespace NvForge.Core.Services;

/// <summary>
/// Read-only display adapter metadata obtained via DXGI.
/// </summary>
public sealed record DxgiAdapterRecord(
    string Description,
    uint VendorId,
    uint DeviceId,
    uint SubSystemId,
    ulong DedicatedVideoMemory);

/// <summary>
/// Read-only native DXGI adapter enumeration to obtain accurate >4 GB VRAM and PCI IDs.
/// </summary>
internal static class DxgiAdapterProbe
{
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
    private const uint DxgiAdapterFlagSoftware = 2;

    [DllImport("dxgi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    public static IReadOnlyList<DxgiAdapterRecord> EnumerateHardwareAdapters()
    {
        var results = new List<DxgiAdapterRecord>();
        Guid factoryGuid = typeof(IDXGIFactory1).GUID;
        IntPtr factoryPtr = IntPtr.Zero;
        IDXGIFactory1? factory = null;

        try
        {
            int hr = CreateDXGIFactory1(ref factoryGuid, out factoryPtr);
            if (hr < 0 || factoryPtr == IntPtr.Zero)
            {
                return results;
            }

            factory = (IDXGIFactory1)Marshal.GetObjectForIUnknown(factoryPtr);

            uint index = 0;
            while (true)
            {
                int enumHr = factory.EnumAdapters1(index, out IDXGIAdapter1? adapter);
                if (enumHr == DxgiErrorNotFound || enumHr < 0 || adapter is null)
                {
                    break;
                }

                try
                {
                    if (adapter.GetDesc1(out DXGI_ADAPTER_DESC1 desc) >= 0)
                    {
                        bool isSoftware = (desc.Flags & DxgiAdapterFlagSoftware) != 0;
                        if (!isSoftware)
                        {
                            results.Add(new DxgiAdapterRecord(
                                desc.Description?.Trim() ?? string.Empty,
                                desc.VendorId,
                                desc.DeviceId,
                                desc.SubSysId,
                                desc.DedicatedVideoMemory.ToUInt64()));
                        }
                    }
                }
                finally
                {
                    if (Marshal.IsComObject(adapter))
                    {
                        Marshal.ReleaseComObject(adapter);
                    }
                }

                index++;
            }
        }
        catch
        {
            // Fall back cleanly to WMI/Registry if DXGI is unavailable (e.g., headless environments).
        }
        finally
        {
            if (factory is not null && Marshal.IsComObject(factory))
            {
                Marshal.ReleaseComObject(factory);
            }

            if (factoryPtr != IntPtr.Zero)
            {
                Marshal.Release(factoryPtr);
            }
        }

        return results;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public LUID AdapterLuid;
        public uint Flags;
    }

    [ComImport]
    [Guid("770aae78-f26f-4dba-a829-253c83d1b387")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        // IDXGIObject slots
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, [MarshalAs(UnmanagedType.IUnknown)] object? unknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);

        // IDXGIFactory slots
        [PreserveSig] int EnumAdapters(uint adapterIndex, out IntPtr adapter);
        [PreserveSig] int MakeWindowAssociation(IntPtr windowHandle, uint flags);
        [PreserveSig] int GetWindowAssociation(out IntPtr windowHandle);
        [PreserveSig] int CreateSwapChain(IntPtr device, IntPtr desc, out IntPtr swapChain);
        [PreserveSig] int CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);

        // IDXGIFactory1 slots
        [PreserveSig] int EnumAdapters1(uint adapterIndex, out IDXGIAdapter1? adapter);
        [PreserveSig] [return: MarshalAs(UnmanagedType.Bool)] bool IsCurrent();
    }

    [ComImport]
    [Guid("29038f61-3839-4626-91fd-086879011a05")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        // IDXGIObject slots
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, [MarshalAs(UnmanagedType.IUnknown)] object? unknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);

        // IDXGIAdapter slots
        [PreserveSig] int EnumOutputs(uint outputIndex, out IntPtr output);
        [PreserveSig] int GetDesc(out IntPtr desc);
        [PreserveSig] int CheckInterfaceSupport(ref Guid interfaceName, out long umdVersion);

        // IDXGIAdapter1 slots
        [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 desc);
    }
}
