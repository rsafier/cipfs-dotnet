namespace Cipfs;

/// <summary>Standalone libp2p host (no IPFS repo involved).</summary>
public sealed class Libp2pHost : IDisposable
{
    private ulong _handle;

    internal Libp2pHost(ulong handle) => _handle = handle;

    public ulong Handle => _handle;

    public static Libp2pHost Create()
    {
        ulong h = Native.ipfs_ffi_libp2p_host_new();
        if (h == 0) throw new IpfsException("ipfs_ffi_libp2p_host_new", 0);
        return new Libp2pHost(h);
    }

    public string PeerId
    {
        get
        {
            if (_handle == 0) throw new ObjectDisposedException(nameof(Libp2pHost));
            IntPtr r = Native.ipfs_ffi_libp2p_host_peer_id(_handle);
            if (r == IntPtr.Zero) throw new IpfsException("ipfs_ffi_libp2p_host_peer_id", -1);
            return Native.TakeString(r);
        }
    }

    /// <summary>/ip4/127.0.0.1/tcp/&lt;port&gt;/p2p/&lt;peerid&gt; for this host.</summary>
    public string ListeningAddress
    {
        get
        {
            if (_handle == 0) throw new ObjectDisposedException(nameof(Libp2pHost));
            IntPtr r = Native.ipfs_ffi_libp2p_host_listening_addrs(_handle);
            if (r == IntPtr.Zero) throw new IpfsException("ipfs_ffi_libp2p_host_listening_addrs", -1);
            return Native.TakeString(r);
        }
    }

    /// <summary>Dials a peer multiaddr; throws on failure.</summary>
    public void Connect(string multiaddr)
    {
        if (_handle == 0) throw new ObjectDisposedException(nameof(Libp2pHost));
        long rc = Native.ipfs_ffi_libp2p_host_connect(_handle, multiaddr);
        if (rc != 0) throw new IpfsException("ipfs_ffi_libp2p_host_connect", rc);
    }

    public void Dispose()
    {
        if (_handle == 0) return;
        ulong h = _handle;
        _handle = 0;
        Native.ipfs_ffi_libp2p_host_close(h); // best effort
    }
}