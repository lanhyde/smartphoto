using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core;
using SmartPhoto.Core.Import;
using SmartPhoto.Import.Wpd;
using Windows.Devices.Enumeration;
using Windows.Devices.Portable;

namespace SmartPhoto.Import;

/// <summary>
/// 直接用 WPD（Windows Portable Devices）COM 接口读手机。
///
/// 为什么不用 Windows.Devices.Portable.StorageDevice（第 2 步用的）：它走资源管理器的外壳，
/// 设备断开或不响应时，Windows 会在我们的进程里给每个失败的文件弹一个
/// 「The device has either stopped responding or has been disconnected.」对话框，无法关闭，取消也停不下来；
/// iPhone 锁屏时调用会一直挂着。WPD 本身没有界面：失败就是返回错误码，IPortableDevice::Cancel 能打断正在进行的调用。
///
/// 看门狗：列表、复制、缩略图进行中，超过 <see cref="StallTimeout"/> 没有任何进展（iPhone 锁屏后 MTP 不再应答），
/// 就 Cancel 并标记为不响应。
/// </summary>
public sealed partial class WpdDeviceSource : IDeviceSource, IDisposable
{
    /// <summary>多久没有进展算「没有响应」。</summary>
    public static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(15);

    private readonly string _interfaceId;
    private readonly object _openLock = new();
    private IPortableDevice? _device;
    private IPortableDeviceContent? _content;
    private IPortableDeviceProperties? _properties;
    private IPortableDeviceKeyCollection? _keys;
    private readonly ConcurrentDictionary<string, string> _objectIds = new();   // DeviceItem.Key → WPD 对象 ID
    private long _lastActivity;

    private WpdDeviceSource(string interfaceId, string deviceId, string displayName)
    {
        _interfaceId = interfaceId;
        DeviceId = deviceId;
        DisplayName = displayName;
    }

    public string DeviceId { get; }
    public string DisplayName { get; }

    /// <summary>设备接口 ID（也是 WPD 的 PnP 设备 ID）。</summary>
    public string InterfaceId => _interfaceId;

    /// <summary>
    /// 苹果设备（iPhone / iPad）：接口 ID 里的 USB 厂商号是 05AC（「\\?\usb#vid_05ac&amp;pid_…」）。
    /// 改过名字的 iPhone 名字里不一定有「iPhone」，所以先看厂商号，名字只是兜底。
    /// </summary>
    public bool IsApple =>
        _interfaceId.Contains("vid_05ac", StringComparison.OrdinalIgnoreCase)
        || DisplayName.Contains("iPhone", StringComparison.OrdinalIgnoreCase)
        || DisplayName.Contains("iPad", StringComparison.OrdinalIgnoreCase);

    // ---------------- 找设备（DeviceInformation，不走外壳） ----------------

    /// <summary>DeviceWatcher / FindAllAsync 用的选择器：所有 WPD 存储设备（手机、相机）。</summary>
    public static string DeviceSelector => StorageDevice.GetDeviceSelector();

    private const string ContainerIdKey = "System.Devices.ContainerId";

    public static async Task<IReadOnlyList<WpdDeviceSource>> FindAllAsync()
    {
        var infos = await DeviceInformation.FindAllAsync(DeviceSelector, [ContainerIdKey]);
        return infos.Select(FromInformation).ToList();
    }

    public static WpdDeviceSource FromInformation(DeviceInformation info)
    {
        // 设备接口 ID 里带着 USB 口的位置，换个口就变；ContainerId 是这台物理设备的，插哪个口都一样
        var stable = info.Properties.TryGetValue(ContainerIdKey, out var c) && c is Guid g && g != Guid.Empty
            ? g.ToString("D")
            : info.Id;
        return new WpdDeviceSource(info.Id, stable, string.IsNullOrWhiteSpace(info.Name) ? L("设备") : info.Name);
    }

    // ---------------- 断开 / 不响应 ----------------

    /// <summary>设备已断开或不再响应：这个对象上的调用都直接失败。</summary>
    public bool IsGone { get; private set; }

    /// <summary>不响应（而不是被拔掉）：多半是 iPhone 锁屏了。</summary>
    public bool IsUnresponsive { get; private set; }

    public void MarkGone(string reason)
    {
        if (IsGone) return;
        IsGone = true;
        ImportLog.Write(L($"设备已标记为断开连接：{DisplayName} ({reason})"));
        try { _device?.Cancel(); } catch (Exception) { }
    }

    private void ThrowIfGone()
    {
        if (IsGone) throw new DeviceGoneException(DisplayName, IsUnresponsive);
    }

    private void Touch() => Interlocked.Exchange(ref _lastActivity, Environment.TickCount64);

    /// <summary>
    /// 在后台线程上做一段会多次调用设备的工作，同时盯着进展（每次设备调用后 <see cref="Touch"/>）：
    /// 超时没有进展、或者取消时，调 IPortableDevice::Cancel 打断，并立即返回（不等卡住的调用）。
    /// </summary>
    private async Task<T> GuardAsync<T>(Func<T> work, CancellationToken ct)
    {
        ThrowIfGone();
        Touch();
        var task = Task.Run(() =>
        {
            EnsureOpen();
            return work();
        });
        while (true)
        {
            var finished = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None));
            if (finished == task)
            {
                try
                {
                    return await task;
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not DeviceGoneException && WpdNative.IsDisconnect(ex.HResult))
                {
                    // 只有「设备不在了」的错误码才标记断开；别的错误（比如某个文件打不开）只算这一个失败
                    MarkGone(ImportLog.Describe(ex));
                    throw;
                }
            }
            if (ct.IsCancellationRequested)
            {
                try { _device?.Cancel(); } catch (Exception) { }
                Abandon(task);
                throw new OperationCanceledException(ct);
            }
            if (IsGone || Environment.TickCount64 - Interlocked.Read(ref _lastActivity) > StallTimeout.TotalMilliseconds)
            {
                if (!IsGone)
                {
                    IsUnresponsive = true;
                    MarkGone(L($"{StallTimeout.TotalSeconds:F0} 秒内无响应"));
                }
                Abandon(task);
                throw new DeviceGoneException(DisplayName, IsUnresponsive);
            }
        }
    }

    /// <summary>不再等它，但要观察它的异常（否则会记成未观察的 Task 异常）。</summary>
    private static void Abandon(Task task) => task.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);

    // ---------------- 打开 ----------------

    private void EnsureOpen()
    {
        lock (_openLock)
        {
            ThrowIfGone();
            if (_device is not null) return;
            var device = OpenDevice(WpdNative.GenericRead);
            Touch();
            WpdNative.Check(device.Content(out var content), "Content");
            WpdNative.Check(content.Properties(out var props), "Properties");
            var keys = WpdNative.Create<IPortableDeviceKeyCollection>(WpdNative.ClsidPortableDeviceKeyCollection);
            unsafe
            {
                foreach (var key in new[] { WpdKeys.ObjectId, WpdKeys.ObjectName, WpdKeys.ObjectOriginalFileName, WpdKeys.ObjectContentType,
                                            WpdKeys.ObjectSize, WpdKeys.ObjectDateModified, WpdKeys.ObjectIsHidden, WpdKeys.ObjectCanDelete })
                {
                    var k = key;
                    keys.Add(&k);
                }
            }
            _device = device;
            _content = content;
            _properties = props;
            _keys = keys;
        }
    }

    /// <summary>打开一个新连接。读用 GENERIC_READ；删除另开一个读写连接（只在删除时用，平时不要写权限）。</summary>
    private unsafe IPortableDevice OpenDevice(uint access)
    {
        var device = WpdNative.Create<IPortableDevice>(WpdNative.ClsidPortableDeviceFtm);
        var client = WpdNative.Create<IPortableDeviceValues>(WpdNative.ClsidPortableDeviceValues);
        var k = WpdKeys.ClientName; client.SetStringValue(&k, "SmartPhoto");
        k = WpdKeys.ClientMajorVersion; client.SetUnsignedIntegerValue(&k, 1);
        k = WpdKeys.ClientMinorVersion; client.SetUnsignedIntegerValue(&k, 0);
        k = WpdKeys.ClientRevision; client.SetUnsignedIntegerValue(&k, 0);
        k = WpdKeys.ClientDesiredAccess; client.SetUnsignedIntegerValue(&k, access);
        WpdNative.Check(device.Open(_interfaceId, client), L("打开设备"));
        return device;
    }

    public void Dispose()
    {
        lock (_openLock)
        {
            try { _device?.Close(); } catch (Exception) { }
            _device = null;
            _content = null;
            _properties = null;
            _bulk = null;
        }
    }

    // ---------------- 对象 ----------------

    private sealed record WpdObject(string Id, string Name, bool IsFolder, bool IsHidden, long Size, DateTime? Modified, bool? CanDelete);

    /// <summary>列出一个对象下的子对象 ID。</summary>
    private unsafe List<string> Children(string parentId)
    {
        WpdNative.Check(_content!.EnumObjects(0, parentId, null, out var pe), L("列出对象"));
        var e = WpdNative.Take<IEnumPortableDeviceObjectIDs>(pe);
        try
        {
            return ChildIds(e);
        }
        finally
        {
            WpdNative.Release(e);
        }
    }

    private unsafe List<string> ChildIds(IEnumPortableDeviceObjectIDs e)
    {
        var ids = new List<string>();
        const int batch = 64;
        var buf = stackalloc nint[batch];
        while (true)
        {
            ThrowIfGone();
            uint fetched = 0;
            int hr = e.Next(batch, buf, &fetched);
            Touch();
            for (int i = 0; i < fetched; i++)
                if (WpdNative.TakeString(buf[i]) is { } id) ids.Add(id);
            if (hr < 0) WpdNative.Check(hr, L("列出对象"));
            if (hr != 0 || fetched == 0) break;   // S_FALSE：没有更多了
        }
        return ids;
    }

    private WpdObject ReadObject(string id)
    {
        ThrowIfGone();
        WpdNative.Check(_properties!.GetValues(id, _keys, out var v), L("读取属性"));
        Touch();
        try
        {
            return Parse(v, id);
        }
        finally
        {
            WpdNative.Release(v);
        }
    }

    // ---------------- 批量读属性 ----------------

    private IPortableDevicePropertiesBulk? _bulk;
    private bool _bulkUnsupported;

    /// <summary>读一批对象的属性：优先批量（一次请求），设备不支持就逐个读。顺序不保证。</summary>
    private List<WpdObject> ReadObjects(List<string> ids)
    {
        if (ids.Count == 0) return [];
        if (!_bulkUnsupported)
        {
            try
            {
                return ReadObjectsBulk(ids);
            }
            catch (WpdException ex) when (!WpdNative.IsDisconnect(ex.HResult))
            {
                _bulkUnsupported = true;
                ImportLog.Write(L($"无法批量读取属性，改为逐个读取：{ImportLog.Describe(ex)}"));
            }
            catch (InvalidCastException)
            {
                _bulkUnsupported = true;
                ImportLog.Write(L("设备不支持批量读取属性，改为逐个读取"));
            }
        }
        var list = new List<WpdObject>(ids.Count);
        foreach (var id in ids) list.Add(ReadObject(id));
        return list;
    }

    private unsafe List<WpdObject> ReadObjectsBulk(List<string> ids)
    {
        ThrowIfGone();
        _bulk ??= (IPortableDevicePropertiesBulk)_properties!;   // QueryInterface；不支持时 InvalidCastException
        var col = WpdNative.Create<IPortableDevicePropVariantCollection>(WpdNative.ClsidPortableDevicePropVariantCollection);
        try
        {
            var pv = stackalloc byte[24];
            foreach (var id in ids)
            {
                new Span<byte>(pv, 24).Clear();
                *(ushort*)pv = WpdNative.VtLpwstr;
                var str = System.Runtime.InteropServices.Marshal.StringToCoTaskMemUni(id);
                *(nint*)(pv + 8) = str;
                try { WpdNative.Check(col.Add(pv), L("批量读取属性")); }   // Add 会复制一份
                finally { System.Runtime.InteropServices.Marshal.FreeCoTaskMem(str); }
            }

            var callback = new BulkCallback(this);
            Guid context;
            WpdNative.Check(_bulk.QueueGetValuesByObjectList(col, _keys, callback, &context), L("批量读取属性"));
            WpdNative.Check(_bulk.Start(&context), L("批量读取属性"));
            Touch();
            while (!callback.Done.Wait(500))
            {
                if (IsGone)
                {
                    try { _bulk.Cancel(&context); } catch (Exception) { }
                    ThrowIfGone();
                }
            }
            if (callback.Status < 0) WpdNative.Check(callback.Status, L("批量读取属性"));
            return callback.Results;
        }
        finally
        {
            WpdNative.Release(col);
        }
    }

    [System.Runtime.InteropServices.Marshalling.GeneratedComClass]
    private sealed unsafe partial class BulkCallback(WpdDeviceSource owner) : IPortableDevicePropertiesBulkCallback
    {
        public readonly ManualResetEventSlim Done = new();
        public readonly List<WpdObject> Results = new();
        public int Status;

        public int OnStart(Guid* pContext) => 0;

        public int OnProgress(Guid* pContext, IPortableDeviceValuesCollection pResults)
        {
            owner.Touch();
            try
            {
                uint count = 0;
                pResults.GetCount(&count);
                for (uint i = 0; i < count; i++)
                {
                    if (pResults.GetAt(i, out var v) < 0) continue;
                    try
                    {
                        PropertyKey k = WpdKeys.ObjectId;
                        if (v.GetStringValue(&k, out var pid) < 0) continue;
                        var id = WpdNative.TakeString(pid);
                        if (id is null) continue;
                        lock (Results) Results.Add(Parse(v, id));
                    }
                    finally
                    {
                        WpdNative.Release(v);
                    }
                }
            }
            catch (Exception) { }
            finally
            {
                WpdNative.Release(pResults);
            }
            return 0;
        }

        public int OnEnd(Guid* pContext, int hrStatus)
        {
            Status = hrStatus;
            Done.Set();
            return 0;
        }
    }

    private static unsafe WpdObject Parse(IPortableDeviceValues v, string id)
    {
        string? name = null, original = null;
        PropertyKey k = WpdKeys.ObjectOriginalFileName;
        if (v.GetStringValue(&k, out var p1) >= 0) original = WpdNative.TakeString(p1);
        k = WpdKeys.ObjectName;
        if (v.GetStringValue(&k, out var p2) >= 0) name = WpdNative.TakeString(p2);

        Guid type = default;
        k = WpdKeys.ObjectContentType;
        v.GetGuidValue(&k, &type);
        bool folder = type == WpdKeys.ContentTypeFolder || type == WpdKeys.ContentTypeFunctionalObject;

        int hidden = 0;
        k = WpdKeys.ObjectIsHidden;
        v.GetBoolValue(&k, &hidden);

        ulong size = 0;
        k = WpdKeys.ObjectSize;
        v.GetUnsignedLargeIntegerValue(&k, &size);

        DateTime? modified = null;
        var pv = stackalloc byte[24];   // PROPVARIANT（x64 上 24 字节）
        new Span<byte>(pv, 24).Clear();
        k = WpdKeys.ObjectDateModified;
        if (v.GetValue(&k, pv) >= 0)
        {
            if (*(ushort*)pv == WpdNative.VtDate)
            {
                try { modified = DateTime.FromOADate(*(double*)(pv + 8)); } catch (ArgumentException) { }
            }
            WpdNative.PropVariantClear(pv);
        }

        // iPhone 不报这个属性（0x80070490）：算「不知道」，删的时候看结果
        int canDelete = 0;
        k = WpdKeys.ObjectCanDelete;
        bool? canDel = v.GetBoolValue(&k, &canDelete) >= 0 ? canDelete != 0 : null;

        return new WpdObject(id, original ?? name ?? id, folder, hidden != 0, (long)size, modified, canDel);
    }

    // ---------------- IDeviceSource ----------------

    /// <summary>
    /// 设备有没有可以读的存储。iPhone 锁屏或者还没在手机上点「允许」时，存储（Internal Storage）在但里面是空的；
    /// Android 在「仅充电」模式时连存储都没有。
    /// </summary>
    public Task<bool> HasAccessibleStorageAsync(CancellationToken ct = default) => GuardAsync(() =>
    {
        foreach (var storage in Children(WpdKeys.DeviceObjectId))
            if (Children(storage).Count > 0) return true;
        return false;
    }, ct);

    public Task<IReadOnlyList<DeviceItem>> ListItemsAsync(IProgress<int>? progress, CancellationToken ct) =>
        ListItemsAsync(progress, null, ct);

    /// <param name="folderDone">每读完一个文件夹调一次（后台线程），导入页边列边显示。实况照片只在同一文件夹里配对，所以按文件夹给是完整的。</param>
    public Task<IReadOnlyList<DeviceItem>> ListItemsAsync(IProgress<int>? progress, Action<IReadOnlyList<DeviceItem>>? folderDone, CancellationToken ct) =>
        GuardAsync<IReadOnlyList<DeviceItem>>(() =>
        {
            _objectIds.Clear();
            // 一遍走完：每个文件夹列出子对象、批量读属性，文件马上交出去，子文件夹按名字倒序（最新的月份先）接着读。
            // iPhone 是「Internal Storage/202512_a」一层；Android 有 DCIM/Camera 等
            var all = new List<DeviceItem>();
            foreach (var storageId in Children(WpdKeys.DeviceObjectId))
            {
                var storage = ReadObject(storageId);
                Walk(storage.Id, storage.Name, 0, all, progress, folderDone, ct);
            }
            return all;
        }, ct);

    private void Walk(string folderId, string path, int depth, List<DeviceItem> all,
                      IProgress<int>? progress, Action<IReadOnlyList<DeviceItem>>? folderDone, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var objects = ReadObjects(Children(folderId));
        var items = new List<DeviceItem>();
        var subfolders = new List<WpdObject>();
        foreach (var o in objects)
        {
            if (o.IsHidden) continue;
            if (o.IsFolder)
            {
                if (o.Name.StartsWith('.')) continue;
                if (depth == 0 && string.Equals(o.Name, "Android", StringComparison.OrdinalIgnoreCase)) continue;   // 应用数据
                subfolders.Add(o);
                continue;
            }
            if (!SupportedFormats.TryGetFormat(o.Name, out _)) continue;   // .AAE 等
            var item = new DeviceItem(DeviceItem.MakeKey(path, o.Name, o.Size), path, o.Name, o.Size,
                TakenAt: null, Modified: o.Modified ?? DateTime.MinValue);
            _objectIds[item.Key] = o.Id;
            if (o.CanDelete != false) SupportsDelete = true;
            items.Add(item);
        }
        if (items.Count > 0)
        {
            all.AddRange(items);
            progress?.Report(all.Count);
            folderDone?.Invoke(items);
        }
        if (depth >= 6) return;
        subfolders.Sort((a, b) => string.CompareOrdinal(b.Name, a.Name));
        foreach (var f in subfolders)
            Walk(f.Id, path + "/" + f.Name, depth + 1, all, progress, folderDone, ct);
    }

    /// <summary>设备允许删除列出来的文件（WPD_OBJECT_CAN_DELETE 不是 false；iPhone 不报这个属性，也算可以）：列完以后才准。不允许时导入页不显示「导入后删除」。</summary>
    public bool SupportsDelete { get; private set; }

    /// <summary>
    /// 从设备上删除这些文件（导入后删除）。另开一个读写连接，逐个删，返回删掉的个数和第一个错误。
    /// 只应该传「已经完整复制到电脑上」的文件：这一层不再检查。
    /// </summary>
    public Task<(int Deleted, string? FirstError)> DeleteAsync(IReadOnlyList<DeviceItem> items, CancellationToken ct) => GuardAsync(() =>
    {
        int deleted = 0;
        string? firstError = null;
        var device = OpenDevice(WpdNative.GenericRead | WpdNative.GenericWrite);
        try
        {
            WpdNative.Check(device.Content(out var content), "Content");
            foreach (var item in items)
            {
                if (ct.IsCancellationRequested || IsGone) break;
                int hr = DeleteOne(content, ObjectIdOf(item));
                Touch();
                if (hr >= 0)
                {
                    deleted++;
                    _objectIds.TryRemove(item.Key, out _);
                }
                else
                {
                    firstError ??= L($"{item.Name}：0x{hr:X8}");
                    ImportLog.Write(L($"删除失败：{item.Folder}/{item.Name} 0x{hr:X8}"));
                    if (WpdNative.IsDisconnect(hr)) break;
                }
            }
        }
        finally
        {
            try { device.Close(); } catch (Exception) { }
        }
        ImportLog.Write(L($"从 {DisplayName} 删除 {deleted} / {items.Count} 个文件"));
        return (deleted, firstError);
    }, ct);

    private static unsafe int DeleteOne(IPortableDeviceContent content, string objectId)
    {
        var col = WpdNative.Create<IPortableDevicePropVariantCollection>(WpdNative.ClsidPortableDevicePropVariantCollection);
        try
        {
            var pv = stackalloc byte[24];
            new Span<byte>(pv, 24).Clear();
            *(ushort*)pv = WpdNative.VtLpwstr;
            var str = System.Runtime.InteropServices.Marshal.StringToCoTaskMemUni(objectId);
            *(nint*)(pv + 8) = str;
            try { WpdNative.Check(col.Add(pv), L("删除")); }
            finally { System.Runtime.InteropServices.Marshal.FreeCoTaskMem(str); }
            return content.Delete(0, col, 0);   // PORTABLE_DEVICE_DELETE_NO_RECURSION
        }
        finally
        {
            WpdNative.Release(col);
        }
    }

    /// <summary>复制到 <paramref name="destinationPath"/>，文件修改时间设成设备上的时间（和拍摄时间一致）。</summary>
    public Task CopyToAsync(DeviceItem item, string destinationPath, CancellationToken ct) => GuardAsync(() =>
    {
        ReadResource(ObjectIdOf(item), WpdKeys.ResourceDefault, destinationPath, ct);
        if (item.Modified > DateTime.MinValue)
        {
            try { File.SetLastWriteTime(destinationPath, item.Modified); } catch (Exception) { }
        }
        return true;
    }, ct);

    /// <summary>设备上的缩略图（MTP 里存好的小 JPEG），拿不到返回 null。</summary>
    public async Task<byte[]?> GetThumbnailAsync(DeviceItem item, CancellationToken ct)
    {
        if (IsGone || !_objectIds.ContainsKey(item.Key)) return null;
        try
        {
            return await GuardAsync(() =>
            {
                using var ms = new MemoryStream();
                if (!TryReadResource(ObjectIdOf(item), WpdKeys.ResourceThumbnail, ms, ct)) return null;
                return ms.Length > 0 ? ms.ToArray() : null;
            }, ct);
        }
        catch (DeviceGoneException) { return null; }
        catch (OperationCanceledException) { return null; }
        catch (Exception) { return null; }
    }

    /// <summary>这个文件还在设备上（列出来过、没被 <see cref="DeleteAsync"/> 删掉）。</summary>
    public bool HasObject(DeviceItem item) => _objectIds.ContainsKey(item.Key);

    private string ObjectIdOf(DeviceItem item) =>
        _objectIds.TryGetValue(item.Key, out var id) ? id : throw new InvalidOperationException(L($"{item.Name} 并非从此设备列出"));

    private void ReadResource(string objectId, PropertyKey key, string path, CancellationToken ct)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        if (!TryReadResource(objectId, key, fs, ct))
            throw new IOException(L("设备未提供文件内容"));
    }

    /// <summary>读一个资源（文件内容 / 缩略图）写到 <paramref name="into"/>。资源不存在返回 false；读到一半出错抛异常。</summary>
    private unsafe bool TryReadResource(string objectId, PropertyKey key, Stream into, CancellationToken ct)
    {
        ThrowIfGone();
        WpdNative.Check(_content!.Transfer(out var pr), "Transfer");
        var resources = WpdNative.Take<IPortableDeviceResources>(pr);
        IStream? stream = null;
        try
        {
            uint optimal = 256 * 1024;
            int hr;
            while (true)
            {
                hr = resources.GetStream(objectId, &key, WpdNative.StgmRead, &optimal, out var ps);
                if (hr >= 0 && ps != 0) stream = WpdNative.Take<IStream>(ps);
                // ERROR_BUSY：iPhone 锁屏时，列表还能从驱动的缓存里拿到，但读文件一律回「设备忙」（PTP Device_Busy，真机实测）。
                // 一直重试、不算进展：解锁就接着读；一直不解锁，看门狗 15 秒后报「没有响应」
                if ((uint)hr != 0x800700AA) break;
                ThrowIfGone();
                ct.ThrowIfCancellationRequested();
                Thread.Sleep(500);
            }
            Touch();
            if (hr < 0 || stream is null)
            {
                if (key.FmtId == WpdKeys.ResourceThumbnail.FmtId) return false;   // 没有缩略图很常见
                WpdNative.Check(hr, L("打开文件"));
            }
            return CopyStream(stream!, optimal, into, ct);
        }
        finally
        {
            WpdNative.Release(stream);
            WpdNative.Release(resources);
        }
    }

    private unsafe bool CopyStream(IStream stream, uint optimal, Stream into, CancellationToken ct)
    {
        int hr;
        var buffer = new byte[Math.Clamp(optimal, 64 * 1024u, 1024 * 1024u)];
        fixed (byte* p = buffer)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                ThrowIfGone();
                uint read = 0;
                hr = stream.Read(p, (uint)buffer.Length, &read);
                Touch();
                if (hr < 0) WpdNative.Check(hr, L("读取文件"));
                if (read == 0) break;
                into.Write(buffer, 0, (int)read);
            }
        }
        return true;
    }
}

/// <summary>设备已经断开或不再响应（见 <see cref="WpdDeviceSource.IsGone"/>）。</summary>
public sealed class DeviceGoneException(string device, bool unresponsive = false)
    : IOException(unresponsive ? L($"「{device}」无响应（手机可能已锁屏）") : L($"「{device}」已断开连接"))
{
    public bool Unresponsive { get; } = unresponsive;
}
