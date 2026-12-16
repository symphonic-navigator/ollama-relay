using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OllamaRelay.Node;

namespace OllamaRelay.IntegrationTests;

/// <summary>The llmster backend on its own: heartbeat mapping and the Ollama emulation, against a fake llmster.</summary>
public sealed class LlmsterBackendTests : IAsyncLifetime
{
    private FakeLlmster _fake = null!;
    private LlmsterBackend _backend = null!;

    public async ValueTask InitializeAsync()
    {
        _fake = await FakeLlmster.StartAsync();
        _fake.RequiredToken = "lms-secret";
        _backend = new LlmsterBackend(new HttpClient { BaseAddress = _fake.Url, Timeout = Timeout.InfiniteTimeSpan },
            "lms-secret");
    }

    public async ValueTask DisposeAsync() => await _fake.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(HttpStatusCode Status, string? ContentType, string Body)> Call(string path, object body)
    {
        using var res = await _backend.SendAsync("POST", path, "application/json",
            JsonSerializer.SerializeToUtf8Bytes(body), Ct);
        return (res.StatusCode, res.Content.Headers.ContentType?.MediaType, await res.Content.ReadAsStringAsync(Ct));
    }

    private static List<JsonObject> Lines(string ndjson) =>
        ndjson.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (JsonObject)JsonNode.Parse(l)!).ToList();

    private JsonObject LastUpstream(string path) => _fake.Requests.Last(r => r.Path == path).Body!;

    [Fact]
    public async Task Heartbeat_reports_llm_and_embedding_models_and_loaded_instances()
    {
        var hb = await _backend.GetStatusAsync(3, Ct);

        Assert.True(hb.OllamaReachable);
        Assert.Equal("llmster", hb.Backend);
        Assert.Null(hb.OllamaVersion);
        Assert.Equal(3, hb.ActiveStreams);
        Assert.Equal(["google/gemma-4-26b-a4b", "fake-slow", "fake-tools", "fake-fail", "text-embedding-nomic"],
            hb.Models.Select(m => m.Name));
        var gemma = hb.Models[0];
        Assert.Equal(17990911801, gemma.Size);
        Assert.Equal("gemma4", gemma.Family);
        Assert.Equal("26B-A4B", gemma.ParameterSize);
        Assert.Equal("Q4_K_M", gemma.QuantizationLevel);
        var loaded = Assert.Single(hb.Loaded);
        Assert.Equal("google/gemma-4-26b-a4b", loaded.Name);
        Assert.Equal(8192, loaded.ContextLength);
    }

    [Fact]
    public async Task Heartbeat_reports_unreachable_on_a_wrong_token()
    {
        var backend = new LlmsterBackend(new HttpClient { BaseAddress = _fake.Url }, "wrong");
        var hb = await backend.GetStatusAsync(0, Ct);
        Assert.False(hb.OllamaReachable);
        Assert.Empty(hb.Models);
    }

    [Fact]
    public async Task Chat_streams_ollama_ndjson_with_usage_and_timings()
    {
        var (status, type, body) = await Call("/api/chat", new
        {
            model = "google/gemma-4-26b-a4b",
            messages = new[] { new { role = "user", content = "hello" } },
            options = new { temperature = 0.2, num_predict = 64, num_ctx = 32768, seed = 7 },
            keep_alive = "1h",
        });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("application/x-ndjson", type);
        var lines = Lines(body);
        Assert.All(lines, l => Assert.Equal("google/gemma-4-26b-a4b", (string?)l["model"]));
        Assert.Equal("echo: hello", string.Concat(lines.Select(l => (string?)l["message"]?["content"])));
        Assert.All(lines[..^1], l => Assert.False((bool)l["done"]!));
        var done = lines[^1];
        Assert.True((bool)done["done"]!);
        Assert.Equal("stop", (string?)done["done_reason"]);
        Assert.Equal(11, (int)done["prompt_eval_count"]!);
        Assert.Equal(2, (int)done["eval_count"]!);
        Assert.True((long)done["total_duration"]! > 0);

        var upstream = LastUpstream("POST /v1/chat/completions");
        Assert.True((bool)upstream["stream"]!);
        Assert.True((bool)upstream["stream_options"]!["include_usage"]!);
        Assert.Equal(0.2, (double)upstream["temperature"]!);
        Assert.Equal(64, (int)upstream["max_tokens"]!);
        Assert.Equal(7, (int)upstream["seed"]!);
        Assert.False(upstream.ContainsKey("num_ctx"));
        Assert.False(upstream.ContainsKey("options"));
        Assert.False(upstream.ContainsKey("keep_alive"));
    }

    [Fact]
    public async Task Chat_without_streaming_returns_one_object_with_thinking()
    {
        var (status, type, body) = await Call("/api/chat", new
        {
            model = "google/gemma-4-26b-a4b",
            stream = false,
            messages = new[] { new { role = "user", content = "hi" } },
        });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("application/json", type);
        var json = JsonNode.Parse(body)!;
        Assert.Equal("echo: hi", (string?)json["message"]!["content"]);
        Assert.Equal("hmm", (string?)json["message"]!["thinking"]);
        Assert.True((bool)json["done"]!);
        Assert.Equal(2, (int)json["eval_count"]!);

        (_, _, body) = await Call("/api/chat", new
        {
            model = "google/gemma-4-26b-a4b",
            stream = false,
            think = false,
            messages = new[] { new { role = "user", content = "hi" } },
        });
        Assert.Null(JsonNode.Parse(body)!["message"]!["thinking"]);
    }

    [Fact]
    public async Task Images_tools_and_tool_results_are_translated_to_openai()
    {
        await Call("/api/chat", new
        {
            model = "fake-tools",
            stream = false,
            format = new { type = "object", properties = new { city = new { type = "string" } } },
            tools = new[]
            {
                new { type = "function", function = new { name = "get_weather", description = "Weather", parameters = new { type = "object" } } },
            },
            messages = new object[]
            {
                new { role = "system", content = "be brief" },
                new { role = "user", content = "what is this?", images = new[] { "/9j/4AAQSkZJRg==", "iVBORw0KGgo=" } },
                new
                {
                    role = "assistant", content = "",
                    tool_calls = new[] { new { function = new { name = "get_weather", arguments = new { city = "Wien" } } } },
                },
                new { role = "tool", tool_name = "get_weather", content = "sunny" },
            },
        });

        var upstream = LastUpstream("POST /v1/chat/completions");
        var messages = upstream["messages"]!.AsArray();
        Assert.Equal("be brief", (string?)messages[0]!["content"]);
        var parts = messages[1]!["content"]!.AsArray();
        Assert.Equal("what is this?", (string?)parts[0]!["text"]);
        Assert.Equal("data:image/jpeg;base64,/9j/4AAQSkZJRg==", (string?)parts[1]!["image_url"]!["url"]);
        Assert.Equal("data:image/png;base64,iVBORw0KGgo=", (string?)parts[2]!["image_url"]!["url"]);
        var call = messages[2]!["tool_calls"]![0]!;
        Assert.Equal("function", (string?)call["type"]);
        Assert.Equal("{\"city\":\"Wien\"}", (string?)call["function"]!["arguments"]);
        Assert.Equal((string?)call["id"], (string?)messages[3]!["tool_call_id"]);
        Assert.Equal("get_weather", (string?)upstream["tools"]![0]!["function"]!["name"]);
        Assert.Equal("json_schema", (string?)upstream["response_format"]!["type"]);
        Assert.Equal("object", (string?)upstream["response_format"]!["json_schema"]!["schema"]!["type"]);
    }

    [Fact]
    public async Task Streamed_tool_call_fragments_become_one_ollama_tool_call()
    {
        var (_, _, body) = await Call("/api/chat", new
        {
            model = "fake-tools",
            messages = new[] { new { role = "user", content = "weather in Wien?" } },
        });

        var lines = Lines(body);
        Assert.Equal("user wants weather", (string?)lines[0]["message"]!["thinking"]);
        var withCalls = Assert.Single(lines, l => l["message"]?["tool_calls"] is not null);
        var fn = withCalls["message"]!["tool_calls"]![0]!["function"]!;
        Assert.Equal("get_weather", (string?)fn["name"]);
        Assert.Equal("Wien", (string?)fn["arguments"]!["city"]);
        Assert.True((bool)lines[^1]["done"]!);
        Assert.Equal("stop", (string?)lines[^1]["done_reason"]);

        (_, _, body) = await Call("/api/chat", new
        {
            model = "fake-tools",
            stream = false,
            messages = new[] { new { role = "user", content = "weather in Wien?" } },
        });
        var whole = JsonNode.Parse(body)!["message"]!["tool_calls"]![0]!["function"]!;
        Assert.Equal("Wien", (string?)whole["arguments"]!["city"]);
    }

    [Fact]
    public async Task Generate_maps_to_chat_and_raw_maps_to_completions()
    {
        var (status, _, body) = await Call("/api/generate", new
        {
            model = "google/gemma-4-26b-a4b",
            prompt = "tell me",
            system = "you are terse",
            format = "json",
        });
        Assert.Equal(HttpStatusCode.OK, status);
        var lines = Lines(body);
        Assert.Equal("echo: tell me", string.Concat(lines.Select(l => (string?)l["response"])));
        Assert.All(lines, l => Assert.Null(l["message"]));
        var upstream = LastUpstream("POST /v1/chat/completions");
        Assert.Equal("system", (string?)upstream["messages"]![0]!["role"]);
        Assert.Equal("tell me", (string?)upstream["messages"]![1]!["content"]);
        Assert.Equal("json_schema", (string?)upstream["response_format"]!["type"]);

        (status, _, body) = await Call("/api/generate", new
        {
            model = "google/gemma-4-26b-a4b",
            prompt = "<s>raw",
            raw = true,
            stream = false,
        });
        Assert.Equal(HttpStatusCode.OK, status);
        var json = JsonNode.Parse(body)!;
        Assert.Equal("echo: <s>raw", (string?)json["response"]);
        Assert.Equal("length", (string?)json["done_reason"]);
        Assert.Equal("<s>raw", (string?)LastUpstream("POST /v1/completions")["prompt"]);
    }

    [Fact]
    public async Task Empty_prompt_answers_load_without_calling_llmster()
    {
        var before = _fake.Requests.Count;
        var (_, _, body) = await Call("/api/generate", new { model = "google/gemma-4-26b-a4b" });
        Assert.Equal("load", (string?)Lines(body).Single()["done_reason"]);
        (_, _, body) = await Call("/api/chat", new { model = "google/gemma-4-26b-a4b", messages = Array.Empty<object>(), stream = false });
        Assert.Equal("load", (string?)JsonNode.Parse(body)!["done_reason"]);
        Assert.Equal(before, _fake.Requests.Count);
    }

    [Fact]
    public async Task Embed_and_legacy_embeddings()
    {
        var (status, _, body) = await Call("/api/embed", new { model = "text-embedding-nomic", input = new[] { "a", "b" } });
        Assert.Equal(HttpStatusCode.OK, status);
        var json = JsonNode.Parse(body)!;
        Assert.Equal("text-embedding-nomic", (string?)json["model"]);
        var embeddings = json["embeddings"]!.AsArray();
        Assert.Equal(2, embeddings.Count);
        Assert.Equal(0.5, (double)embeddings[0]![0]!); // sorted by index, not by arrival
        Assert.Equal(1.5, (double)embeddings[1]![0]!);
        Assert.Equal(5, (int)json["prompt_eval_count"]!);

        (_, _, body) = await Call("/api/embeddings", new { model = "text-embedding-nomic", prompt = "a" });
        Assert.Equal(0.5, (double)JsonNode.Parse(body)!["embedding"]![0]!);
        Assert.Equal("a", (string?)LastUpstream("POST /v1/embeddings")["input"]);
    }

    [Fact]
    public async Task Show_describes_the_model_from_lm_studios_list()
    {
        var (status, _, body) = await Call("/api/show", new { model = "google/gemma-4-26b-a4b" });
        Assert.Equal(HttpStatusCode.OK, status);
        var json = JsonNode.Parse(body)!;
        Assert.Equal("gemma4", (string?)json["details"]!["family"]);
        Assert.Equal("Q4_K_M", (string?)json["details"]!["quantization_level"]);
        Assert.Equal(262144, (int)json["model_info"]!["gemma4.context_length"]!);
        Assert.Equal(["completion", "tools", "vision", "thinking"],
            json["capabilities"]!.AsArray().Select(c => (string?)c));

        (_, _, body) = await Call("/api/show", new { model = "text-embedding-nomic" });
        Assert.Equal(["embedding"], JsonNode.Parse(body)!["capabilities"]!.AsArray().Select(c => (string?)c));

        (status, _, body) = await Call("/api/show", new { model = "nope" });
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("model 'nope' not found", (string?)JsonNode.Parse(body)!["error"]);
    }

    [Fact]
    public async Task Upstream_errors_become_ollama_errors_and_bad_bodies_get_400()
    {
        var (status, _, body) = await Call("/api/chat", new
        {
            model = "fake-fail",
            messages = new[] { new { role = "user", content = "boom" } },
        });
        Assert.Equal(HttpStatusCode.InternalServerError, status);
        Assert.Equal("model crashed while reading: boom", (string?)JsonNode.Parse(body)!["error"]);

        using var res = await _backend.SendAsync("POST", "/api/chat", "application/json",
            Encoding.UTF8.GetBytes("{not json"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        (status, _, _) = await Call("/api/chat", new { messages = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task OpenAi_calls_pass_through_with_the_api_token()
    {
        var (status, type, body) = await Call("/v1/chat/completions", new
        {
            model = "google/gemma-4-26b-a4b",
            stream = true,
            messages = new[] { new { role = "user", content = "hey" } },
        });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("text/event-stream", type);
        Assert.Contains("data: [DONE]", body);
    }

    [Fact]
    public async Task Abandoning_the_stream_cancels_the_llmster_call()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var res = await _backend.SendAsync("POST", "/api/chat", "application/json",
            JsonSerializer.SerializeToUtf8Bytes(new { model = "fake-slow", messages = new[] { new { role = "user", content = "go" } } }),
            cts.Token);
        var stream = await res.Content.ReadAsStreamAsync(Ct);
        Assert.True(await stream.ReadAsync(new byte[256], Ct) > 0);
        await _fake.SlowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        await cts.CancelAsync();
        res.Dispose();
        await _fake.SlowAborted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }
}
