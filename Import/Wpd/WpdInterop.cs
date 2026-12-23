using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace SmartPhoto.Import.Wpd;

// Windows Portable Devices（WPD）COM 接口的最小声明。
// 方法顺序、IID、CLSID、属性键全部照抄 Windows SDK 10.0.26100 的 PortableDeviceApi.h / PortableDeviceTypes.h /
// PortableDevice.h（vtable 顺序错了会调到别的方法，所以没用到的方法也按顺序占位）。
// 用源生成的 COM（GeneratedComInterface）而不是 [ComImport]：Release 开了裁剪，内置 COM 互操作默认是关的。
// 一律 [PreserveSig]，自己看 HRESULT。

[StructLayout(LayoutKind.Sequential)]
internal struct PropertyKey(Guid fmtid, uint pid)
{
    public Guid FmtId = fmtid;
    public uint Pid = pid;
}

internal static class WpdKeys
{
    private static readonly Guid ObjectProps = new("EF6B490D-5CD8-437A-AFFC-DA8B60EE4A3C");
    private static readonly Guid ClientProps = new("204D9F0C-2292-4080-9F42-40664E70F859");

    public static readonly PropertyKey ObjectId = new(ObjectProps, 2);
    public static readonly PropertyKey ObjectName = new(ObjectProps, 4);
    public static readonly PropertyKey ObjectContentType = new(ObjectProps, 7);
    public static readonly PropertyKey ObjectIsHidden = new(ObjectProps, 9);
    public static readonly PropertyKey ObjectSize = new(ObjectProps, 11);
    public static readonly PropertyKey ObjectOriginalFileName = new(ObjectProps, 12);
    public static readonly PropertyKey ObjectDateModified = new(ObjectProps, 19);
    public static readonly PropertyKey ObjectCanDelete = new(ObjectProps, 26);

    public static readonly PropertyKey ClientName = new(ClientProps, 2);
    public static readonly PropertyKey ClientMajorVersion = new(ClientProps, 3);
    public static readonly PropertyKey ClientMinorVersion = new(ClientProps, 4);
    public static readonly PropertyKey ClientRevision = new(ClientProps, 5);
    public static readonly PropertyKey ClientDesiredAccess = new(ClientProps, 9);

    public static readonly PropertyKey ResourceDefault = new(new Guid("E81E79BE-34F0-41BF-B53F-F1A06AE87842"), 0);
    public static readonly PropertyKey ResourceThumbnail = new(new Guid("C7C407BA-98FA-46B5-9960-23FEC124CFDE"), 0);

    public static readonly Guid ContentTypeFolder = new("27E2E392-A111-48E0-AB0C-E17705A05F85");
    public static readonly Guid ContentTypeFunctionalObject = new("99ED0160-17FF-4C44-9D98-1D7A6F941921");

    /// <summary>设备根对象的 ID（WPD_DEVICE_OBJECT_ID）。</summary>
    public const string DeviceObjectId = "DEVICE";
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("625e2df8-6392-4cf0-9ad1-3cfa5f17775c")]
internal partial interface IPortableDevice
{
    [PreserveSig] int Open(string pszPnPDeviceID, IPortableDeviceValues pClientInfo);
    [PreserveSig] int SendCommand(uint dwFlags, nint pParameters, out nint ppResults);
    [PreserveSig] int Content(out IPortableDeviceContent ppContent);
    [PreserveSig] int Capabilities(out nint ppCapabilities);
    [PreserveSig] int Cancel();
    [PreserveSig] int Close();
    [PreserveSig] int Advise(uint dwFlags, nint pCallback, nint pParameters, out nint ppszCookie);
    [PreserveSig] int Unadvise(nint pszCookie);
    [PreserveSig] int GetPnPDeviceID(out nint ppszPnPDeviceID);
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("6a96ed84-7c73-4480-9938-bf5af477d426")]
internal partial interface IPortableDeviceContent
{
    [PreserveSig] int EnumObjects(uint dwFlags, string pszParentObjectID, IPortableDeviceValues? pFilter, out nint ppEnum);   // 用 WpdNative.Take 包
    [PreserveSig] int Properties(out IPortableDeviceProperties ppProperties);
    [PreserveSig] int Transfer(out nint ppResources);   // 用 WpdNative.Take 包
    [PreserveSig] int CreateObjectWithPropertiesOnly(nint pValues, out nint ppszObjectID);
    [PreserveSig] int CreateObjectWithPropertiesAndData(nint pValues, out nint ppData, nint pdwOptimalWriteBufferSize, out nint ppszCookie);
    [PreserveSig] int Delete(uint dwOptions, IPortableDevicePropVariantCollection pObjectIDs, nint ppResults);   // ppResults 可以传 0
    [PreserveSig] int GetObjectIDsFromPersistentUniqueIDs(nint pPersistentUniqueIDs, out nint ppObjectIDs);
    [PreserveSig] int Cancel();
    [PreserveSig] int Move(nint pObjectIDs, nint pszDestinationFolderObjectID, nint ppResults);
    [PreserveSig] int Copy(nint pObjectIDs, nint pszDestinationFolderObjectID, nint ppResults);
}

[GeneratedComInterface]
[Guid("10ece955-cf41-4728-bfa0-41eedf1bbf19")]
internal unsafe partial interface IEnumPortableDeviceObjectIDs
{
    /// <summary>pObjIDs：cObjects 个 LPWSTR（调用方用 CoTaskMemFree 释放）。</summary>
    [PreserveSig] int Next(uint cObjects, nint* pObjIDs, uint* pcFetched);
    [PreserveSig] int Skip(uint cObjects);
    [PreserveSig] int Reset();
    [PreserveSig] int Clone(out nint ppEnum);
    [PreserveSig] int Cancel();
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("7f6d695c-03df-4439-a809-59266beee3a6")]
internal unsafe partial interface IPortableDeviceProperties
{
    [PreserveSig] int GetSupportedProperties(string pszObjectID, out nint ppKeys);
    [PreserveSig] int GetPropertyAttributes(string pszObjectID, PropertyKey* key, out nint ppAttributes);
    [PreserveSig] int GetValues(string pszObjectID, IPortableDeviceKeyCollection? pKeys, out IPortableDeviceValues ppValues);
    [PreserveSig] int SetValues(string pszObjectID, nint pValues, out nint ppResults);
    [PreserveSig] int Delete(string pszObjectID, nint pKeys);
    [PreserveSig] int Cancel();
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("fd8878ac-d841-4d17-891c-e6829cdb6934")]
internal unsafe partial interface IPortableDeviceResources
{
    [PreserveSig] int GetSupportedResources(string pszObjectID, out nint ppKeys);
    [PreserveSig] int GetResourceAttributes(string pszObjectID, PropertyKey* key, out nint ppResourceAttributes);
    [PreserveSig] int GetStream(string pszObjectID, PropertyKey* key, uint dwMode, uint* pdwOptimalBufferSize, out nint ppStream);   // 用 WpdNative.Take 包
    [PreserveSig] int Delete(string pszObjectID, nint pKeys);
    [PreserveSig] int Cancel();
    [PreserveSig] int CreateResource(nint pResourceAttributes, out nint ppData, nint pdwOptimalWriteBufferSize, out nint ppszCookie);
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("6848f6f2-3155-4f86-b6f5-263eeeab3143")]
internal unsafe partial interface IPortableDeviceValues
{
    [PreserveSig] int GetCount(uint* pcelt);
    [PreserveSig] int GetAt(uint index, PropertyKey* pKey, void* pValue);
    [PreserveSig] int SetValue(PropertyKey* key, void* pValue);
    [PreserveSig] int GetValue(PropertyKey* key, void* pValue);
    [PreserveSig] int SetStringValue(PropertyKey* key, string value);
    [PreserveSig] int GetStringValue(PropertyKey* key, out nint pValue);
    [PreserveSig] int SetUnsignedIntegerValue(PropertyKey* key, uint value);
    [PreserveSig] int GetUnsignedIntegerValue(PropertyKey* key, uint* pValue);
    [PreserveSig] int SetSignedIntegerValue(PropertyKey* key, int value);
    [PreserveSig] int GetSignedIntegerValue(PropertyKey* key, int* pValue);
    [PreserveSig] int SetUnsignedLargeIntegerValue(PropertyKey* key, ulong value);
    [PreserveSig] int GetUnsignedLargeIntegerValue(PropertyKey* key, ulong* pValue);
    [PreserveSig] int SetSignedLargeIntegerValue(PropertyKey* key, long value);
    [PreserveSig] int GetSignedLargeIntegerValue(PropertyKey* key, long* pValue);
    [PreserveSig] int SetFloatValue(PropertyKey* key, float value);
    [PreserveSig] int GetFloatValue(PropertyKey* key, float* pValue);
    [PreserveSig] int SetErrorValue(PropertyKey* key, int value);
    [PreserveSig] int GetErrorValue(PropertyKey* key, int* pValue);
    [PreserveSig] int SetKeyValue(PropertyKey* key, PropertyKey* value);
    [PreserveSig] int GetKeyValue(PropertyKey* key, PropertyKey* pValue);
    [PreserveSig] int SetBoolValue(PropertyKey* key, int value);
    [PreserveSig] int GetBoolValue(PropertyKey* key, int* pValue);
    [PreserveSig] int SetIUnknownValue(PropertyKey* key, nint pValue);
    [PreserveSig] int GetIUnknownValue(PropertyKey* key, out nint ppValue);
    [PreserveSig] int SetGuidValue(PropertyKey* key, Guid* value);
    [PreserveSig] int GetGuidValue(PropertyKey* key, Guid* pValue);
    [PreserveSig] int SetBufferValue(PropertyKey* key, byte* pValue, uint cbValue);
    [PreserveSig] int GetBufferValue(PropertyKey* key, out nint ppValue, uint* pcbValue);
    [PreserveSig] int SetIPortableDeviceValuesValue(PropertyKey* key, nint pValue);
    [PreserveSig] int GetIPortableDeviceValuesValue(PropertyKey* key, out nint ppValue);
    [PreserveSig] int SetIPortableDevicePropVariantCollectionValue(PropertyKey* key, nint pValue);
    [PreserveSig] int GetIPortableDevicePropVariantCollectionValue(PropertyKey* key, out nint ppValue);
    [PreserveSig] int SetIPortableDeviceKeyCollectionValue(PropertyKey* key, nint pValue);
    [PreserveSig] int GetIPortableDeviceKeyCollectionValue(PropertyKey* key, out nint ppValue);
    [PreserveSig] int SetIPortableDeviceValuesCollectionValue(PropertyKey* key, nint pValue);
    [PreserveSig] int GetIPortableDeviceValuesCollectionValue(PropertyKey* key, out nint ppValue);
    [PreserveSig] int RemoveValue(PropertyKey* key);
    [PreserveSig] int CopyValuesFromPropertyStore(nint pStore);
    [PreserveSig] int CopyValuesToPropertyStore(nint pStore);
    [PreserveSig] int Clear();
}

[GeneratedComInterface]
[Guid("dada2357-e0ad-492e-98db-dd61c53ba353")]
internal unsafe partial interface IPortableDeviceKeyCollection
{
    [PreserveSig] int GetCount(uint* pcElems);
    [PreserveSig] int GetAt(uint dwIndex, PropertyKey* pKey);
    [PreserveSig] int Add(PropertyKey* key);
    [PreserveSig] int Clear();
    [PreserveSig] int RemoveAt(uint dwIndex);
}

[GeneratedComInterface]
[Guid("89b2e422-4f1b-4316-bcef-a44afea83eb3")]
internal unsafe partial interface IPortableDevicePropVariantCollection
{
    [PreserveSig] int GetCount(uint* pcElems);
    [PreserveSig] int GetAt(uint dwIndex, void* pValue);
    [PreserveSig] int Add(void* pValue);
    [PreserveSig] int GetType(ushort* pvt);
    [PreserveSig] int ChangeType(ushort vt);
    [PreserveSig] int Clear();
    [PreserveSig] int RemoveAt(uint dwIndex);
}

[GeneratedComInterface]
[Guid("6e3f2d79-4e07-48c4-8208-d8c2e5af4a99")]
internal unsafe partial interface IPortableDeviceValuesCollection
{
    [PreserveSig] int GetCount(uint* pcElems);
    [PreserveSig] int GetAt(uint dwIndex, out IPortableDeviceValues ppValues);
    [PreserveSig] int Add(IPortableDeviceValues pValues);
    [PreserveSig] int Clear();
    [PreserveSig] int RemoveAt(uint dwIndex);
}

/// <summary>批量读属性：一次 MTP 请求拿一整批对象的属性（逐个 GetValues 在 iPhone 上约 60 ms 一个）。</summary>
[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("482b05c0-4056-44ed-9e0f-5e23b009da93")]
internal unsafe partial interface IPortableDevicePropertiesBulk
{
    [PreserveSig] int QueueGetValuesByObjectList(IPortableDevicePropVariantCollection pObjectIDs, IPortableDeviceKeyCollection? pKeys, IPortableDevicePropertiesBulkCallback pCallback, Guid* pContext);
    [PreserveSig] int QueueGetValuesByObjectFormat(Guid* pguidObjectFormat, string pszParentObjectID, uint dwDepth, IPortableDeviceKeyCollection? pKeys, IPortableDevicePropertiesBulkCallback pCallback, Guid* pContext);
    [PreserveSig] int QueueSetValuesByObjectList(nint pObjectValues, IPortableDevicePropertiesBulkCallback pCallback, Guid* pContext);
    [PreserveSig] int Start(Guid* pContext);
    [PreserveSig] int Cancel(Guid* pContext);
}

[GeneratedComInterface]
[Guid("9deacb80-11e8-40e3-a9f3-f557986a7845")]
internal unsafe partial interface IPortableDevicePropertiesBulkCallback
{
    [PreserveSig] int OnStart(Guid* pContext);
    [PreserveSig] int OnProgress(Guid* pContext, IPortableDeviceValuesCollection pResults);
    [PreserveSig] int OnEnd(Guid* pContext, int hrStatus);
}

/// <summary>ISequentialStream + IStream（只用 Read）。</summary>
[GeneratedComInterface]
[Guid("0000000c-0000-0000-C000-000000000046")]
internal unsafe partial interface IStream
{
    [PreserveSig] int Read(byte* pv, uint cb, uint* pcbRead);
    [PreserveSig] int Write(byte* pv, uint cb, uint* pcbWritten);
    [PreserveSig] int Seek(long dlibMove, uint dwOrigin, ulong* plibNewPosition);
    [PreserveSig] int SetSize(ulong libNewSize);
    [PreserveSig] int CopyTo(nint pstm, ulong cb, ulong* pcbRead, ulong* pcbWritten);
    [PreserveSig] int Commit(uint grfCommitFlags);
    [PreserveSig] int Revert();
    [PreserveSig] int LockRegion(ulong libOffset, ulong cb, uint dwLockType);
    [PreserveSig] int UnlockRegion(ulong libOffset, ulong cb, uint dwLockType);
    [PreserveSig] int Stat(nint pstatstg, uint grfStatFlag);
    [PreserveSig] int Clone(out nint ppstm);
}

internal static partial class WpdNative
{
    public static readonly Guid ClsidPortableDeviceFtm = new("f7c0039a-4762-488a-b4b3-760ef9a1ba9b");
    public static readonly Guid ClsidPortableDeviceValues = new("0c15d503-d017-47ce-9016-7b3f978721cc");
    public static readonly Guid ClsidPortableDeviceKeyCollection = new("de2d022d-2480-43be-97f0-d1fa2cf98f4f");
    public static readonly Guid ClsidPortableDevicePropVariantCollection = new("08a99e2f-6d6d-4b80-af5a-baf2bcbe4cb9");
    public const ushort VtLpwstr = 31;

    /// <summary>
    /// 马上释放 COM 对象（不等 GC）。流和传输对象尤其要及时放：PTP 同一时间只能有一个传输，
    /// 没释放的缩略图流会让下一个文件打开失败（ERROR_BUSY，真机实测）。
    /// </summary>
    /// <remarks>
    /// FinalRelease 只对 UniqueInstance 创建的包装有效；默认封送出来的是缓存的包装，FinalRelease 什么也不做（真机实测：流一直开着）。
    /// 所以要及时释放的对象（流、传输、枚举器）在接口上声明成 nint，用 <see cref="Take{T}"/> 包成独立实例。
    /// </remarks>
    public static void Release(object? o)
    {
        if (o is ComObject c) c.FinalRelease();
    }

    /// <summary>把 COM 接口指针包成独立实例（接管这个引用），用完 <see cref="Release"/> 就真的释放。</summary>
    public static T Take<T>(nint ptr) where T : class
    {
        try
        {
            return (T)s_wrappers.GetOrCreateObjectForComInstance(ptr, CreateObjectFlags.UniqueInstance);
        }
        finally
        {
            Marshal.Release(ptr);
        }
    }

    /// <summary>说明设备已经断开 / 不在了的错误码（其余错误只算这一个文件失败）。</summary>
    public static bool IsDisconnect(int hr) => (uint)hr is
        0x8007048F   // ERROR_DEVICE_NOT_CONNECTED
        or 0x800701B1   // ERROR_NO_SUCH_DEVICE
        or 0x80070015   // ERROR_NOT_READY
        or 0x8007001F   // ERROR_GEN_FAILURE
        or 0x80070490   // ERROR_NOT_FOUND（iPhone 点「允许」后断开重连时）
        or 0x80070079   // ERROR_SEM_TIMEOUT
        or 0x800705B4   // ERROR_TIMEOUT
        or 0x800703E3   // ERROR_OPERATION_ABORTED
        or 0x80042003   // E_WPD_DEVICE_NOT_OPEN
        or 0x80010108   // RPC_E_DISCONNECTED
        or 0x800706BA   // RPC_S_SERVER_UNAVAILABLE
        or 0x800706BE   // RPC_S_CALL_FAILED
        or 0x80010012;  // RPC_E_SERVER_DIED_DNE

    private const uint ClsctxInprocServer = 0x1;
    public const uint GenericRead = 0x80000000;
    public const uint GenericWrite = 0x40000000;
    public const uint StgmRead = 0;
    public const ushort VtDate = 7;

    private static readonly StrategyBasedComWrappers s_wrappers = new();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

    [LibraryImport("ole32.dll")]
    public static unsafe partial int PropVariantClear(void* pvar);

    public static T Create<T>(Guid clsid) where T : class
    {
        var iid = typeof(T).GUID;
        Marshal.ThrowExceptionForHR(CoCreateInstance(clsid, 0, ClsctxInprocServer, iid, out var ptr));
        try
        {
            return (T)s_wrappers.GetOrCreateObjectForComInstance(ptr, CreateObjectFlags.None);
        }
        finally
        {
            Marshal.Release(ptr);
        }
    }

    /// <summary>取出 COM 分配的字符串并释放。</summary>
    public static string? TakeString(nint p)
    {
        if (p == 0) return null;
        try { return Marshal.PtrToStringUni(p); }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    public static void Check(int hr, string what)
    {
        if (hr < 0) throw new WpdException(hr, what);
    }
}

/// <summary>WPD 调用失败（HResult 是原始错误码）。</summary>
internal sealed class WpdException(int hr, string what) : System.IO.IOException(L($"{what} 失败 (0x{hr:X8})"), hr);
