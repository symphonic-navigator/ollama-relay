using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using MongoDB.Bson;
using MongoDB.Driver;

namespace OllamaRelay.IntegrationTests;

/// <summary>Relay + node agent with the llmster backend: clients use both dialects as with an Ollama node.</summary>
[Collection("relay")]
public sealed class LlmsterNodeTests(MongoFixture mongo) : IAsyncLifetime
{
    private Stack _stack = null!;
    private Stack.UserHandle _bob = null!;

    public async ValueTask InitializeAsync()
    {
        _stack = await Stack.StartAsync(mongo);
        await _stack.UseLlmsterAsync();
        await _stack.StartNodeAsync(name: "lmbox");
        await _stack.PublishAsync("google/gemma-4-26b-a4b", "gemma");
        await _stack.PublishAsync("fake-slow", "slow");
        await _stack.PublishAsync("fake-fail", "broken");
        await _stack.PublishAsync("text-embedding-nomic", "embedder");
        _bob = await _stack.CreateUserAsync("bob", "gemma", "slow", "broken", "embedder");
    }

    public async ValueTask DisposeAsync() => await _stack.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpRequestMessage Api(string path, object body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bob.ApiKey);
        return req;
    }

    [Fact]
    public async Task Native_ollama_chat_works_on_an_llmster_node_with_alias_and_usage()
    {
        using var req = Api("/api/chat", new { model = "gemma", messages = new[] { new { role = "user", content = "hello" } } });
        using var res = await _stack.Http.SendAsync(req, Ct);
        var body = await res.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("application/x-ndjson", res.Content.Headers.ContentType?.MediaType);
        var lines = body.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToList();
        Assert.All(lines, l => Assert.Equal("gemma", (string?)l["model"]));
        Assert.Equal("echo: hello", string.Concat(lines.Select(l => (string?)l["message"]?["content"])));
        Assert.DoesNotContain("google/", body);
        Assert.Equal("google/gemma-4-26b-a4b",
            (string?)_stack.Llmster!.Requests.Last(r => r.Path == "POST /v1/chat/completions").Body!["model"]);

        await Stack.WaitForAsync(async () =>
            await _stack.Store.UsageRecords.Find(r => r.Alias == "gemma").AnyAsync(Ct));
        var record = await _stack.Store.UsageRecords.Find(r => r.Alias == "gemma").FirstAsync(Ct);
        Assert.Equal("ok", record.Outcome);
        Assert.Equal(11, record.PromptTokens);
        Assert.Equal(2, record.CompletionTokens);
        Assert.Equal("lmbox", record.NodeName);
    }

    [Fact]
    public async Task OpenAi_dialect_passes_through_and_admin_sees_the_backend()
    {
        using var req = Api("/v1/chat/completions", new
        {
            model = "gemma", stream = true, messages = new[] { new { role = "user", content = "hi" } },
        });
        using var res = await _stack.Http.SendAsync(req, Ct);
        var body = await res.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("\"model\":\"gemma\"", body);

        var nodes = await _stack.GetJson("/mgmt/admin/nodes", _stack.AdminToken);
        var node = nodes["nodes"]!.AsArray().Single()!;
        Assert.Equal("llmster", (string?)node["backend"]);
        Assert.Equal("google/gemma-4-26b-a4b", (string?)node["loaded"]![0]!["name"]);
    }

    [Fact]
    public async Task Client_disconnect_cancels_the_llmster_call()
    {
        using var cts = new CancellationTokenSource();
        using var req = Api("/api/chat", new { model = "slow", messages = new[] { new { role = "user", content = "go" } } });
        var res = await _stack.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        var stream = await res.Content.ReadAsStreamAsync(Ct);
        Assert.True(await stream.ReadAsync(new byte[256], Ct) > 0);
        await _stack.Llmster!.SlowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        await cts.CancelAsync();
        res.Dispose();
        await _stack.Llmster.SlowAborted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task Canary_never_reaches_logs_or_database_through_the_emulation()
    {
        var canary = "CANARY-" + Guid.NewGuid().ToString("N");
        var messages = new[] { new { role = "user", content = canary } };

        async Task<string> Send(string path, object body)
        {
            using var req = Api(path, body);
            using var res = await _stack.Http.SendAsync(req, Ct);
            return await res.Content.ReadAsStringAsync(Ct);
        }

        Assert.Contains(canary, await Send("/api/chat", new { model = "gemma", messages }));
        Assert.Contains(canary, await Send("/api/chat", new { model = "gemma", stream = false, messages }));
        Assert.Contains(canary, await Send("/api/generate", new { model = "gemma", prompt = canary }));
        Assert.Contains(canary, await Send("/api/generate", new { model = "gemma", prompt = canary, raw = true }));
        Assert.Contains(canary, await Send("/api/chat", new { model = "broken", messages }));
        await Send("/api/embed", new { model = "embedder", input = canary });
        await Send("/api/embeddings", new { model = "embedder", prompt = canary });
        await Send("/api/show", new { model = "gemma", system = canary });

        await Task.Delay(1500, Ct);
        Assert.DoesNotContain(canary, _stack.RelayLogs.All);
        Assert.DoesNotContain(canary, _stack.NodeLogs.All);
        Assert.Contains("POST /api/chat", _stack.NodeLogs.All);

        var db = new MongoClient(_stack.MongoUrl).GetDatabase(_stack.Database);
        foreach (var name in await (await db.ListCollectionNamesAsync(cancellationToken: Ct)).ToListAsync(Ct))
        {
            foreach (var doc in await db.GetCollection<BsonDocument>(name).Find(FilterDefinition<BsonDocument>.Empty)
                         .ToListAsync(Ct))
            {
                Assert.DoesNotContain(canary, doc.ToJson());
            }
        }
    }
}
