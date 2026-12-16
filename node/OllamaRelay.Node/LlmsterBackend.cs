using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OllamaRelay.Protocol;

namespace OllamaRelay.Node;

/// <summary>
/// llmster, LM Studio's headless daemon (LM Studio 0.4 or newer), as the node's backend.
/// OpenAI compatible calls (<c>/v1/*</c>) are forwarded as they are. Ollama native calls (<c>/api/*</c>)
/// are translated to OpenAI calls by <see cref="OllamaEmulation"/> and their answers back to Ollama's format,
/// so clients and the relay cannot tell an llmster node from an Ollama node.
/// </summary>
public sealed class LlmsterBackend : IInferenceBackend
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan CatalogMaxAge = TimeSpan.FromSeconds(2);

    private readonly HttpClient _http;
    private readonly OllamaEmulation _emulation;
    private (DateTimeOffset At, IReadOnlyList<LlmsterModel> Models)? _catalog;

    public LlmsterBackend(HttpClient http, string? apiToken)
    {
        _http = http;
        if (apiToken is not null)
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiToken);
        }

        _emulation = new OllamaEmulation(http, GetCatalogAsync);
    }

    public string Kind => BackendKinds.Llmster;

    public Task<HttpResponseMessage> SendAsync(string method, string path, string? contentType, byte[] body,
        CancellationToken cancellationToken) =>
        path.StartsWith("/api/", StringComparison.Ordinal)
            ? _emulation.SendAsync(path, body, cancellationToken)
            : BackendHttp.ForwardAsync(_http, method, path, contentType, body, cancellationToken);

    public async Task<HeartbeatMessage> GetStatusAsync(int activeStreams, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var catalog = await FetchCatalogAsync(timeout.Token).ConfigureAwait(false);

            var models = catalog
                .Select(m => new LocalModel(m.Key, m.SizeBytes, null, null, m.Architecture, m.ParamsString,
                    m.Quantization?.Name))
                .ToList();
            var loaded = catalog
                .Where(m => m.LoadedInstances is { Count: > 0 })
                .Select(m => new LoadedModel(m.Key, m.SizeBytes, 0, null,
                    m.LoadedInstances!.Max(i => i.Config?.ContextLength)))
                .ToList();

            // LM Studio's version is not Ollama's: leave it out, so the relay's /api/version stays sensible.
            return new HeartbeatMessage(null, true, models, loaded, activeStreams, HostStatsReader.Read(), Kind);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException
                                       && !cancellationToken.IsCancellationRequested)
        {
            return new HeartbeatMessage(null, false, [], [], activeStreams, HostStatsReader.Read(), Kind);
        }
    }

    /// <summary>Model list, cached briefly: /api/show and heartbeats both read it.</summary>
    private async Task<IReadOnlyList<LlmsterModel>> GetCatalogAsync(CancellationToken cancellationToken)
    {
        if (_catalog is { } c && DateTimeOffset.UtcNow - c.At < CatalogMaxAge)
        {
            return c.Models;
        }

        return await FetchCatalogAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<LlmsterModel>> FetchCatalogAsync(CancellationToken cancellationToken)
    {
        var list = await _http.GetFromJsonAsync<LlmsterModelList>("/api/v1/models", Json, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<LlmsterModel> models = (list?.Models ?? [])
            .Where(m => !string.IsNullOrEmpty(m.Key) && m.Type is "llm" or "embedding")
            .ToList();
        _catalog = (DateTimeOffset.UtcNow, models);
        return models;
    }
}

/// <summary>One entry of LM Studio's <c>GET /api/v1/models</c>. Only the fields the node uses.</summary>
public sealed record LlmsterModel(
    string Type,
    string Key,
    string? Architecture,
    LlmsterQuantization? Quantization,
    [property: JsonPropertyName("size_bytes")] long SizeBytes,
    [property: JsonPropertyName("params_string")] string? ParamsString,
    [property: JsonPropertyName("loaded_instances")] List<LlmsterInstance>? LoadedInstances,
    [property: JsonPropertyName("max_context_length")] int? MaxContextLength,
    string? Format,
    LlmsterCapabilities? Capabilities);

public sealed record LlmsterQuantization(string? Name);

public sealed record LlmsterInstance(string? Id, LlmsterInstanceConfig? Config);

public sealed record LlmsterInstanceConfig([property: JsonPropertyName("context_length")] int? ContextLength);

public sealed record LlmsterCapabilities(
    bool Vision,
    [property: JsonPropertyName("trained_for_tool_use")] bool TrainedForToolUse,
    JsonElement? Reasoning);

internal sealed record LlmsterModelList(List<LlmsterModel>? Models);
