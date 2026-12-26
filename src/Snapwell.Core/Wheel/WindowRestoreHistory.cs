using Snapwell.Core.Geometry;

namespace Snapwell.Core.Wheel;

/// <summary>スナップ前の見た目の矩形と、最大化していたかどうか。</summary>
public readonly record struct RestoreEntry(PixelRect Bounds, bool WasMaximized);

/// <summary>ウィンドウごとのスナップ前の状態。移動は複数のスレッドから要求されるので、内部で直列化する。</summary>
public sealed class WindowRestoreHistory
{
    /// <summary>保持する件数の上限。超えたら最も古い記録を捨てる。</summary>
    public const int Capacity = 64;

    private readonly object _gate = new();
    private readonly LinkedList<Record> _order = new();
    private readonly Dictionary<nint, LinkedListNode<Record>> _records = [];

    private sealed record Record(nint Handle, RestoreEntry Entry, PixelRect? Landed);

    /// <summary>移動の前の状態を残す。直前の着地先にある場合は、最初の記録を保つ。</summary>
    public void RecordBeforeMove(nint handle, PixelRect currentVisual, bool wasMaximized)
    {
        lock (_gate)
        {
            if (_records.TryGetValue(handle, out var node))
            {
                if (node.Value.Landed == currentVisual)
                {
                    return;
                }

                _order.Remove(node);
            }
            else if (_records.Count >= Capacity)
            {
                _records.Remove(_order.First!.Value.Handle);
                _order.RemoveFirst();
            }

            _records[handle] = _order.AddLast(new Record(handle, new(currentVisual, wasMaximized), null));
        }
    }

    /// <summary>記録のあるウィンドウの着地先を残す。</summary>
    public void RecordLanded(nint handle, PixelRect targetRect)
    {
        lock (_gate)
        {
            if (_records.TryGetValue(handle, out var node))
            {
                node.Value = node.Value with { Landed = targetRect };
            }
        }
    }

    /// <summary>記録を取り出して消す。</summary>
    public bool TryPopRestore(nint handle, out RestoreEntry entry)
    {
        lock (_gate)
        {
            var found = TryPeek(handle, out entry);
            Remove(handle);
            return found;
        }
    }

    /// <summary>記録を消さずに返す。</summary>
    public bool TryPeek(nint handle, out RestoreEntry entry)
    {
        lock (_gate)
        {
            var found = _records.TryGetValue(handle, out var node);
            entry = found ? node!.Value.Entry : default;
            return found;
        }
    }

    /// <summary>閉じたウィンドウの記録を消す。</summary>
    public void Remove(nint handle)
    {
        lock (_gate)
        {
            if (_records.Remove(handle, out var node))
            {
                _order.Remove(node);
            }
        }
    }
}
