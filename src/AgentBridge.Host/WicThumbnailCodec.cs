// Sent-image thumbnails through the Windows Imaging Component (docs/design/sent-image-thumbnails.md, slice 2b):
// decode the first frame, scale it to maxSide, and re-encode it as PNG, then JPEG at 80 and 60, so no metadata
// survives. Windows only and no package; a host elsewhere offers no thumbnails.
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace AgentBridge.Host;

[SupportedOSPlatform("windows")]
sealed class WicThumbnailCodec(long maxPixels = WicThumbnailCodec.MaxPixels) : IThumbnailCodec
{
    // An image with more pixels is never decoded: its frame could need gigabytes (32 MP is 128 MB as BGRA).
    internal const long MaxPixels = 32L * 1024 * 1024;
    static readonly Guid Factory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    static readonly Guid Microsoft = new("f0e749ca-edef-4589-a73a-ee0e626a2a2b");
    static readonly Guid Png = new("1b7cfaf4-713f-473c-bbcd-6137425faeaf");
    static readonly Guid Jpeg = new("19e4a5aa-5662-4fc5-a0c0-1758028e1057");
    // The containers staging accepts as images (PNG, JPEG, GIF, WebP, HEIF); a file another codec claims is refused.
    static readonly Guid[] Containers =
    [
        Png, Jpeg, new("1f8a5601-7d4d-4cbd-9c82-1bc8d4eeb9a5"), new("e094b0e2-67f2-45b3-b0ea-115337ca7cf3"), new("e1e62521-6787-405b-a339-500715b5763f"),
    ];
    static readonly Guid Bgra = new("6fddc324-4e03-4bfe-b185-3d77768dc90f");
    static readonly Guid Bgr = new("6fddc324-4e03-4bfe-b185-3d77768dc90c");
    const int OnDemand = 0, NoCache = 2, CacheOnLoad = 1, Fant = 3;

    // The stream must be a file's, read from its start; anything else throws and reads as not found.
    public ThumbnailImage? Make(Stream image, int maxSide, int maxBytes)
    {
        if (image is not FileStream file) { throw new ArgumentException("a thumbnail is made from a file", nameof(image)); }
        var held = new List<object>();
        // The decoder reads through the raw handle until it is released, so the handle may not close before then.
        var handle = file.SafeFileHandle;
        var added = false;
        var vendor = Marshal.AllocCoTaskMem(16);
        try
        {
            handle.DangerousAddRef(ref added);
            Marshal.StructureToPtr(Microsoft, vendor, false);
            var factory = Hold(held, (IWICImagingFactory)Activator.CreateInstance(Type.GetTypeFromCLSID(Factory, throwOnError: true)!)!);
            factory.CreateDecoderFromFileHandle(handle.DangerousGetHandle(), vendor, OnDemand, out var decoder);
            Hold(held, decoder).GetContainerFormat(out var container);
            if (!Containers.Contains(container)) { throw new NotSupportedException("not a staged image format"); }
            decoder.GetFrame(0, out var frame);
            Hold(held, frame).GetSize(out var width, out var height);
            if (width == 0 || height == 0 || (long)width * height > maxPixels) { return null; }
            var scale = Math.Min(1.0, (double)maxSide / Math.Max(width, height));
            uint w = Math.Max(1u, (uint)Math.Round(width * scale)), h = Math.Max(1u, (uint)Math.Round(height * scale));
            var bgra = Convert(factory, frame, Bgra, held);
            factory.CreateBitmapScaler(out var scaler);
            Hold(held, scaler).Initialize(bgra, w, h, Fant);
            // Decoded and scaled once; each encode below reads these few pixels.
            factory.CreateBitmapFromSource((IWICBitmapSource)scaler, CacheOnLoad, out var small);
            Hold(held, small);
            IWICBitmapSource? opaque = null;
            foreach (var (into, type, quality) in new (Guid, string, float?)[] { (Png, "image/png", null), (Jpeg, "image/jpeg", 0.8f), (Jpeg, "image/jpeg", 0.6f) })
            {
                // JPEG has no alpha: transparent parts go white, as a viewer would show them, not black.
                var source = quality is null ? small : opaque ??= OnWhite(factory, small, w, h, held);
                if (Encode(factory, source, w, h, into, quality, maxBytes, held) is { } bytes) { return new((int)width, (int)height, type, bytes); }
            }
            return null;
        }
        finally
        {
            for (var i = held.Count - 1; i >= 0; i--) { Marshal.FinalReleaseComObject(held[i]); }
            if (added) { handle.DangerousRelease(); }
            Marshal.FreeCoTaskMem(vendor);
        }
    }

    // The BGRA pixels composited over white, every alpha 255.
    static IWICBitmapSource OnWhite(IWICImagingFactory factory, IWICBitmapSource small, uint w, uint h, List<object> held)
    {
        var stride = w * 4;
        var pixels = new byte[stride * h];
        small.CopyPixels(IntPtr.Zero, stride, (uint)pixels.Length, pixels);
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var a = pixels[i + 3];
            for (var c = 0; c < 3; c++) { pixels[i + c] = (byte)((pixels[i + c] * a + 255 * (255 - a) + 127) / 255); }
            pixels[i + 3] = 255;
        }
        var format = Bgra;
        factory.CreateBitmapFromMemory(w, h, ref format, stride, (uint)pixels.Length, pixels, out var bitmap);
        return Hold(held, bitmap);
    }

    static T Hold<T>(List<object> held, T com) where T : class { held.Add(com); return com; }

    static IWICBitmapSource Convert(IWICImagingFactory factory, IWICBitmapSource source, Guid format, List<object> held)
    {
        factory.CreateFormatConverter(out var converter);
        Hold(held, converter).Initialize(source, ref format, 0, IntPtr.Zero, 0, 0);
        return (IWICBitmapSource)converter;
    }

    // The encoded bytes, or null when they come to more than maxBytes.
    static byte[]? Encode(IWICImagingFactory factory, IWICBitmapSource small, uint w, uint h, Guid container, float? quality, int maxBytes, List<object> held)
    {
        Marshal.ThrowExceptionForHR(CreateStreamOnHGlobal(IntPtr.Zero, true, out var stream));
        Hold(held, stream);
        factory.CreateEncoder(ref container, IntPtr.Zero, out var encoder);
        Hold(held, encoder).Initialize(stream, NoCache);
        encoder.CreateNewFrame(out var frame, out var options);
        Hold(held, frame);
        Hold(held, options);
        if (quality is { } q) { SetQuality(options, q); }
        frame.Initialize(options);
        frame.SetSize(w, h);
        var format = quality is null ? Bgra : Bgr;
        frame.SetPixelFormat(ref format);
        frame.WriteSource(format == Bgra ? small : Convert(factory, small, format, held), IntPtr.Zero);
        frame.Commit();
        encoder.Commit();
        stream.Stat(out var stat, 1);
        if (stat.cbSize > maxBytes) { return null; }
        var bytes = new byte[stat.cbSize];
        stream.Seek(0, 0, IntPtr.Zero);
        stream.Read(bytes, bytes.Length, IntPtr.Zero);
        return bytes;
    }

    static void SetQuality(IPropertyBag2 options, float quality)
    {
        var variant = Marshal.AllocCoTaskMem(32);
        try
        {
            Marshal.GetNativeVariantForObject(quality, variant);
            options.Write(1, [new PropBag2 { Name = "ImageQuality" }], variant);
        }
        finally { Marshal.FreeCoTaskMem(variant); }
    }

    [DllImport("ole32.dll")]
    static extern int CreateStreamOnHGlobal(IntPtr global, bool deleteOnRelease, out IStream stream);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PropBag2
    {
        public uint Type;
        public ushort Vt;
        public ushort ClipFormat;
        public uint Hint;
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        public Guid Clsid;
    }

    // Each interface declares its vtable in order up to the last method used; the _ names hold slots never called.
    [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IWICImagingFactory
    {
        void _0(); void _1();
        void CreateDecoderFromFileHandle(IntPtr file, IntPtr vendor, int options, out IWICBitmapDecoder decoder);
        void _3(); void _4();
        void CreateEncoder(ref Guid container, IntPtr vendor, out IWICBitmapEncoder encoder);
        void _6();
        void CreateFormatConverter(out IWICFormatConverter converter);
        void CreateBitmapScaler(out IWICBitmapScaler scaler);
        void _9(); void _10(); void _11(); void _12(); void _13(); void _14();
        void CreateBitmapFromSource(IWICBitmapSource source, int option, out IWICBitmapSource bitmap);
        void _16();
        void CreateBitmapFromMemory(uint width, uint height, ref Guid format, uint stride, uint size,
            [In, MarshalAs(UnmanagedType.LPArray)] byte[] buffer, out IWICBitmapSource bitmap);
    }

    [ComImport, Guid("9edde9e7-8dee-47ea-99df-e6faf2ed44bf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IWICBitmapDecoder
    {
        void _0(); void _1();
        void GetContainerFormat(out Guid format);
        void _3(); void _4(); void _5(); void _6(); void _7(); void _8(); void _9();
        void GetFrame(uint index, out IWICBitmapSource frame);
    }

    [ComImport, Guid("00000120-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IWICBitmapSource
    {
        void GetSize(out uint width, out uint height);
        void _1(); void _2(); void _3();
        void CopyPixels(IntPtr rect, uint stride, uint size, [Out, MarshalAs(UnmanagedType.LPArray)] byte[] buffer);
    }

    [ComImport, Guid("00000301-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IWICFormatConverter
    {
        void _0(); void _1(); void _2(); void _3(); void _4();
        void Initialize(IWICBitmapSource source, ref Guid format, int dither, IntPtr palette, double alpha, int paletteType);
    }

    [ComImport, Guid("00000302-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IWICBitmapScaler
    {
        void _0(); void _1(); void _2(); void _3(); void _4();
        void Initialize(IWICBitmapSource source, uint width, uint height, int mode);
    }

    [ComImport, Guid("00000103-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IWICBitmapEncoder
    {
        void Initialize(IStream stream, int cache);
        void _1(); void _2(); void _3(); void _4(); void _5(); void _6();
        void CreateNewFrame(out IWICBitmapFrameEncode frame, out IPropertyBag2 options);
        void Commit();
    }

    [ComImport, Guid("00000105-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IWICBitmapFrameEncode
    {
        void Initialize(IPropertyBag2 options);
        void SetSize(uint width, uint height);
        void _2();
        void SetPixelFormat(ref Guid format);
        void _4(); void _5(); void _6(); void _7();
        void WriteSource(IWICBitmapSource source, IntPtr rect);
        void Commit();
    }

    [ComImport, Guid("22f55882-280b-11d0-a8a9-00a0c90c2004"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyBag2
    {
        void _0();
        void Write(uint count, [In, MarshalAs(UnmanagedType.LPArray)] PropBag2[] bag, IntPtr values);
    }
}
