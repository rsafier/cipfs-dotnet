namespace Cipfs;

/// <summary>
/// Tiny test framework: sections, pass/fail/skip checks keyed by native symbol
/// name, and a final coverage matrix over the full ffi.h surface.
/// </summary>
public sealed class TestRunner
{
    public sealed record Result(string Symbol, string Status, string Detail);

    private readonly List<Result> _results = new();

    public int Passed => _results.Count(r => r.Status == "PASS");
    public int Failed => _results.Count(r => r.Status == "FAIL");
    public int Skipped => _results.Count(r => r.Status == "SKIP");

    public void Section(string title) => Console.WriteLine($"\n== {title} ==");

    public void Check(bool ok, string symbol, string detail)
    {
        _results.Add(new Result(symbol, ok ? "PASS" : "FAIL", detail));
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {symbol}: {Trunc(detail)}");
    }

    public void Skip(string symbol, string why)
    {
        _results.Add(new Result(symbol, "SKIP", why));
        Console.WriteLine($"  [SKIP] {symbol}: {Trunc(why)}");
    }

    private static string Trunc(string s) => s.Length > 150 ? s[..150] + "…" : s;

    /// <summary>Print the coverage matrix over every exported symbol.</summary>
    public void Coverage(IReadOnlyList<string> allSymbols)
    {
        Console.WriteLine($"\n== coverage ({allSymbols.Count} exported ipfs_ffi_* symbols) ==");
        var bySymbol = new Dictionary<string, string>();
        foreach (var r in _results)
        {
            // Worst status wins: FAIL > PASS > SKIP.
            if (!bySymbol.TryGetValue(r.Symbol, out var prev) ||
                (prev == "SKIP" && r.Status != "SKIP") ||
                (prev == "PASS" && r.Status == "FAIL"))
                bySymbol[r.Symbol] = r.Status;
        }

        int exercised = 0;
        foreach (var sym in allSymbols)
        {
            if (bySymbol.TryGetValue(sym, out var st))
            {
                exercised++;
                Console.WriteLine($"  {sym,-44} {st}");
            }
            else
            {
                Console.WriteLine($"  {sym,-44} —");
            }
        }

        Console.WriteLine($"\n  {exercised}/{allSymbols.Count} symbols exercised — " +
                          $"{Passed} pass, {Failed} fail, {Skipped} skip " +
                          $"(+{Native.StringsFreed} free_string, +{Native.BuffersFreed} free_buffer, " +
                          $"+{Native.ErrorReads} last_error reads)");
    }
}