namespace Cipfs;

/// <summary>Cumulative process-global yamux payload byte totals.</summary>
public readonly record struct BwTotals(ulong BytesIn, ulong BytesOut);

/// <summary>Process-global diagnostics: version, error ring, yamux totals, log drain.</summary>
public static class Diag
{
    /// <summary>Library version (static const char* — never freed).</summary>
    public static string Version => Native.TakeStaticString(Native.ipfs_ffi_version());

    /// <summary>Contents of the native last_error ring ("" when clean).</summary>
    public static string LastError => Native.LastError();

    /// <summary>Yamux payload byte totals since process start.</summary>
    public static BwTotals BwTotals()
    {
        int rc = Native.ipfs_ffi_bw_totals(out ulong totalIn, out ulong totalOut);
        if (rc != 1) throw new IpfsException("ipfs_ffi_bw_totals", rc);
        return new BwTotals(totalIn, totalOut);
    }

    /// <summary>Drains the accumulated libp2p v2 log ring (may come back empty).</summary>
    public static string DrainLogs()
    {
        IntPtr r = Native.ipfs_ffi_get_logs();
        if (r == IntPtr.Zero) throw new IpfsException("ipfs_ffi_get_logs", -1);
        return Native.TakeString(r);
    }
}