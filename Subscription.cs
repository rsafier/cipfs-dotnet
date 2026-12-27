namespace Cipfs;

/// <summary>A delivered pubsub message.</summary>
/// <param name="Data">Message payload (managed copy; native buffer freed).</param>
/// <param name="FromPeerId">Publisher's peer id, or null when the native side reports none.</param>
public readonly record struct Message(byte[] Data, string? FromPeerId);

/// <summary>Productized wrapper over a pubsub subscription handle.</summary>
public sealed class Subscription : IDisposable
{
    private ulong _handle;

    internal Subscription(ulong handle, string topic)
    {
        _handle = handle;
        Topic = topic;
    }

    public ulong Handle => _handle;
    public string Topic { get; }

    /// <summary>Waits up to <paramref name="timeout"/> for a message; null on timeout.</summary>
    public Message? Next(TimeSpan timeout)
    {
        if (_handle == 0) throw new ObjectDisposedException(nameof(Subscription));
        long rc = Native.ipfs_ffi_pubsub_next(_handle, (long)timeout.TotalMilliseconds,
            out IntPtr buf, out nint len, out IntPtr from);
        if (rc == 1)
        {
            byte[] data = Native.TakeBuffer(buf, len);
            string? fromPeer = from == IntPtr.Zero ? null : Native.TakeString(from);
            return new Message(data, fromPeer);
        }
        if (rc == 0) return null;
        throw new IpfsException("ipfs_ffi_pubsub_next", rc);
    }

    public void Unsubscribe()
    {
        if (_handle == 0) return;
        ulong h = _handle;
        _handle = 0;
        long rc = Native.ipfs_ffi_pubsub_unsubscribe(h);
        if (rc != 0) throw new IpfsException("ipfs_ffi_pubsub_unsubscribe", rc);
    }

    public void Dispose()
    {
        try { Unsubscribe(); }
        catch { /* best effort during dispose */ }
    }
}