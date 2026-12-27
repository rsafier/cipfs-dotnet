namespace Cipfs;

/// <summary>
/// Mesh tooling over the existing FFI: log lines piped to a gossipsub topic
/// and read back (observe remote machines over the mesh), and latency
/// benchmarks (connect / swarm ping / pubsub round-trip / add-cat).
/// Pure C#: no new native surface.
/// </summary>
public static class MeshTools
{
    /// <summary>
    /// Pipes log lines to a gossipsub topic (one publish per line). Returns
    /// the number of lines published. Works against c-ipfs and kubo peers.
    /// </summary>
    public static int LogGossip(Node node, string topic, IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(node);
        int n = 0;
        foreach (string line in lines)
        {
            node.Publish(topic, System.Text.Encoding.UTF8.GetBytes(line));
            n++;
        }
        return n;
    }

    /// <summary>Reads messages back from a topic for a bounded window.</summary>
    public static List<string> LogGossipRead(Node node, string topic, TimeSpan window)
    {
        ArgumentNullException.ThrowIfNull(node);
        var outLines = new List<string>();
        using Subscription sub = node.Subscribe(topic);
        DateTime end = DateTime.UtcNow + window;
        while (DateTime.UtcNow < end)
        {
            Message? m = sub.Next(TimeSpan.FromMilliseconds(500));
            if (m is not null) outLines.Add(System.Text.Encoding.UTF8.GetString(m.Value.Data));
        }
        return outLines;
    }

    /// <summary>Connect latency: dial a peer multiaddr, report ms (or null on failure).</summary>
    public static long? ConnectLatency(Node node, string multiaddr)
    {
        ArgumentNullException.ThrowIfNull(node);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { node.Connect(multiaddr); }
        catch { return null; }
        sw.Stop();
        return sw.ElapsedMilliseconds;
    }

    /// <summary>Pubsub round-trip: publish bytes, wait for the echo on the same topic.</summary>
    public static long? PubsubRoundTrip(Node node, string topic, byte[] data, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(node);
        using Subscription sub = node.Subscribe(topic);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        node.Publish(topic, data);
        Message? m = sub.Next(timeout);
        sw.Stop();
        return m is not null ? sw.ElapsedMilliseconds : null;
    }

    /// <summary>add + cat latency: store bytes, fetch them back, report the round-trip in ms.</summary>
    public static (long addMs, long catMs)? AddCatLatency(Node node, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(node);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string cid = node.AddUnixfs(data);
        sw.Stop();
        long addMs = sw.ElapsedMilliseconds;
        sw.Restart();
        byte[] back = node.CatUnixfs(cid);
        sw.Stop();
        if (!back.AsSpan().SequenceEqual(data)) return null;
        return (addMs, sw.ElapsedMilliseconds);
    }
}
