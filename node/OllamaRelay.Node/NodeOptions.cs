using Microsoft.Extensions.Configuration;

namespace OllamaRelay.Node;

public sealed class NodeOptions
{
    public required Uri RelayUrl { get; init; }

    public required string NodeToken { get; init; }

    public const string DefaultOllamaUrl = "http://127.0.0.1:11434";
    public const string DefaultLlmsterUrl = "http://127.0.0.1:1234";

    /// <summary><see cref="BackendKinds.Ollama"/> or <see cref="BackendKinds.Llmster"/>.</summary>
    public string Backend { get; init; } = BackendKinds.Ollama;

    /// <summary>Base URL of the backend: OLLAMA_URL or LLMSTER_URL, depending on <see cref="Backend"/>.</summary>
    public Uri BackendUrl { get; init; } = new(DefaultOllamaUrl);

    /// <summary>LM Studio API token, if "Require Authentication" is on. Only ever sent to the backend.</summary>
    public string? LlmsterApiToken { get; init; }

    /// <summary>Upper bound for a buffered request body. The relay enforces its own, smaller limit.</summary>
    public int MaxRequestBodyBytes { get; init; } = 64 * 1024 * 1024;

    public TimeSpan MinBackoff { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(60);

    public static NodeOptions FromConfiguration(IConfiguration config)
    {
        var relay = config["RELAY_URL"];
        var token = config["NODE_TOKEN"];
        if (string.IsNullOrWhiteSpace(relay))
        {
            throw new InvalidOperationException("RELAY_URL is required, for example wss://relay.example.net/node/connect");
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("NODE_TOKEN is required");
        }

        var relayUri = new Uri(relay);
        var insecure = string.Equals(config["RELAY_ALLOW_INSECURE"], "true", StringComparison.OrdinalIgnoreCase);
        Validate(relayUri, insecure);

        var backend = string.IsNullOrWhiteSpace(config["BACKEND"])
            ? BackendKinds.Ollama
            : config["BACKEND"]!.Trim().ToLowerInvariant();
        var (urlKey, defaultUrl) = backend switch
        {
            BackendKinds.Ollama => ("OLLAMA_URL", DefaultOllamaUrl),
            BackendKinds.Llmster => ("LLMSTER_URL", DefaultLlmsterUrl),
            _ => throw new InvalidOperationException("BACKEND must be 'ollama' or 'llmster'"),
        };
        var url = config[urlKey];
        var apiToken = config["LLMSTER_API_TOKEN"];
        return new NodeOptions
        {
            RelayUrl = NormalizeRelayUrl(relayUri),
            NodeToken = token.Trim(),
            Backend = backend,
            BackendUrl = new Uri(string.IsNullOrWhiteSpace(url) ? defaultUrl : url),
            LlmsterApiToken = string.IsNullOrWhiteSpace(apiToken) ? null : apiToken.Trim(),
        };
    }

    public static void Validate(Uri relay, bool allowInsecure)
    {
        if (relay.Scheme == "wss")
        {
            return;
        }

        if (relay.Scheme == "ws" && allowInsecure)
        {
            return;
        }

        throw new InvalidOperationException(
            "RELAY_URL must use wss://. Plain ws:// is only accepted with RELAY_ALLOW_INSECURE=true (development only).");
    }

    /// <summary>Accepts both the bare relay URL and the full connect URL.</summary>
    public static Uri NormalizeRelayUrl(Uri relay)
    {
        if (relay.AbsolutePath.TrimEnd('/').EndsWith(Protocol.ProtocolConstants.ConnectPath, StringComparison.Ordinal))
        {
            return relay;
        }

        var builder = new UriBuilder(relay)
        {
            Path = relay.AbsolutePath.TrimEnd('/') + Protocol.ProtocolConstants.ConnectPath,
        };
        return builder.Uri;
    }
}
