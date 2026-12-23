using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace ClipsProbe;

/// <summary>
/// Media Foundation 的 Source Reader：顺着一帧一帧读视频（系统的视频处理器转颜色、缩小、按旋转转正、去掉 HEVC 的填充行）。
/// 给了 Win2D 的设备就走显卡：解出来的帧是显卡上的 B8G8R8A8 画面，直接画（第 0 步定下来用这个）；不给就复制到内存（BGRX，慢，只做对照）。
/// 只用到几个 COM 方法，直接按虚函数表的位置调（不用另外的库）。
/// </summary>
public sealed unsafe class MfReader : IDisposable
{
    private const uint FirstVideo = 0xFFFFFFFC, AllStreams = 0xFFFFFFFE;
    private const int EndOfStream = 0x2;

    private static readonly Guid EnableVideoProcessing = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
    private static readonly Guid EnableAdvancedVideoProcessing = new("0f81da2c-b537-4672-a8b2-a681b17307a3");
    private static readonly Guid EnableHardwareTransforms = new("a634a91c-822b-41b9-a494-4de4643612b0");
    private static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid SubType = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid FrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid DisplayAperture = new("d7388766-18fe-48c6-a177-ee894867c8c4");
    private static readonly Guid PdDuration = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
    private static readonly Guid VideoRotation = new("c380465d-2271-428c-9b83-ecea3b4a85c1");
    private static readonly Guid MediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid FormatRgb32 = new("00000016-0000-0010-8000-00AA00389B71");
    private static readonly Guid FormatArgb32 = new("00000015-0000-0010-8000-00AA00389B71");
    private static readonly Guid Iid2DBuffer = new("7DC9D5F9-9ED9-44ec-9BBF-0600BB589FBB");

    [DllImport("mfplat.dll")] private static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll")] private static extern int MFCreateDXGIDeviceManager(out uint token, out IntPtr manager);
    [DllImport("d3d11.dll")] private static extern int CreateDirect3D11SurfaceFromDXGISurface(IntPtr dxgiSurface, out IntPtr graphicsSurface);
    private static readonly Guid D3DManager = new("ec822da2-e1e9-4b29-a0d8-563c719f5269");
    private static readonly Guid IidDxgiAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IidD3D11Device = new("db6f6ddb-ac77-4e88-8253-819df9bbf140");
    private static readonly Guid IidMultithread = new("9B7E4E00-342C-4106-A19F-4F2704F689F0");
    private static readonly Guid IidDxgiBuffer = new("e7174cfa-1c9e-48b1-8866-626226bfc258");
    private static readonly Guid IidTexture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid IidDxgiSurface = new("cafcb56c-6ac3-4889-bf47-9e23bbd260ec");
    private readonly CanvasDevice? _gpu;
    private IntPtr _manager;
    [DllImport("mfplat.dll")] private static extern int MFCreateAttributes(out IntPtr attributes, uint size);
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out IntPtr type);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] private static extern int MFCreateSourceReaderFromURL(string url, IntPtr attributes, out IntPtr reader);

    private static readonly Lazy<bool> s_started = new(() => { Check(MFStartup(0x00020070, 0)); return true; });

    private IntPtr _reader;

    /// <summary>画面在文件里的宽高（没转正）、输出的宽高、要顺时针转几度才是正的、帧率。</summary>
    public int NativeWidth { get; }
    public int NativeHeight { get; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Stride { get; private set; }
    public int Rotation { get; }
    /// <summary>真正要显示的宽高（HEVC 常常按 16 的倍数解成 1088 高，底下几行是填充）。</summary>
    public int DisplayWidth { get; }
    public int DisplayHeight { get; }

    public double Fps { get; }
    public TimeSpan Duration { get; }
    public bool Scaled { get; private set; }

    /// <param name="maxW">输出不超过这么大（按转正以后的方向；null = 原样大小）。输出已经转正了。</param>
    /// <summary>试做用：输出 NV12（不转颜色）、用简单的视频处理（不缩小）。</summary>
    public static bool Nv12 { get; set; }
    public static bool SimpleProcessing { get; set; }
    private static readonly Guid FormatNv12 = new("3231564E-0000-0010-8000-00AA00389B71");

    public MfReader(string path, int? maxW = null, int? maxH = null, bool hardware = true, CanvasDevice? gpu = null)
    {
        _ = s_started.Value;
        _gpu = gpu;
        Check(MFCreateAttributes(out var attr, 4));
        try
        {
            if (gpu is not null)
            {
                // 和 Win2D 共用一个 D3D11 设备：解出来的帧是显卡上的画面，直接画
                IntPtr dev = D3DDeviceOf(gpu);
                try
                {
                    var iidMt = IidMultithread;
                    if (Marshal.QueryInterface(dev, in iidMt, out var mt) >= 0)
                    {
                        ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Vt(mt)[5])(mt, 1);
                        Release(mt);
                    }
                    Check(MFCreateDXGIDeviceManager(out uint token, out _manager));
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int>)Vt(_manager)[7])(_manager, dev, token));
                }
                finally { Release(dev); }
                var key = D3DManager;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr, int>)Vt(attr)[27])(attr, &key, _manager));
            }
            SetU32(attr, EnableHardwareTransforms, hardware ? 1u : 0u);
            if (SimpleProcessing) SetU32(attr, EnableVideoProcessing, 1); else SetU32(attr, EnableAdvancedVideoProcessing, 1);
            Check(MFCreateSourceReaderFromURL(path, attr, out _reader));
        }
        finally { Release(attr); }

        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, int, int>)Vt(_reader)[4])(_reader, AllStreams, 0));
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, int, int>)Vt(_reader)[4])(_reader, FirstVideo, 1));

        IntPtr native;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr*, int>)Vt(_reader)[5])(_reader, FirstVideo, 0, &native));
        try
        {
            ulong size = GetU64(native, FrameSize);
            NativeWidth = (int)(size >> 32); NativeHeight = (int)(size & 0xFFFFFFFF);
            Rotation = (int)GetU32(native, VideoRotation, 0);
            DisplayWidth = NativeWidth; DisplayHeight = NativeHeight;
            var area = stackalloc int[4];   // MFVideoArea：OffsetX、OffsetY（定点数）、cx、cy
            uint got;
            var key = DisplayAperture;
            if (((delegate* unmanaged[Stdcall]<IntPtr, Guid*, byte*, uint, uint*, int>)Vt(native)[15])(native, &key, (byte*)area, 16, &got) >= 0 && got == 16 && area[2] > 0 && area[3] > 0)
            { DisplayWidth = area[2]; DisplayHeight = area[3]; }
            ulong rate = GetU64(native, FrameRate, 0);
            Fps = rate == 0 ? 0 : (rate >> 32) / (double)Math.Max(1, rate & 0xFFFFFFFF);
        }
        finally { Release(native); }

        // 视频处理器会自己按 Rotation 转正（在要的画框里转正、放进去），所以画框按转正以后的方向算
        bool sideways = Rotation is 90 or 270;
        {
            var pv = stackalloc byte[24];
            var key = PdDuration;
            if (((delegate* unmanaged[Stdcall]<IntPtr, uint, Guid*, void*, int>)Vt(_reader)[12])(_reader, 0xFFFFFFFF, &key, pv) >= 0 && *(ushort*)pv == 21)
                Duration = TimeSpan.FromTicks(*(long*)(pv + 8));   // VT_UI8，100 纳秒
        }
        int w = sideways ? DisplayHeight : DisplayWidth, h = sideways ? DisplayWidth : DisplayHeight;
        if (maxW is { } mw && maxH is { } mh)
        {
            double s = Math.Min(1, Math.Min(mw / (double)w, mh / (double)h));
            w = Math.Max(2, (int)Math.Round(w * s / 2) * 2); h = Math.Max(2, (int)Math.Round(h * s / 2) * 2);
        }
        // 先试缩小输出；视频处理器不肯就按原尺寸
        if (!TrySetOutput(w, h)) { Check(TrySetOutputHr(0, 0)); }
        Scaled = Width != NativeWidth || Height != NativeHeight;
    }

    private bool TrySetOutput(int w, int h) => TrySetOutputHr(w, h) >= 0;

    private int TrySetOutputHr(int w, int h)
    {
        Check(MFCreateMediaType(out var type));
        try
        {
            SetGuid(type, MajorType, MediaTypeVideo);
            // GPU 模式要 ARGB32（B8G8R8A8）：RGB32 是 B8G8R8X8，Win2D 不收
            SetGuid(type, SubType, Nv12 ? FormatNv12 : _gpu is not null ? FormatArgb32 : FormatRgb32);
            if (w > 0) SetU64(type, FrameSize, ((ulong)(uint)w << 32) | (uint)h);
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint*, IntPtr, int>)Vt(_reader)[7])(_reader, FirstVideo, null, type);
            if (hr < 0) return hr;
        }
        finally { Release(type); }
        IntPtr current;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Vt(_reader)[6])(_reader, FirstVideo, &current));
        try
        {
            ulong size = GetU64(current, FrameSize);
            Width = (int)(size >> 32); Height = (int)(size & 0xFFFFFFFF);
            Stride = (int)GetU32(current, DefaultStride, (uint)(Width * 4));
        }
        finally { Release(current); }
        return 0;
    }

    /// <summary>跳到 <paramref name="time"/>（会落在前面的关键帧上，之后 ReadFrame 读到的帧时间可能早一点）。</summary>
    public void Seek(TimeSpan time)
    {
        var pv = stackalloc byte[24];
        new Span<byte>(pv, 24).Clear();
        *(ushort*)pv = 20;                  // VT_I8
        *(long*)(pv + 8) = time.Ticks;      // 100 纳秒
        var empty = Guid.Empty;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, void*, int>)Vt(_reader)[8])(_reader, &empty, pv));
    }

    /// <summary>读下一帧到 <paramref name="bgrx"/>（Width × Height × 4，按行紧挨着）。没有了返回 null，否则返回帧的时间。</summary>
    public TimeSpan? ReadFrame(byte[] bgrx) => ReadFrame(bgrx, copy: true);

    public TimeSpan? ReadFrame(byte[] bgrx, bool copy)
    {
        while (true)
        {
            uint index, flags; long ts; IntPtr sample;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint*, uint*, long*, IntPtr*, int>)Vt(_reader)[9])(
                _reader, FirstVideo, 0, &index, &flags, &ts, &sample));
            if ((flags & EndOfStream) != 0) { if (sample != IntPtr.Zero) Release(sample); return null; }
            if (sample == IntPtr.Zero) continue;   // 空隙
            try
            {
                IntPtr buffer;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Vt(sample)[40])(sample, 0, &buffer));
                try { if (copy && !Nv12) CopyOut(buffer, bgrx); }
                finally { Release(buffer); }
                return TimeSpan.FromTicks(ts);
            }
            finally { Release(sample); }
        }
    }

    /// <summary>GPU 模式：读下一帧，<paramref name="use"/> 里拿到的画面只在回调里有效。没有了返回 null。</summary>
    public TimeSpan? ReadFrame(Action<CanvasBitmap, TimeSpan>? use)
    {
        while (true)
        {
            uint index, flags; long ts; IntPtr sample;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint*, uint*, long*, IntPtr*, int>)Vt(_reader)[9])(
                _reader, FirstVideo, 0, &index, &flags, &ts, &sample));
            if ((flags & EndOfStream) != 0) { if (sample != IntPtr.Zero) Release(sample); return null; }
            if (sample == IntPtr.Zero) continue;
            var time = TimeSpan.FromTicks(ts);
            try
            {
                if (use is null) return time;
                IntPtr buffer;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Vt(sample)[40])(sample, 0, &buffer));
                try
                {
                    var iid = IidDxgiBuffer;
                    Check(Marshal.QueryInterface(buffer, in iid, out var dx));
                    try
                    {
                        IntPtr tex; uint sub;
                        var iidTex = IidTexture2D;
                        Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Vt(dx)[3])(dx, &iidTex, &tex));
                        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Vt(dx)[4])(dx, &sub));
                        try
                        {
                            if (sub != 0) throw new NotSupportedException($"画面是纹理数组的第 {sub} 层");
                            var iidSurf = IidDxgiSurface;
                            Check(Marshal.QueryInterface(tex, in iidSurf, out var surf));
                            try
                            {
                                Check(CreateDirect3D11SurfaceFromDXGISurface(surf, out var insp));
                                try
                                {
                                    var d3dSurface = MarshalInterface<IDirect3DSurface>.FromAbi(insp);
                                    using var bmp = CanvasBitmap.CreateFromDirect3D11Surface(_gpu!, d3dSurface, 96, CanvasAlphaMode.Ignore);
                                    use(bmp, time);
                                }
                                finally { Release(insp); }
                            }
                            finally { Release(surf); }
                        }
                        finally { Release(tex); }
                    }
                    finally { Release(dx); }
                }
                finally { Release(buffer); }
                return time;
            }
            finally { Release(sample); }
        }
    }

    private static IntPtr D3DDeviceOf(CanvasDevice device)
    {
        IntPtr winrt = MarshalInterface<IDirect3DDevice>.FromManaged(device);
        try
        {
            var iid = IidDxgiAccess;
            Check(Marshal.QueryInterface(winrt, in iid, out var access));
            try
            {
                IntPtr dev; var iidDev = IidD3D11Device;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Vt(access)[3])(access, &iidDev, &dev));
                return dev;
            }
            finally { Release(access); }
        }
        finally { Release(winrt); }
    }

    private void CopyOut(IntPtr buffer, byte[] dest)
    {
        int row = Width * 4;
        var iid = Iid2DBuffer;
        IntPtr b2d;
        if (Marshal.QueryInterface(buffer, in iid, out b2d) >= 0)
        {
            try
            {
                byte* scan; int pitch;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, int*, int>)Vt(b2d)[3])(b2d, &scan, &pitch));
                try
                {
                    fixed (byte* d = dest)
                        for (int y = 0; y < Height; y++) Buffer.MemoryCopy(scan + (long)y * pitch, d + (long)y * row, row, row);
                }
                finally { ((delegate* unmanaged[Stdcall]<IntPtr, int>)Vt(b2d)[4])(b2d); }
                return;
            }
            finally { Release(b2d); }
        }
        byte* p; uint max, cur;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, uint*, int>)Vt(buffer)[3])(buffer, &p, &max, &cur));
        try
        {
            int stride = Stride;
            byte* start = stride < 0 ? p + (long)(-stride) * (Height - 1) : p;
            fixed (byte* d = dest)
                for (int y = 0; y < Height; y++) Buffer.MemoryCopy(start + (long)y * stride, d + (long)y * row, row, row);
        }
        finally { ((delegate* unmanaged[Stdcall]<IntPtr, int>)Vt(buffer)[4])(buffer); }
    }

    public void Dispose()
    {
        if (_reader != IntPtr.Zero) { Release(_reader); _reader = IntPtr.Zero; }
        if (_manager != IntPtr.Zero) { Release(_manager); _manager = IntPtr.Zero; }
    }

    // ---------- COM ----------
    private static void** Vt(IntPtr p) => *(void***)p;
    private static void Release(IntPtr p) => ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Vt(p)[2])(p);
    private static void SetU32(IntPtr a, Guid key, uint v) => Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint, int>)Vt(a)[21])(a, &key, v));
    private static void SetU64(IntPtr a, Guid key, ulong v) => Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, ulong, int>)Vt(a)[22])(a, &key, v));
    private static void SetGuid(IntPtr a, Guid key, Guid v) => Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, int>)Vt(a)[24])(a, &key, &v));
    private static uint GetU32(IntPtr a, Guid key, uint fallback)
    {
        uint v;
        return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint*, int>)Vt(a)[7])(a, &key, &v) >= 0 ? v : fallback;
    }
    private static ulong GetU64(IntPtr a, Guid key, ulong? fallback = null)
    {
        ulong v;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, ulong*, int>)Vt(a)[8])(a, &key, &v);
        if (hr >= 0) return v;
        if (fallback is { } f) return f;
        Check(hr);
        return 0;
    }
    private static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }
}
