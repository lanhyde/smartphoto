using System.Collections.Generic;
using SmartPhoto.Core;

namespace SmartPhoto.Controls.Timeline;

/// <summary>
/// 缩略图 JPEG 字节的 LRU 内存缓存，按总字节数限额。只在 UI 线程上用，不加锁。
/// 存的是压缩后的字节（每张二三十 KB），比存解码后的位图省 10 倍以上内存。
/// </summary>
internal sealed class ThumbnailMemoryCache(long budgetBytes)
{
    private readonly Dictionary<ThumbnailKey, LinkedListNode<(ThumbnailKey Key, byte[] Data)>> _map = new();
    private readonly LinkedList<(ThumbnailKey Key, byte[] Data)> _lru = new();
    private long _total;

    public byte[]? TryGet(in ThumbnailKey key)
    {
        if (!_map.TryGetValue(key, out var node)) return null;
        _lru.Remove(node);
        _lru.AddFirst(node);
        return node.Value.Data;
    }

    public void Add(in ThumbnailKey key, byte[] data)
    {
        if (_map.TryGetValue(key, out var existing))
        {
            _total -= existing.Value.Data.Length;
            _lru.Remove(existing);
        }
        var node = _lru.AddFirst((key, data));
        _map[key] = node;
        _total += data.Length;

        while (_total > budgetBytes && _lru.Last is { } last)
        {
            _lru.RemoveLast();
            _map.Remove(last.Value.Key);
            _total -= last.Value.Data.Length;
        }
    }

    public void Clear()
    {
        _map.Clear();
        _lru.Clear();
        _total = 0;
    }
}
