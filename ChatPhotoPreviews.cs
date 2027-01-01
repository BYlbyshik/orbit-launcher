using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Orbit;

sealed class ChatPhotoPreviews(ScrollViewer viewport, CancellationToken token, Func<bool>? active = null)
{
    const int CacheLimit = 12;
    const int ConcurrentLimit = 2;
    readonly Dictionary<Guid, (string Path, Image View)> slots = new();
    readonly Dictionary<Guid, BitmapSource> cache = new();
    readonly HashSet<Guid> loading = new();
    readonly HashSet<Guid> failed = new();
    bool refreshQueued;

    internal void Reset() => slots.Clear();

    internal void Retain(IEnumerable<ChatAttachment> attachments)
    {
        RetainIds(attachments.Select(row => row.Id));
    }

    internal void RetainIds(IEnumerable<Guid> ids)
    {
        var kept = ids.ToHashSet();
        foreach (var id in slots.Keys.Where(id => !kept.Contains(id)).ToArray()) slots.Remove(id);
        foreach (var id in cache.Keys.Where(id => !kept.Contains(id)).ToArray()) cache.Remove(id);
        failed.RemoveWhere(id => !kept.Contains(id));
    }

    internal Image Add(ChatAttachment photo)
    {
        var view = new Image { Width = 245, Height = 145, Stretch = Stretch.Uniform };
        slots[photo.Id] = (photo.Path!, view);
        view.Loaded += (_, _) => Refresh();
        return view;
    }

    internal void Refresh()
    {
        // A newly rendered album raises Loaded for every image plus ScrollChanged
        // for its container. Walk the final layout once, after those events settle.
        if (refreshQueued || slots.Count == 0 || token.IsCancellationRequested ||
            viewport.Dispatcher.HasShutdownStarted) return;
        refreshQueued = true;
        viewport.Dispatcher.BeginInvoke(DispatcherPriority.Background, RefreshVisible);
    }

    void RefreshVisible()
    {
        refreshQueued = false;
        if (token.IsCancellationRequested || !viewport.IsVisible ||
            viewport.ViewportHeight <= 0 || active?.Invoke() == false) return;
        foreach (var (id, (path, view)) in slots)
        {
            if (!view.IsLoaded || !view.IsVisible || !viewport.IsAncestorOf(view)) continue;
            // An unpopulated Image renders at 0×0 even though WPF reserves its fixed layout slot.
            // Use the slot for visibility before decoding and after virtualizing a thumbnail.
            if (VisualTreeHelper.GetParent(view) is not UIElement parent) continue;
            Rect slot = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot(view);
            if (slot.IsEmpty) continue;
            double top = parent.TranslatePoint(slot.TopLeft, viewport).Y;
            bool visible = top < viewport.ActualHeight && top + Math.Max(slot.Height, view.Height) > 0;
            if (!visible)
            {
                view.Source = null;
                continue;
            }
            if (view.Source is not null) continue;
            if (cache.TryGetValue(id, out var saved)) view.Source = saved;
            else if (loading.Count < ConcurrentLimit && !failed.Contains(id) && loading.Add(id))
                _ = Load(id, path);
        }
    }

    async Task Load(Guid id, string path)
    {
        try
        {
            var thumbnail = await Task.Run(() => ChatPhoto.LoadPreview(path), token);
            if (!token.IsCancellationRequested && slots.ContainsKey(id))
            {
                if (cache.Count == CacheLimit) cache.Remove(cache.Keys.First());
                cache[id] = thumbnail;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            NotSupportedException or FormatException or ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            if (slots.ContainsKey(id)) failed.Add(id);
        }
        finally
        {
            loading.Remove(id);
            if (!token.IsCancellationRequested) Refresh();
        }
    }
}
