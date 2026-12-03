using System.Net;
using System.Text.Json;
using Auxim.Core.Runtime;
using Xunit;

namespace Auxim.Agent.Tests;

public sealed class AgentClientTests
{
    [Fact]
    public async Task OpenAiCompatibleClientSerializesEmptyMessageContent()
    {
        var handler = new CaptureHandler();
        var http = new HttpClient(handler);
        var client = new OpenAiCompatibleAgentClient("https://example.test/v1", "test-key", "test-model", http);

        await client.CompleteWithToolsAsync(
            [
                new AgentMessage("assistant", "")
                {
                    ToolCalls =
                    [
                        new ToolCallRequest("call-1", "echo", "{}"),
                    ],
                },
            ],
            [],
            CancellationToken.None);

        using var document = JsonDocument.Parse(handler.RequestBody);
        var message = document.RootElement.GetProperty("messages")[0];
        Assert.True(message.TryGetProperty("content", out var content));
        Assert.Equal("", content.GetString());
    }

    [Fact]
    public async Task OpenAiCompatibleClientStreamsContentDeltas()
    {
        var handler = new CaptureHandler("""
            data: {"choices":[{"delta":{"content":"hel"}}]}

            data: {"choices":[{"delta":{"content":"lo"}}]}

            data: [DONE]

            """);
        var http = new HttpClient(handler);
        var client = new OpenAiCompatibleAgentClient("https://example.test/v1", "test-key", "test-model", http);
        var deltas = new List<string>();

        var result = await client.CompleteWithToolsStreamingAsync(
            [new AgentMessage("user", "hello")],
            [],
            (delta, _) =>
            {
                deltas.Add(delta);
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        using var document = JsonDocument.Parse(handler.RequestBody);
        Assert.True(document.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal(["hel", "lo"], deltas);
        Assert.Equal("hello", result.Content);
        Assert.Empty(result.ToolCalls);
    }

    [Fact]
    public async Task OpenAiCompatibleClientStreamsToolCallDeltas()
    {
        var handler = new CaptureHandler("""
            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call-1","type":"function","function":{"name":"file."}}]}}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"read","arguments":"{\"path\":"}}]}}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"/workspace/README.md\"}"}}]}}]}

            data: [DONE]

            """);
        var http = new HttpClient(handler);
        var client = new OpenAiCompatibleAgentClient("https://example.test/v1", "test-key", "test-model", http);

        var result = await client.CompleteWithToolsStreamingAsync(
            [new AgentMessage("user", "read README")],
            [],
            (_, _) => ValueTask.CompletedTask,
            CancellationToken.None);

        var call = Assert.Single(result.ToolCalls);
        Assert.Equal("call-1", call.Id);
        Assert.Equal("file.read", call.Name);
        Assert.Equal("{\"path\":\"/workspace/README.md\"}", call.ArgumentsJson);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HttpPaymentErrorPreservesFullDetailsAndRedactsCredentials(bool streaming)
    {
        const string credential = "fixture-configured-key";
        var details = string.Join('\n', Enumerable.Repeat("基本套餐 · Basic plan 🙂", 40));
        var body = $"\u001b[2JPayment required\n{details}\nEcho {credential}\n"
            + "Authorization: Bearer fixture-header-value\n\"api_key\":\"fixture-body-value\"\nEnd of details";
        using var http = new HttpClient(new CaptureHandler(body, HttpStatusCode.PaymentRequired));
        var client = new OpenAiCompatibleAgentClient("https://example.test/v1", credential, "test-model", http);
        AgentMessage[] messages = [new("user", "hello")];

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => streaming
            ? client.CompleteWithToolsStreamingAsync(messages, [], (_, _) => ValueTask.CompletedTask, default)
            : client.CompleteWithToolsAsync(messages, [], default));

        Assert.StartsWith("Model request failed with HTTP 402: Payment required\n", error.Message);
        Assert.Contains(details, error.Message);
        Assert.EndsWith("End of details", error.Message);
        Assert.DoesNotContain("fixture-", error.Message);
        Assert.DoesNotContain('\u001b', error.Message);
        Assert.Contains("Authorization: Bearer [redacted]", error.Message);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        private readonly string _responseBody;
        private readonly HttpStatusCode _status;

        public CaptureHandler(string? responseBody = null, HttpStatusCode status = HttpStatusCode.OK)
        {
            _status = status;
            _responseBody = responseBody ?? """
                {
                  "choices": [
                    {
                      "message": {
                        "role": "assistant",
                        "content": "done"
                      }
                    }
                  ]
                }
                """;
        }

        public string RequestBody { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(_status)
            {
                Content = new StringContent(_responseBody),
            };
        }
    }
}
