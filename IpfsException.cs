namespace Cipfs;

/// <summary>
/// Raised when a native call fails. Carries the ffi symbol, the native rc,
/// and the last_error string captured immediately after the failure.
/// </summary>
public sealed class IpfsException : Exception
{
    public string Symbol { get; }
    public long Rc { get; }

    public IpfsException(string symbol, long rc)
        : base(Describe(symbol, rc, Native.LastError()))
    {
        Symbol = symbol;
        Rc = rc;
    }

    private static string Describe(string symbol, long rc, string lastError) =>
        lastError.Length > 0
            ? $"{symbol} failed (rc={rc}): {lastError}"
            : $"{symbol} failed (rc={rc})";
}