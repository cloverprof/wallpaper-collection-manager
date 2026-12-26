using System.Runtime.InteropServices;

namespace WallArchivist.Services;

// COM declarations must preserve vtable order, including unused slots.
internal static class WicNative
{
    internal static IWICImagingFactory? CreateWicFactory()
    {
        try
        {
            if (Type.GetTypeFromCLSID(ClsidWicImagingFactory) is not { } factoryType) return null;
            return Activator.CreateInstance(factoryType) as IWICImagingFactory;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            return null;
        }
    }

    internal static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
            Marshal.ReleaseComObject(obj);
    }

    private static readonly Guid ClsidWicImagingFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    internal static readonly Guid GuidWicPixelFormat32bppBgra = new("6fddc324-4e03-4bfe-b185-3d77768dc90f");
    [DllImport("ole32.dll")] internal static extern int PropVariantClear(ref PropVariant pvar);

    internal static bool CopyBgra(IWICBitmapSource source, WICRect rect, byte[] destination)
    {
        uint stride = checked((uint)rect.Width * 4);
        uint size = checked(stride * (uint)rect.Height);
        if (size > destination.Length) return false;
        var pin = GCHandle.Alloc(destination, GCHandleType.Pinned);
        try { return source.CopyPixels(ref rect, stride, size, pin.AddrOfPinnedObject()) == 0; }
        finally { pin.Free(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WICRect
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public ushort uiVal;
    }

    [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IWICImagingFactory
    {
        [PreserveSig] int CreateDecoderFromFilename([MarshalAs(UnmanagedType.LPWStr)] string f, IntPtr v, uint a, uint m, out IWICBitmapDecoder d);
        [PreserveSig] int CreateDecoderFromStream(IntPtr s, IntPtr v, uint m, out IntPtr d);
        [PreserveSig] int CreateDecoderFromFileHandle(IntPtr h, IntPtr v, uint m, out IntPtr d);
        [PreserveSig] int CreateComponentInfo(in Guid c, out IntPtr i);
        [PreserveSig] int CreateDecoder(in Guid g, IntPtr v, out IntPtr d);
        [PreserveSig] int CreateEncoder(in Guid g, IntPtr v, out IntPtr e);
        [PreserveSig] int CreatePalette(out IntPtr p);
        [PreserveSig] int CreateFormatConverter(out IWICFormatConverter c);
        [PreserveSig] int CreateBitmapScaler(out IWICBitmapScaler s);
        [PreserveSig] int CreateBitmapClipper(out IntPtr c);
        [PreserveSig] int CreateBitmapFlipRotator(out IWICBitmapFlipRotator r);
        [PreserveSig] int CreateStream(out IntPtr s);
    }

    [ComImport, Guid("9edde9e7-8dee-47ea-99df-e6faf2ed44bf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IWICBitmapDecoder
    {
        [PreserveSig] int QueryCapability(IntPtr s, out uint c);
        [PreserveSig] int Initialize(IntPtr s, uint o);
        [PreserveSig] int GetContainerFormat(out Guid g);
        [PreserveSig] int GetDecoderInfo(out IntPtr i);
        [PreserveSig] int CopyPalette(IntPtr p);
        [PreserveSig] int GetMetadataQueryReader(out IWICMetadataQueryReader r);
        [PreserveSig] int GetPreview(out IntPtr s);
        [PreserveSig] int GetColorContexts(uint c, IntPtr cc, out uint a);
        [PreserveSig] int GetThumbnail(out IntPtr t);
        [PreserveSig] int GetFrameCount(out uint count);
        [PreserveSig] int GetFrame(uint index, out IWICBitmapFrameDecode frame);
    }

    [ComImport, Guid("00000120-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IWICBitmapSource
    {
        [PreserveSig] int GetSize(out uint w, out uint h);
        [PreserveSig] int GetPixelFormat(out Guid f);
        [PreserveSig] int GetResolution(out double dx, out double dy);
        [PreserveSig] int CopyPalette(IntPtr p);
        [PreserveSig] int CopyPixels(ref WICRect prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
    }

    [ComImport, Guid("3b16811b-6a43-4ec9-a813-3d930c13b940"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IWICBitmapFrameDecode : IWICBitmapSource
    {
        [PreserveSig] new int GetSize(out uint w, out uint h);
        [PreserveSig] new int GetPixelFormat(out Guid f);
        [PreserveSig] new int GetResolution(out double dx, out double dy);
        [PreserveSig] new int CopyPalette(IntPtr p);
        [PreserveSig] new int CopyPixels(ref WICRect prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
        [PreserveSig] int GetMetadataQueryReader(out IWICMetadataQueryReader r);
    }

    [ComImport, Guid("00000301-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IWICFormatConverter : IWICBitmapSource
    {
        [PreserveSig] new int GetSize(out uint w, out uint h);
        [PreserveSig] new int GetPixelFormat(out Guid f);
        [PreserveSig] new int GetResolution(out double dx, out double dy);
        [PreserveSig] new int CopyPalette(IntPtr p);
        [PreserveSig] new int CopyPixels(ref WICRect prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
        [PreserveSig] int Initialize([MarshalAs(UnmanagedType.Interface)] IWICBitmapSource s, in Guid dst, uint d, IntPtr p, double a, uint pt);
    }

    [ComImport, Guid("00000302-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IWICBitmapScaler : IWICBitmapSource
    {
        [PreserveSig] new int GetSize(out uint w, out uint h);
        [PreserveSig] new int GetPixelFormat(out Guid f);
        [PreserveSig] new int GetResolution(out double dx, out double dy);
        [PreserveSig] new int CopyPalette(IntPtr p);
        [PreserveSig] new int CopyPixels(ref WICRect prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
        [PreserveSig] int Initialize([MarshalAs(UnmanagedType.Interface)] IWICBitmapSource s, uint w, uint h, uint m);
    }

    [ComImport, Guid("5009834f-2d6a-41ce-9e1b-17c5aff7a782"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IWICBitmapFlipRotator : IWICBitmapSource
    {
        [PreserveSig] new int GetSize(out uint w, out uint h);
        [PreserveSig] new int GetPixelFormat(out Guid f);
        [PreserveSig] new int GetResolution(out double dx, out double dy);
        [PreserveSig] new int CopyPalette(IntPtr p);
        [PreserveSig] new int CopyPixels(ref WICRect prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
        [PreserveSig] int Initialize([MarshalAs(UnmanagedType.Interface)] IWICBitmapSource s, uint o);
    }

    [ComImport, Guid("30989668-e1c9-4597-b395-458eedb808df"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IWICMetadataQueryReader
    {
        [PreserveSig] int GetContainerFormat(out Guid g);
        [PreserveSig] int GetLocation(uint c, IntPtr s, out uint a);
        [PreserveSig] int GetMetadataByName([MarshalAs(UnmanagedType.LPWStr)] string name, ref PropVariant pv);
        [PreserveSig] int GetEnumerator(out IntPtr e);
    }
}
