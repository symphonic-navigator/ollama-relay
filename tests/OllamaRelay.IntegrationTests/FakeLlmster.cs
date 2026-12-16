using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OllamaRelay.IntegrationTests;

/// <summary>
/// Stand-in for llmster (LM Studio's daemon): LM Studio's model list plus OpenAI compatible endpoints, and no
/// Ollama endpoints at all. Echoes the prompt like <see cref="FakeOllama"/>. Model "fake-slow" streams until the
/// caller goes away, "fake-tools" answers with a streamed tool call, "fake-fail" returns a 500 quoting the prompt.
/// When <see cref="RequiredToken"/> is set, every call without that bearer token gets a 401.
/// </summary>
public sealed class FakeLlmster : IAsyncDisposable
{
    private readonly WebApplication _app;

    private FakeLlmster(WebApplication app) => _app = app;

    public ConcurrentQueue<(string Path, JsonObject? Body)> Requests { get; } = new();

    public string? RequiredToken { get; set; }

    public TaskCompletionSource SlowAborted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource SlowStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Uri Url => new(_app.Urls.First());

    public static async Task<FakeLlmster> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var fake = new FakeLlmster(app);
        fake.Map(app);
        await app.StartAsync();
        return fake;
    }

    private void Map(WebApplication app)
    {
        app.Use(async (http, next) =>
        {
            if (RequiredToken is not null && http.Request.Headers.Authorization != "Bearer " + RequiredToken)
            {
                http.Response.StatusCode = 401;
                await http.Response.WriteAsJsonAsync(new { error = "unauthorized" });
                return;
            }

            await next(http);
        });

        app.MapGet("/api/v1/models", () => Results.Text("""
            {"models":[
              {"type":"llm","publisher":"google","key":"google/gemma-4-26b-a4b","display_name":"Gemma 4 26B A4B",
               "architecture":"gemma4","quantization":{"name":"Q4_K_M","bits_per_weight":4},"size_bytes":17990911801,
               "params_string":"26B-A4B","loaded_instances":[{"id":"google/gemma-4-26b-a4b","config":{"context_length":8192}}],
               "max_context_length":262144,"format":"gguf",
               "capabilities":{"vision":true,"trained_for_tool_use":true,"reasoning":{"allowed_options":["off","on"],"default":"on"}}},
              {"type":"llm","key":"fake-slow","architecture":"llama","quantization":null,"size_bytes":1,"params_string":"1B",
               "loaded_instances":[],"max_context_length":4096,"format":"gguf"},
              {"type":"llm","key":"fake-tools","architecture":"qwen3","size_bytes":1,"loaded_instances":[],"format":"gguf",
               "capabilities":{"vision":false,"trained_for_tool_use":true}},
              {"type":"llm","key":"fake-fail","architecture":"llama","size_bytes":1,"loaded_instances":[],"format":"gguf"},
              {"type":"embedding","key":"text-embedding-nomic","architecture":"nomic-bert","size_bytes":84,"loaded_instances":[],"format":"gguf"},
              {"type":"decision","key":"some-decision-model","size_bytes":1,"loaded_instances":[]}
            ]}
            """, "application/json"));

        app.MapPost("/v1/chat/completions", async (HttpContext http) => await Complete(http, chat: true));
        app.MapPost("/v1/completions", async (HttpContext http) => await Complete(http, chat: false));
        app.MapPost("/v1/embeddings", async (HttpContext http) =>
        {
            var body = await Record(http);
            var count = body?["input"] is JsonArray a ? a.Count : 1;
            return Results.Ok(new
            {
                @object = "list",
                model = (string?)body?["model"],
                data = Enumerable.Range(0, count).Reverse()
                    .Select(i => new { @object = "embedding", index = i, embedding = new[] { i + 0.5, 0.25 } }),
                usage = new { prompt_tokens = 5, total_tokens = 5 },
            });
        });

        // Anything else, Ollama's endpoints included, does not exist on llmster.
        app.MapFallback(async (HttpContext http) =>
        {
            await Record(http);
            return Results.Json(new { error = "Unexpected endpoint or method." }, statusCode: 404);
        });
    }

    private async Task<JsonObject?> Record(HttpContext http)
    {
        JsonObject? body = null;
        try
        {
            body = await JsonNode.ParseAsync(http.Request.Body) as JsonObject;
        }
        catch (JsonException)
        {
            // Not JSON.
        }

        Requests.Enqueue((http.Request.Method + " " + http.Request.Path, body));
        return body;
    }

    private static string PromptOf(JsonObject? body)
    {
        if (body?["messages"] is not JsonArray { Count: > 0 } messages)
        {
            return (string?)body?["prompt"] ?? "";
        }

        var content = messages[^1]?["content"];
        return content is JsonArray parts
            ? string.Concat(parts.Select(p => (string?)p?["text"] ?? ""))
            : (string?)content ?? "";
    }

    private async Task Complete(HttpContext http, bool chat)
    {
        var body = await Record(http);
        var model = (string?)body?["model"] ?? "";
        var prompt = PromptOf(body);
        var stream = body?["stream"] is JsonValue v && v.GetValue<bool>();
        var usage = new { prompt_tokens = 11, completion_tokens = 2, total_tokens = 13 };

        if (model == "fake-fail")
        {
            http.Response.StatusCode = 500;
            await http.Response.WriteAsJsonAsync(new { error = new { message = "model crashed while reading: " + prompt } });
            return;
        }

        if (model == "fake-slow")
        {
            http.Response.ContentType = "text/event-stream";
            SlowStarted.TrySetResult();
            try
            {
                while (!http.RequestAborted.IsCancellationRequested)
                {
                    await Event(http, model, new { choices = new[] { new { index = 0, delta = new { content = "." } } } });
                    await Task.Delay(50, http.RequestAborted);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
            }

            SlowAborted.TrySetResult();
            return;
        }

        if (model == "fake-tools")
        {
            if (!stream)
            {
                await http.Response.WriteAsJsonAsync(new
                {
                    choices = new[]
                    {
                        new
                        {
                            index = 0, finish_reason = "tool_calls",
                            message = new
                            {
                                role = "assistant", content = "",
                                tool_calls = new[] { new { id = "call_7", type = "function", function = new { name = "get_weather", arguments = "{\"city\":\"Wien\"}" } } },
                            },
                        },
                    },
                    usage,
                });
                return;
            }

            http.Response.ContentType = "text/event-stream";
            await Event(http, model, new { choices = new[] { new { index = 0, delta = (object)new { reasoning_content = "user wants weather" } } } });
            await Event(http, model, new { choices = new[] { new { index = 0, delta = (object)new { tool_calls = new[] { new { index = 0, id = "call_7", type = "function", function = new { name = "get_weather", arguments = "{\"ci" } } } } } } });
            await Event(http, model, new { choices = new[] { new { index = 0, delta = (object)new { tool_calls = new[] { new { index = 0, function = new { arguments = "ty\":\"Wien\"}" } } } } } } });
            await Event(http, model, new { choices = new[] { new { index = 0, delta = (object)new { }, finish_reason = (string?)"tool_calls" } } });
            await Event(http, model, new { choices = Array.Empty<object>(), usage });
            await http.Response.WriteAsync("data: [DONE]\n\n");
            return;
        }

        var words = new[] { "echo:", " " + prompt };
        if (!stream)
        {
            await http.Response.WriteAsJsonAsync(chat
                ? new
                {
                    choices = new object[] { new { index = 0, message = new { role = "assistant", content = string.Concat(words), reasoning_content = "hmm" }, finish_reason = "stop" } },
                    usage,
                }
                : new
                {
                    choices = new object[] { new { index = 0, text = string.Concat(words), finish_reason = "length" } },
                    usage,
                });
            return;
        }

        http.Response.ContentType = "text/event-stream";
        foreach (var w in words)
        {
            await Event(http, model, chat
                ? new { choices = new object[] { new { index = 0, delta = new { content = w } } } }
                : new { choices = new object[] { new { index = 0, text = w } } });
        }

        await Event(http, model, new { choices = new object[] { new { index = 0, delta = new { }, finish_reason = "stop" } } });
        if (body?["stream_options"]?["include_usage"] is JsonValue iu && iu.GetValue<bool>())
        {
            await Event(http, model, new { choices = Array.Empty<object>(), usage });
        }

        await http.Response.WriteAsync("data: [DONE]\n\n");
    }

    private static async Task Event(HttpContext http, string model, object payload)
    {
        var json = JsonSerializer.SerializeToNode(payload)!.AsObject();
        json["model"] = model;
        await http.Response.WriteAsync($"data: {json.ToJsonString()}\n\n", http.RequestAborted);
        await http.Response.Body.FlushAsync(http.RequestAborted);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
