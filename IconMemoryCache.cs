using System;
using System.Collections.Generic;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

// Cost is the estimated decoded pixel buffer. WPF controls may still hold their
// current images after eviction. Neither disk access nor decoding takes this lock.
sealed class IconMemoryCache(long maxBytes, int maxItems)
{
    sealed record Entry(string Key, ImageSource? Image, long Cost, long Created);
    readonly Dictionary<string, LinkedListNode<Entry>> index = new(StringComparer.OrdinalIgnoreCase);
    readonly LinkedList<Entry> recency = new();
    long bytes;

    internal (long Bytes, int Count) Size
    {
        get { lock (index) return (bytes, index.Count); }
    }

    internal bool TryGet(string key, out ImageSource? image)
    {
        lock (index)
        {
            image = null;
            if (!index.TryGetValue(key, out var node)) return false;
            if (node.Value.Image is null && Environment.TickCount64 - node.Value.Created > 15000)
            {
                Remove(node);
                return false;
            }
            recency.Remove(node);
            recency.AddFirst(node);
            image = node.Value.Image;
            return true;
        }
    }

    internal void Remember(string key, ImageSource? source)
    {
        if (source is { IsFrozen: false }) return;
        long cost = source is BitmapSource bitmap
            ? (long)bitmap.PixelWidth * bitmap.PixelHeight * Math.Max(4, (bitmap.Format.BitsPerPixel + 7) / 8)
            : 0;
        if (cost > maxBytes) return;
        lock (index)
        {
            if (index.TryGetValue(key, out var previous))
            {
                if (previous.Value.Image is not null && source is null) return;
                Remove(previous);
            }
            index.Add(key, recency.AddFirst(new Entry(key, source, cost, Environment.TickCount64)));
            bytes += cost;
            while ((bytes > maxBytes || index.Count > maxItems) && recency.Last is { } oldest)
                Remove(oldest);
        }
    }

    void Remove(LinkedListNode<Entry> node)
    {
        recency.Remove(node);
        index.Remove(node.Value.Key);
        bytes -= node.Value.Cost;
    }
}
