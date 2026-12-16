using System.Net.Http.Headers;
using OllamaRelay.Protocol;

namespace OllamaRelay.Node;

/// <summary>
/// The local inference server a node serves. The relay always speaks the paths on <see cref="NodeAllowlist"/>
/// (Ollama native and OpenAI compatible); a backend answers them in that same dialect, translating if needed.
/// </summary>
public interface IInferenceBackend
{
    /// <summary>One of <see cref="BackendKinds"/>. Reported to the relay in every heartbeat.</summary>
    string Kind { get; }

    /// <summary>Status, models and loaded models for the heartbeat. Must not throw when the backend is down.</summary>
    Task<HeartbeatMessage> GetStatusAsync(int activeStreams, CancellationToken cancellationToken);

    /// <summary>
    /// Serves one allowlisted call. The response is read with headers first and streamed, so the body may be
    /// produced while the caller reads it. Throws <see cref="HttpRequestException"/> when the backend is down.
    /// </summary>
    Task<HttpResponseMessage> SendAsync(string method, string path, string? contentType, byte[] body,
        CancellationToken cancellationToken);
}

public static class BackendKinds
{
    public const string Ollama = "ollama";
    public const string Llmster = "llmster";
}

internal static class BackendHttp
{
    /// <summary>Plain forward of a buffered request to the backend's base address.</summary>
    public static Task<HttpResponseMessage> ForwardAsync(HttpClient http, string method, string path,
        string? contentType, byte[] body, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = MediaTypeHeaderValue.TryParse(contentType, out var ct)
            ? ct
            : new MediaTypeHeaderValue("application/json");
        request.Content = content;
        return SendAndDisposeRequestAsync(http, request, cancellationToken);
    }

    private static async Task<HttpResponseMessage> SendAndDisposeRequestAsync(HttpClient http,
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using (request)
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
    }
}
