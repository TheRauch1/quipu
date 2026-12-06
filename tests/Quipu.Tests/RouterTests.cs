using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Quipu.Services;

namespace Quipu.Tests;

public sealed class RequestModelTests
{
    private static string? Read(string json) => RequestModel.Read(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void Finds_the_model_after_nested_fields() =>
        Assert.Equal("qwen4-35b-a3b", Read("""{"messages":[{"role":"user","content":[{"type":"text","text":"\"model\": no"}]}],"stream":true,"model":"qwen4-35b-a3b"}"""));

    [Fact]
    public void Ignores_a_model_field_inside_nested_objects() =>
        Assert.Null(Read("""{"metadata":{"model":"inner"},"messages":[]}"""));

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[\"model\"]")]
    [InlineData("""{"model":42}""")]
    [InlineData("""{"model":"x" """)] // cut off, but the model came first
    public void Returns_null_or_the_value_for_odd_bodies(string body)
    {
        var result = Read(body);
        Assert.True(result is null || result == "x");
    }
}

public sealed class CapabilityStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("quipu-caps-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private const string Props = """
        {
          "modalities": { "vision": true, "audio": false },
          "default_generation_settings": { "n_ctx": 131072 },
          "chat_template_caps": {
            "supports_preserve_reasoning": true,
            "supports_reasoning_effort": true,
            "reasoning_effort_levels": ["low", "high", "xhigh"]
          }
        }
        """;

    [Fact]
    public void Reads_vision_reasoning_and_effort_levels()
    {
        var caps = CapabilityStore.Parse(JsonNode.Parse(Props)!, "k");
        Assert.True(caps.Vision);
        Assert.True(caps.Reasoning);
        Assert.Equal(["low", "high", "xhigh"], caps.EffortLevels);
        Assert.Equal(131072, caps.ContextSize);
    }

    [Fact]
    public void A_model_without_template_caps_does_not_reason()
    {
        var caps = CapabilityStore.Parse(JsonNode.Parse("""{"modalities":{"vision":false}}""")!, "k");
        Assert.False(caps.Vision);
        Assert.False(caps.Reasoning);
        Assert.Empty(caps.EffortLevels);
        Assert.Null(caps.ContextSize);
    }

    [Fact]
    public async Task Remembers_results_across_restarts_while_the_files_are_the_same()
    {
        var path = Path.Combine(_dir, "capabilities.json");
        var store = new CapabilityStore(path, new PropsHttp(Props), NullLogger<CapabilityStore>.Instance);
        Assert.NotNull(await store.ProbeAsync("http://127.0.0.1:8082", "qwen4", "model.gguf|mmproj.gguf", TestContext.Current.CancellationToken));

        var reloaded = new CapabilityStore(path, new PropsHttp(Props), NullLogger<CapabilityStore>.Instance);
        Assert.True(reloaded.Get("QWEN4", "model.gguf|mmproj.gguf")?.Reasoning);
        Assert.Null(reloaded.Get("qwen4", "other.gguf|mmproj.gguf")); // file changed: needs a new probe
    }

    private sealed class PropsHttp(string body) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(body));

        private sealed class Handler(string body) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
