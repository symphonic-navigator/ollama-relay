using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OllamaRelay.Node;

/// <summary>
/// Serves Ollama's native API (<c>/api/chat</c>, <c>/api/generate</c>, <c>/api/embed</c>, <c>/api/embeddings</c>,
/// <c>/api/show</c>) on top of an OpenAI compatible server such as llmster. Requests are translated to
/// <c>/v1/*</c> calls; answers, streamed or not, are translated back to Ollama's JSON and NDJSON.
/// Bodies only live in memory and are never logged.
/// </summary>
/// <remarks>
/// What Ollama offers and OpenAI does not is dropped: <c>options.num_ctx</c> and other load time options
/// (llmster fixes them when it loads a model), <c>keep_alive</c>, <c>template</c>, <c>context</c> and
/// <c>suffix</c>. <c>raw</c> generate calls go to <c>/v1/completions</c>. Durations are measured by the
/// node, so they include the hop to llmster.
/// </remarks>
public sealed class OllamaEmulation(
    HttpClient http,
    Func<CancellationToken, Task<IReadOnlyList<LlmsterModel>>> catalog)
{
    private static readonly JsonSerializerOptions Out = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly MediaTypeHeaderValue JsonType = new("application/json") { CharSet = "utf-8" };
    private static readonly MediaTypeHeaderValue NdjsonType = new("application/x-ndjson");

    private static readonly string[] SamplingOptions =
        ["temperature", "top_p", "top_k", "min_p", "seed", "stop", "presence_penalty", "frequency_penalty",
            "repeat_penalty"];

    public async Task<HttpResponseMessage> SendAsync(string path, byte[] body, CancellationToken cancellationToken)
    {
        JsonObject? request;
        try
        {
            request = JsonNode.Parse(body, documentOptions: new JsonDocumentOptions { MaxDepth = 256 }) as JsonObject;
        }
        catch (JsonException)
        {
            request = null;
        }

        if (request is null)
        {
            return Error(HttpStatusCode.BadRequest, "invalid JSON body");
        }

        if (Str(request["model"]) is not { Length: > 0 } model)
        {
            return Error(HttpStatusCode.BadRequest, "model is required");
        }

        return path switch
        {
            "/api/chat" => await ChatAsync(request, model, generate: false, cancellationToken).ConfigureAwait(false),
            "/api/generate" => await ChatAsync(request, model, generate: true, cancellationToken).ConfigureAwait(false),
            "/api/embed" => await EmbedAsync(request, model, legacy: false, cancellationToken).ConfigureAwait(false),
            "/api/embeddings" => await EmbedAsync(request, model, legacy: true, cancellationToken).ConfigureAwait(false),
            "/api/show" => await ShowAsync(model, cancellationToken).ConfigureAwait(false),
            _ => Error(HttpStatusCode.NotFound, "not found"),
        };
    }

    // ---------------------------------------------------------------- chat and generate

    private async Task<HttpResponseMessage> ChatAsync(JsonObject request, string model, bool generate,
        CancellationToken cancellationToken)
    {
        var stream = Bool(request["stream"]) ?? true;
        var keepThinking = Bool(request["think"]) is not false;
        var raw = generate && Bool(request["raw"]) is true;

        var upstream = new JsonObject { ["model"] = model, ["stream"] = stream };
        if (stream)
        {
            upstream["stream_options"] = new JsonObject { ["include_usage"] = true };
        }

        if (generate)
        {
            var prompt = Str(request["prompt"]) ?? "";
            var images = request["images"] as JsonArray;
            if (prompt.Length == 0 && images is not { Count: > 0 })
            {
                // Ollama loads the model and answers at once. llmster loads on the first real call.
                return Loaded(model, generate, stream);
            }

            if (raw)
            {
                upstream["prompt"] = prompt;
            }
            else
            {
                var messages = new JsonArray();
                if (Str(request["system"]) is { Length: > 0 } system)
                {
                    messages.Add(new JsonObject { ["role"] = "system", ["content"] = system });
                }

                messages.Add(new JsonObject { ["role"] = "user", ["content"] = UserContent(prompt, images) });
                upstream["messages"] = messages;
            }
        }
        else
        {
            if (request["messages"] is not JsonArray { Count: > 0 } messages)
            {
                return Loaded(model, generate, stream);
            }

            upstream["messages"] = TranslateMessages(messages);
            if (request["tools"] is JsonArray { Count: > 0 } tools)
            {
                upstream["tools"] = tools.DeepClone();
            }
        }

        if (!raw && ResponseFormat(request["format"]) is { } format)
        {
            upstream["response_format"] = format;
        }

        if (request["options"] is JsonObject options)
        {
            foreach (var name in SamplingOptions)
            {
                if (options[name] is { } value)
                {
                    upstream[name] = value.DeepClone();
                }
            }

            if (options["num_predict"] is JsonValue np && np.TryGetValue<long>(out var max) && max > 0)
            {
                upstream["max_tokens"] = max;
            }
        }

        var started = Stopwatch.GetTimestamp();
        var response = await PostAsync(raw ? "/v1/completions" : "/v1/chat/completions", upstream, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return await UpstreamErrorAsync(response, cancellationToken).ConfigureAwait(false);
        }

        var translator = new ChatTranslator(model, generate, keepThinking, started);
        if (!stream)
        {
            using (response)
            {
                var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
                return JsonResponse(translator.Whole(json));
            }
        }

        return Streamed(response, async (reader, writer, token) =>
        {
            await foreach (var chunk in ReadSseAsync(reader, token).ConfigureAwait(false))
            {
                foreach (var line in translator.Chunk(chunk))
                {
                    if (!await WriteLineAsync(writer, line, token).ConfigureAwait(false))
                    {
                        return;
                    }
                }

                if (translator.Failed)
                {
                    return;
                }
            }

            foreach (var line in translator.Finish())
            {
                if (!await WriteLineAsync(writer, line, token).ConfigureAwait(false))
                {
                    return;
                }
            }
        }, cancellationToken);
    }

    /// <summary>Ollama messages to OpenAI messages: images become data URLs, tool calls get ids.</summary>
    internal static JsonArray TranslateMessages(JsonArray messages)
    {
        var result = new JsonArray();
        var callIds = new Dictionary<string, Queue<string>>(StringComparer.Ordinal);
        string? lastCallId = null;
        var counter = 0;

        foreach (var node in messages)
        {
            if (node is not JsonObject message)
            {
                continue;
            }

            var role = Str(message["role"]) ?? "user";
            var content = Str(message["content"]) ?? "";
            var translated = new JsonObject { ["role"] = role };

            translated["content"] = role == "user"
                ? UserContent(content, message["images"] as JsonArray)
                : content;

            if (role == "assistant" && message["tool_calls"] is JsonArray { Count: > 0 } calls)
            {
                var openAiCalls = new JsonArray();
                foreach (var call in calls)
                {
                    var function = call?["function"] as JsonObject;
                    var name = Str(function?["name"]) ?? "";
                    var id = Str(call?["id"]) ?? $"call_{counter++}";
                    var arguments = function?["arguments"] switch
                    {
                        JsonValue v when v.TryGetValue<string>(out var s) => s,
                        { } other => other.ToJsonString(Out),
                        null => "{}",
                    };
                    openAiCalls.Add(new JsonObject
                    {
                        ["id"] = id,
                        ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = name, ["arguments"] = arguments },
                    });
                    if (!callIds.TryGetValue(name, out var queue))
                    {
                        callIds[name] = queue = new Queue<string>();
                    }

                    queue.Enqueue(id);
                    lastCallId = id;
                }

                translated["tool_calls"] = openAiCalls;
            }

            if (role == "tool")
            {
                var name = Str(message["tool_name"]) ?? Str(message["name"]);
                var id = Str(message["tool_call_id"])
                         ?? (name is not null && callIds.TryGetValue(name, out var queue) && queue.Count > 0
                             ? queue.Dequeue()
                             : lastCallId ?? $"call_{counter++}");
                translated["tool_call_id"] = id;
            }

            result.Add(translated);
        }

        return result;
    }

    private static JsonNode UserContent(string text, JsonArray? images)
    {
        if (images is not { Count: > 0 })
        {
            return text;
        }

        var parts = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } };
        foreach (var image in images)
        {
            if (Str(image) is { Length: > 0 } data)
            {
                parts.Add(new JsonObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JsonObject { ["url"] = $"data:{ImageMime(data)};base64,{data}" },
                });
            }
        }

        return parts;
    }

    /// <summary>Ollama sends bare base64. The first characters give away the format.</summary>
    internal static string ImageMime(string base64) =>
        base64 switch
        {
            _ when base64.StartsWith("/9j/", StringComparison.Ordinal) => "image/jpeg",
            _ when base64.StartsWith("R0lGOD", StringComparison.Ordinal) => "image/gif",
            _ when base64.StartsWith("UklGR", StringComparison.Ordinal) => "image/webp",
            _ => "image/png",
        };

    private static JsonObject? ResponseFormat(JsonNode? format) =>
        format switch
        {
            JsonValue v when v.TryGetValue<string>(out var s) && s == "json" => new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = "response", ["schema"] = new JsonObject() },
            },
            JsonObject schema => new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject
                {
                    ["name"] = "response", ["strict"] = true, ["schema"] = schema.DeepClone(),
                },
            },
            _ => null,
        };

    private static HttpResponseMessage Loaded(string model, bool generate, bool stream)
    {
        var done = new JsonObject { ["model"] = model, ["created_at"] = Now() };
        if (generate)
        {
            done["response"] = "";
        }
        else
        {
            done["message"] = new JsonObject { ["role"] = "assistant", ["content"] = "" };
        }

        done["done"] = true;
        done["done_reason"] = "load";
        if (!stream)
        {
            return JsonResponse(done);
        }

        var content = new ByteArrayContent(Line(done));
        content.Headers.ContentType = NdjsonType;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    // ---------------------------------------------------------------- embeddings

    private async Task<HttpResponseMessage> EmbedAsync(JsonObject request, string model, bool legacy,
        CancellationToken cancellationToken)
    {
        var input = legacy ? request["prompt"] : request["input"];
        var upstream = new JsonObject
        {
            ["model"] = model,
            ["input"] = input?.DeepClone() ?? "",
        };
        if (!legacy && request["dimensions"] is { } dimensions)
        {
            upstream["dimensions"] = dimensions.DeepClone();
        }

        var started = Stopwatch.GetTimestamp();
        using var response = await PostAsync("/v1/embeddings", upstream, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return await UpstreamErrorAsync(response, cancellationToken).ConfigureAwait(false);
        }

        var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        var vectors = (json?["data"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .OrderBy(d => d["index"] is JsonValue i && i.TryGetValue<int>(out var n) ? n : 0)
            .Select(d => d["embedding"]?.DeepClone() ?? new JsonArray())
            .ToList();

        if (legacy)
        {
            return JsonResponse(new JsonObject { ["embedding"] = vectors.FirstOrDefault() ?? new JsonArray() });
        }

        var result = new JsonObject
        {
            ["model"] = model,
            ["embeddings"] = new JsonArray(vectors.ToArray()),
            ["total_duration"] = Nanoseconds(started, Stopwatch.GetTimestamp()),
            ["load_duration"] = 0,
        };
        if (json?["usage"]?["prompt_tokens"] is JsonValue pt && pt.TryGetValue<long>(out var promptTokens))
        {
            result["prompt_eval_count"] = promptTokens;
        }

        return JsonResponse(result);
    }

    // ---------------------------------------------------------------- show

    private async Task<HttpResponseMessage> ShowAsync(string model, CancellationToken cancellationToken)
    {
        var models = await catalog(cancellationToken).ConfigureAwait(false);
        var m = models.FirstOrDefault(x => x.Key == model);
        if (m is null)
        {
            return Error(HttpStatusCode.NotFound, $"model '{model}' not found");
        }

        var architecture = m.Architecture ?? "";
        var capabilities = new JsonArray();
        if (m.Type == "embedding")
        {
            capabilities.Add("embedding");
        }
        else
        {
            capabilities.Add("completion");
            if (m.Capabilities?.TrainedForToolUse is true)
            {
                capabilities.Add("tools");
            }

            if (m.Capabilities?.Vision is true)
            {
                capabilities.Add("vision");
            }

            if (m.Capabilities?.Reasoning is { ValueKind: JsonValueKind.Object })
            {
                capabilities.Add("thinking");
            }
        }

        var modelInfo = new JsonObject { ["general.architecture"] = architecture };
        if (m.MaxContextLength is { } contextLength && architecture.Length > 0)
        {
            modelInfo[$"{architecture}.context_length"] = contextLength;
        }

        return JsonResponse(new JsonObject
        {
            ["license"] = "",
            ["modelfile"] = "",
            ["parameters"] = "",
            ["template"] = "",
            ["details"] = new JsonObject
            {
                ["parent_model"] = "",
                ["format"] = m.Format ?? "gguf",
                ["family"] = architecture,
                ["families"] = architecture.Length > 0 ? new JsonArray(architecture) : null,
                ["parameter_size"] = m.ParamsString ?? "",
                ["quantization_level"] = m.Quantization?.Name ?? "",
            },
            ["model_info"] = modelInfo,
            ["capabilities"] = capabilities,
            ["modified_at"] = Now(),
        });
    }

    // ---------------------------------------------------------------- plumbing

    private Task<HttpResponseMessage> PostAsync(string path, JsonObject body, CancellationToken cancellationToken) =>
        BackendHttp.ForwardAsync(http, "POST", path, "application/json",
            JsonSerializer.SerializeToUtf8Bytes(body, Out), cancellationToken);

    private static async Task<JsonObject?> ReadJsonAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var s = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return await JsonNode.ParseAsync(s, cancellationToken: cancellationToken).ConfigureAwait(false)
                as JsonObject;
        }
        catch (JsonException ex)
        {
            throw new IOException("backend sent malformed JSON", ex);
        }
    }

    /// <summary>OpenAI and LM Studio put errors in <c>error</c> or <c>error.message</c>; Ollama in <c>error</c>.</summary>
    private static async Task<HttpResponseMessage> UpstreamErrorAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        using (response)
        {
            string? message = null;
            try
            {
                var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
                message = ErrorMessage(json?["error"]);
            }
            catch (IOException)
            {
                // Not JSON: fall back to a generic message.
            }

            return Error(response.StatusCode, message ?? "backend error");
        }
    }

    internal static string? ErrorMessage(JsonNode? error) =>
        error switch
        {
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            JsonObject o => Str(o["message"]),
            _ => null,
        };

    private static async IAsyncEnumerable<JsonObject> ReadSseAsync(Stream stream,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var data = line.AsSpan(5).Trim();
            if (data.SequenceEqual("[DONE]"))
            {
                yield break;
            }

            JsonObject? chunk;
            try
            {
                chunk = JsonNode.Parse(data.ToString()) as JsonObject;
            }
            catch (JsonException ex)
            {
                throw new IOException("backend sent a malformed event", ex);
            }

            if (chunk is not null)
            {
                yield return chunk;
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="pump"/> in the background and hands its output to the caller as a stream.
    /// A failed pump surfaces as <see cref="IOException"/> on the reading side.
    /// </summary>
    private static HttpResponseMessage Streamed(HttpResponseMessage upstream,
        Func<Stream, PipeWriter, CancellationToken, Task> pump, CancellationToken cancellationToken)
    {
        var pipe = new Pipe();
        _ = Task.Run(async () =>
        {
            Exception? error = null;
            try
            {
                await using var source = await upstream.Content.ReadAsStreamAsync(cancellationToken)
                    .ConfigureAwait(false);
                await pump(source, pipe.Writer, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                error = ex;
            }
            catch (Exception ex)
            {
                error = ex as IOException ?? new IOException("backend stream failed", ex);
            }
            finally
            {
                upstream.Dispose();
                await pipe.Writer.CompleteAsync(error).ConfigureAwait(false);
            }
        }, CancellationToken.None);

        var content = new StreamContent(pipe.Reader.AsStream());
        content.Headers.ContentType = NdjsonType;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    /// <summary>Returns false once the reader has gone away.</summary>
    private static async Task<bool> WriteLineAsync(PipeWriter writer, JsonObject line,
        CancellationToken cancellationToken)
    {
        var result = await writer.WriteAsync(Line(line), cancellationToken).ConfigureAwait(false);
        return !result.IsCompleted;
    }

    private static byte[] Line(JsonObject value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Out);
        var line = new byte[bytes.Length + 1];
        bytes.CopyTo(line, 0);
        line[^1] = (byte)'\n';
        return line;
    }

    private static HttpResponseMessage JsonResponse(JsonObject value, HttpStatusCode status = HttpStatusCode.OK)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(value, Out));
        content.Headers.ContentType = JsonType;
        return new HttpResponseMessage(status) { Content = content };
    }

    private static HttpResponseMessage Error(HttpStatusCode status, string message) =>
        JsonResponse(new JsonObject { ["error"] = message }, status);

    internal static string? Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool? Bool(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    internal static string Now() => DateTimeOffset.UtcNow.ToString("O");

    internal static long Nanoseconds(long from, long to) =>
        (long)(Stopwatch.GetElapsedTime(from, to).TotalMilliseconds * 1_000_000);
}

/// <summary>Turns OpenAI chat or completion answers into Ollama chat or generate answers.</summary>
internal sealed class ChatTranslator(string model, bool generate, bool keepThinking, long started)
{
    private readonly SortedDictionary<int, (string? Id, string Name, StringBuilder Arguments)> _calls = new();
    private long? _firstToken;
    private long? _promptTokens;
    private long? _completionTokens;
    private long _chunks;
    private string? _finishReason;

    public bool Failed { get; private set; }

    /// <summary>One streamed OpenAI chunk; yields zero or more Ollama lines.</summary>
    public IEnumerable<JsonObject> Chunk(JsonObject chunk)
    {
        if (chunk["error"] is { } error)
        {
            Failed = true;
            yield return new JsonObject { ["error"] = OllamaEmulation.ErrorMessage(error) ?? "backend error" };
            yield break;
        }

        ReadUsage(chunk);
        if (chunk["choices"] is not JsonArray { Count: > 0 } choices || choices[0] is not JsonObject choice)
        {
            yield break;
        }

        if (OllamaEmulation.Str(choice["finish_reason"]) is { } finish)
        {
            _finishReason = finish;
        }

        var delta = choice["delta"] as JsonObject;
        var text = OllamaEmulation.Str(delta?["content"]) ?? OllamaEmulation.Str(choice["text"]);
        var thinking = OllamaEmulation.Str(delta?["reasoning_content"]) ?? OllamaEmulation.Str(delta?["reasoning"]);

        if (delta?["tool_calls"] is JsonArray toolCalls)
        {
            foreach (var call in toolCalls.OfType<JsonObject>())
            {
                var index = call["index"] is JsonValue i && i.TryGetValue<int>(out var n) ? n : _calls.Count;
                if (!_calls.TryGetValue(index, out var entry))
                {
                    entry = (null, "", new StringBuilder());
                }

                var function = call["function"] as JsonObject;
                entry = (entry.Id ?? OllamaEmulation.Str(call["id"]),
                    entry.Name + (OllamaEmulation.Str(function?["name"]) ?? ""),
                    entry.Arguments.Append(OllamaEmulation.Str(function?["arguments"]) ?? ""));
                _calls[index] = entry;
            }
        }

        if (!keepThinking)
        {
            thinking = null;
        }

        if (string.IsNullOrEmpty(text) && string.IsNullOrEmpty(thinking))
        {
            yield break;
        }

        _firstToken ??= Stopwatch.GetTimestamp();
        _chunks++;
        yield return Piece(text ?? "", thinking, null);
    }

    /// <summary>Tool calls collected over the stream, then the final <c>done</c> line.</summary>
    public IEnumerable<JsonObject> Finish()
    {
        if (_calls.Count > 0 && !generate)
        {
            var calls = new JsonArray();
            foreach (var (_, call) in _calls)
            {
                calls.Add(ToolCall(call.Id, call.Name, call.Arguments.ToString()));
            }

            yield return Piece("", null, calls);
        }

        yield return Done();
    }

    /// <summary>A whole, non-streamed OpenAI answer as one Ollama answer.</summary>
    public JsonObject Whole(JsonObject? json)
    {
        ReadUsage(json);
        var choice = (json?["choices"] as JsonArray)?.FirstOrDefault() as JsonObject;
        _finishReason = OllamaEmulation.Str(choice?["finish_reason"]);
        var message = choice?["message"] as JsonObject;
        var text = OllamaEmulation.Str(message?["content"]) ?? OllamaEmulation.Str(choice?["text"]) ?? "";
        var thinking = keepThinking
            ? OllamaEmulation.Str(message?["reasoning_content"]) ?? OllamaEmulation.Str(message?["reasoning"])
            : null;
        JsonArray? calls = null;
        if (!generate && message?["tool_calls"] is JsonArray { Count: > 0 } toolCalls)
        {
            calls = new JsonArray();
            foreach (var call in toolCalls.OfType<JsonObject>())
            {
                var function = call["function"] as JsonObject;
                calls.Add(ToolCall(OllamaEmulation.Str(call["id"]), OllamaEmulation.Str(function?["name"]) ?? "",
                    OllamaEmulation.Str(function?["arguments"]) ?? "{}"));
            }
        }

        _firstToken = Stopwatch.GetTimestamp();
        var result = Piece(text, thinking, calls);
        Complete(result);
        return result;
    }

    private JsonObject Done()
    {
        var done = Piece("", null, null);
        Complete(done);
        return done;
    }

    private void Complete(JsonObject result)
    {
        var end = Stopwatch.GetTimestamp();
        var first = _firstToken ?? end;
        result["done"] = true;
        result["done_reason"] = _finishReason == "length" ? "length" : "stop";
        result["total_duration"] = OllamaEmulation.Nanoseconds(started, end);
        result["load_duration"] = 0;
        result["prompt_eval_count"] = _promptTokens ?? 0;
        result["prompt_eval_duration"] = OllamaEmulation.Nanoseconds(started, first);
        result["eval_count"] = _completionTokens ?? _chunks;
        result["eval_duration"] = OllamaEmulation.Nanoseconds(first, end);
    }

    private JsonObject Piece(string text, string? thinking, JsonArray? toolCalls)
    {
        var piece = new JsonObject { ["model"] = model, ["created_at"] = OllamaEmulation.Now() };
        if (generate)
        {
            piece["response"] = text;
            if (thinking is not null)
            {
                piece["thinking"] = thinking;
            }
        }
        else
        {
            var message = new JsonObject { ["role"] = "assistant", ["content"] = text };
            if (thinking is not null)
            {
                message["thinking"] = thinking;
            }

            if (toolCalls is not null)
            {
                message["tool_calls"] = toolCalls;
            }

            piece["message"] = message;
        }

        piece["done"] = false;
        return piece;
    }

    private static JsonObject ToolCall(string? id, string name, string arguments)
    {
        JsonNode? parsed;
        try
        {
            parsed = string.IsNullOrWhiteSpace(arguments) ? new JsonObject() : JsonNode.Parse(arguments);
        }
        catch (JsonException)
        {
            parsed = new JsonObject();
        }

        var call = new JsonObject
        {
            ["function"] = new JsonObject { ["name"] = name, ["arguments"] = parsed ?? new JsonObject() },
        };
        if (id is not null)
        {
            call["id"] = id;
        }

        return call;
    }

    private void ReadUsage(JsonObject? json)
    {
        if (json?["usage"] is not JsonObject usage)
        {
            return;
        }

        if (usage["prompt_tokens"] is JsonValue p && p.TryGetValue<long>(out var prompt))
        {
            _promptTokens = prompt;
        }

        if (usage["completion_tokens"] is JsonValue c && c.TryGetValue<long>(out var completion))
        {
            _completionTokens = completion;
        }
    }
}
