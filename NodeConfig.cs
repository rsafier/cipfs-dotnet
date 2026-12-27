using System.Text.Json.Serialization;

namespace Cipfs;

/// <summary>
/// Typed embedder config for <c>ipfs_ffi_init_repo_with_config</c> (ffi.c
/// v0.6.7). Null collections/strings are omitted from the JSON; Bootstrap
/// defaults to [] which skips the native DNS bootstrap lookup. Swarm must be
/// an ARRAY (the native config surgery parses it as one).
/// </summary>
public sealed class NodeConfig
{
    /// <summary>Bootstrap multiaddrs. [] (default) → no bootstraps, no DNS.</summary>
    [JsonPropertyName("Bootstrap")]
    public string[]? Bootstrap { get; init; } = [];

    [JsonPropertyName("Addresses")]
    public AddressesConfig? Addresses { get; init; }

    /// <summary>
    /// Nostr relay server settings (Nostr.Relay.{Enabled,Port}). Spliced into
    /// the generated repo config by the native config surgery; when set,
    /// Node.NostrRelayStart() can bind the relay listener.
    /// </summary>
    [JsonPropertyName("Nostr")]
    public NostrConfig? Nostr { get; init; }

    public sealed class NostrConfig
    {
        [JsonPropertyName("Relay")]
        public NostrRelayConfig? Relay { get; init; }
    }

    public sealed class NostrRelayConfig
    {
        [JsonPropertyName("Enabled")]
        public bool? Enabled { get; init; }

        [JsonPropertyName("Port")]
        public int? Port { get; init; }
    }

    public sealed class AddressesConfig
    {
        /// <summary>Swarm multiaddrs (array). Null → repo default config kept.</summary>
        [JsonPropertyName("Swarm")]
        public string[]? Swarm { get; init; }

        [JsonPropertyName("API")]
        public string? Api { get; init; }

        [JsonPropertyName("Gateway")]
        public string? Gateway { get; init; }
    }

    /// <summary>AOT-safe serialization via source-generated context (no reflection).</summary>
    public string ToJson() =>
        System.Text.Json.JsonSerializer.Serialize(this, NodeConfigJsonContext.Default.NodeConfig);
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(NodeConfig))]
internal partial class NodeConfigJsonContext : JsonSerializerContext
{
}