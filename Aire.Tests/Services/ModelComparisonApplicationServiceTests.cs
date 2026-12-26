using Aire.AppLayer.Chat;
using Aire.Data;
using Aire.Providers;
using System.Net;
using System.Net.Sockets;
using System.IO;
using System.Text;
using System.Collections.Concurrent;
using System.Text.Json;
using Xunit;

namespace Aire.Tests.Services;

public sealed class ModelComparisonApplicationServiceTests
{
    private static Provider Row(int id, string baseUrl, string model = "gpt-4o-mini") => new()
    {
        Id = id, Name = $"Provider {id}", Type = "OpenAI", Model = model,
        ApiKey = "test-key", BaseUrl = baseUrl
    };

    [Fact]
    public async Task CompareAsync_UsesFreshApiProviders_AndSendsOnlyIdenticalPrompt()
    {
        const string answerA = "answer A";
        const string answerB = "answer B";
        using var a = new LoopbackChatServer(200, Reply(answerA));
        using var b = new LoopbackChatServer(200, Reply(answerB));
        var groq = Row(3, b.BaseUrl, "llama-3.3-70b-versatile");
        groq.Type = "Groq";
        var rows = new[] { Row(7, a.BaseUrl), groq };
        var service = new ModelComparisonApplicationService();

        var results = await service.CompareAsync(rows, [3, 7], "Same prompt", CancellationToken.None);

        Assert.Equal(new[] { 3, 7 }, results.Select(x => x.ProviderId));
        Assert.Equal(new[] { answerB, answerA }, results.Select(x => x.Content));
        Assert.All(results, x => { Assert.True(x.IsSuccess); Assert.Equal(17, x.TokensUsed); });
        Assert.Equal("llama-3.3-70b-versatile", results[0].Model);
        Assert.Equal("gpt-4o-mini", results[1].Model);
        AssertRequest(Assert.Single(a.RequestBodies), "gpt-4o-mini");
        AssertRequest(Assert.Single(b.RequestBodies), "llama-3.3-70b-versatile");
    }

    [Fact]
    public async Task CompareAsync_ThreeProviders_PreservesSelectionOrder()
    {
        using var a = new LoopbackChatServer(200, Reply("A"));
        using var b = new LoopbackChatServer(200, Reply("B"));
        using var c = new LoopbackChatServer(200, Reply("C"));
        var result = await new ModelComparisonApplicationService().CompareAsync(
            [Row(1, a.BaseUrl), Row(2, b.BaseUrl), Row(3, c.BaseUrl)], [3, 1, 2], "Same prompt", CancellationToken.None);
        Assert.Equal(new[] { "C", "A", "B" }, result.Select(x => x.Content));
        Assert.All(result, x => Assert.True(x.IsSuccess));
        Assert.Single(a.RequestBodies);
        Assert.Single(b.RequestBodies);
        Assert.Single(c.RequestBodies);
    }

    [Fact]
    public async Task CompareAsync_OneProviderFails_OtherResponseStillReturned()
    {
        using var okay = new LoopbackChatServer(200, Reply("answer"));
        using var failing = new LoopbackChatServer(401,
            """{"error":{"message":"sensitive error","type":"invalid_request_error"}}""");
        var results = await new ModelComparisonApplicationService().CompareAsync(
            [Row(1, failing.BaseUrl), Row(2, okay.BaseUrl)], [1, 2], "Same prompt", CancellationToken.None);
        Assert.False(results[0].IsSuccess);
        Assert.Equal("Provider request failed.", results[0].ErrorMessage);
        Assert.Empty(results[0].Content);
        Assert.True(results[1].IsSuccess);
        Assert.Equal("answer", results[1].Content);
    }

    [Fact]
    public async Task CompareAsync_InvalidSelection_DoesNotStartAnyProviderRequest()
    {
        using var server = new LoopbackChatServer(200, Reply("answer"));
        var valid = Row(1, server.BaseUrl);
        var disabled = Row(2, server.BaseUrl);
        disabled.IsEnabled = false;
        var cli = Row(3, server.BaseUrl);
        cli.Type = "Codex";
        var google = Row(4, server.BaseUrl);
        google.Type = "GoogleAI";
        int created = 0;
        var service = new ModelComparisonApplicationService(_ => { created++; return new OpenAiProvider(); });
        var rows = new[] { valid, disabled, cli, google };
        foreach (var ids in new[] { new[] { 1 }, new[] { 1, 2, 3, 4 }, new[] { 1, 1 }, new[] { 1, 2 }, new[] { 1, 3 }, new[] { 1, 4 }, new[] { 1, 999 } })
            await Assert.ThrowsAsync<ArgumentException>(() => service.CompareAsync(rows, ids, "Same prompt", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CompareAsync(rows, [1, 2], " ", CancellationToken.None));
        Assert.Equal(0, created);
        Assert.Empty(server.RequestBodies);
    }

    [Fact]
    public async Task CompareAsync_AlreadyCancelled_DoesNotCreateProviders()
    {
        var service = new ModelComparisonApplicationService(_ => throw new InvalidOperationException("Unexpected provider creation"));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CompareAsync(
            [Row(1, "http://127.0.0.1:1"), Row(2, "http://127.0.0.1:1")], [1, 2], "Same prompt", cancelled.Token));
    }

    [Fact]
    public async Task CompareAsync_InitializationFailure_Isolated_AndAllRuntimesDisposed()
    {
        using var server = new LoopbackChatServer(200, Reply("answer"));
        var failing = new TrackedProvider(failInitialization: true);
        var okay = new TrackedProvider(failInitialization: false);
        var service = new ModelComparisonApplicationService(row => row.Id == 1 ? failing : okay);
        var results = await service.CompareAsync([Row(1, server.BaseUrl), Row(2, server.BaseUrl)],
            [1, 2], "Same prompt", CancellationToken.None);
        Assert.False(results[0].IsSuccess);
        Assert.True(results[1].IsSuccess);
        Assert.True(failing.Disposed);
        Assert.True(okay.Disposed);
        Assert.Single(server.RequestBodies);
    }

    private sealed class TrackedProvider(bool failInitialization) : OpenAiProvider
    {
        public bool Disposed { get; private set; }
        public override void Initialize(ProviderConfig config)
        {
            base.Initialize(config);
            if (failInitialization) throw new InvalidOperationException("Initialization failed after SDK client creation.");
        }
        public override void Dispose()
        {
            base.Dispose();
            Disposed = true;
        }
    }

    private static string Reply(string text) => JsonSerializer.Serialize(new
    {
        id = "test-id", @object = "chat.completion", created = 1,
        choices = new[] { new { index = 0, message = new { role = "assistant", content = text }, finish_reason = "stop" } },
        usage = new { prompt_tokens = 10, completion_tokens = 7, total_tokens = 17 }
    });

    private static void AssertRequest(string body, string expectedModel)
    {
        Assert.DoesNotContain("test-key", body, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal(expectedModel, root.GetProperty("model").GetString());
        Assert.Equal(1024, root.GetProperty("max_tokens").GetInt32());
        Assert.True(!root.TryGetProperty("tools", out var tools) || tools.ValueKind == JsonValueKind.Null || tools.GetArrayLength() == 0);
        var message = Assert.Single(root.GetProperty("messages").EnumerateArray());
        Assert.Equal("user", message.GetProperty("role").GetString());
        Assert.Equal("Same prompt", message.GetProperty("content").GetString());
    }
    // HttpListener decodes the SDK's chunked request bodies before inspecting the prompt.
    private sealed class LoopbackChatServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;
        public string BaseUrl { get; }
        public ConcurrentQueue<string> RequestBodies { get; } = new();

        public LoopbackChatServer(int status, string responseJson)
        {
            using var portSelector = new TcpListener(IPAddress.Loopback, 0);
            portSelector.Start();
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)portSelector.LocalEndpoint).Port}";
            portSelector.Stop();
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            _loop = ServeAsync(status, responseJson);
        }

        private async Task ServeAsync(int status, string responseJson)
        {
            try
            {
                while (_listener.IsListening)
                {
                    var context = await _listener.GetContextAsync();
                    using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
                    RequestBodies.Enqueue(await reader.ReadToEndAsync());
                    var body = Encoding.UTF8.GetBytes(responseJson);
                    context.Response.StatusCode = status;
                    context.Response.ContentType = "application/json";
                    context.Response.ContentLength64 = body.Length;
                    await context.Response.OutputStream.WriteAsync(body);
                    context.Response.Close();
                }
            }
            catch (HttpListenerException) when (!_listener.IsListening) { }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            _listener.Close();
            _loop.GetAwaiter().GetResult();
        }
    }
}
