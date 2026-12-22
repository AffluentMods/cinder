using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Cinder.AI;
using FluentAssertions;
using Xunit;

namespace Cinder.Libs.Tests;

/// <summary>What each provider sends, and what it makes of the answer, against recorded wire formats.</summary>
public sealed class AiTurnTests
{
    private sealed class Stub(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<JsonNode> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (request.Content is not null)
            {
                Bodies.Add(JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))!);
            }
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };
        }
    }

    /// <summary>A server that accepts the request, sends one line and then says nothing more.</summary>
    private sealed class SilentStub(string firstLine) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new Stalling(Encoding.UTF8.GetBytes(firstLine))),
            });

        private sealed class Stalling(byte[] first) : MemoryStream(first)
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                var read = await base.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                return read;
            }
        }
    }

    private static readonly AiToolDefinition[] Tools =
        [new("hex_goto", "Jump", """{"type":"object","properties":{"offset":{"type":"string"}}}""")];

    private static AiPrompt Ask(params AiMessage[] messages) => new("system", messages, new AiPromptOptions(), Tools);

    private static string Sse(params string[] events) => string.Concat(events.Select(e => $"data: {e}\n\n"));

    private static (AnthropicProvider Provider, Stub Stub) Anthropic(string body, HttpStatusCode status = HttpStatusCode.OK, string? model = null)
    {
        var stub = new Stub(status, body);
        return (new AnthropicProvider(new HttpClient(stub), model ?? AnthropicProvider.DefaultModel, () => "sk-ant-test"), stub);
    }

    // ---------------------------------------------------------------- Anthropic

    private static readonly string AnthropicToolTurn = Sse(
        """{"type":"message_start","message":{}}""",
        """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}""",
        """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"SIG+/="}}""",
        """{"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}""",
        """{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"Look"}}""",
        """{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"ing."}}""",
        """{"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"toolu_1","name":"hex_goto","input":{}}}""",
        """{"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{\"offset\":"}}""",
        """{"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"\"0x10\"}"}}""",
        """{"type":"message_delta","delta":{"stop_reason":"tool_use"}}""",
        """{"type":"message_stop"}""");

    [Fact]
    public async Task Anthropic_text_streams_and_tool_calls_arrive_whole()
    {
        var (provider, stub) = Anthropic(AnthropicToolTurn);
        var pieces = new List<string>();

        var turn = await provider.RunTurnAsync(Ask(new AiMessage("user", "go")), pieces.Add, CancellationToken.None);

        pieces.Should().Equal("Look", "ing.");
        turn.Text.Should().Be("Looking.");
        turn.HasToolCalls.Should().BeTrue();
        turn.ToolCalls.Should().ContainSingle().Which.Should().Be(new AiToolCall("toolu_1", "hex_goto", """{"offset":"0x10"}"""));

        var request = stub.Requests.Single();
        request.Headers.GetValues("x-api-key").Should().Equal("sk-ant-test");
        request.Headers.GetValues("anthropic-version").Should().Equal("2023-06-01");
        var body = stub.Bodies.Single().AsObject();
        body.ContainsKey("temperature").Should().BeFalse("current models reject it");
        ((int)body["max_tokens"]!).Should().BeGreaterThan(8_000, "thinking counts towards it");
        ((string?)body["model"]).Should().Be("claude-opus-5-5");
    }

    [Fact]
    public async Task Anthropic_turns_are_sent_back_exactly_as_they_came_with_all_results_in_one_message()
    {
        var (provider, stub) = Anthropic(AnthropicToolTurn);
        var turn = await provider.RunTurnAsync(Ask(new AiMessage("user", "go")), null, CancellationToken.None);

        await provider.RunTurnAsync(Ask(
            new AiMessage("user", "go"),
            new AiMessage("assistant", turn.Text, turn.ToolCalls, ProviderContent: turn.ProviderContent),
            new AiMessage("tool", "ok", ToolCallId: "toolu_1"),
            new AiMessage("tool", "rejected", ToolCallId: "toolu_2", IsError: true)), null, CancellationToken.None);

        var messages = stub.Bodies[1]["messages"]!.AsArray();
        messages.Should().HaveCount(3);
        ((string?)messages[1]!["content"]![0]!["signature"]).Should().Be("SIG+/=", "a changed or missing signature is refused");
        var results = messages[2]!["content"]!.AsArray();
        results.Should().HaveCount(2);
        results[0]!.AsObject().ContainsKey("is_error").Should().BeFalse();
        ((bool)results[1]!["is_error"]!).Should().BeTrue();
    }

    [Fact]
    public async Task A_declined_question_says_so_and_runs_no_tools()
    {
        var (provider, stub) = Anthropic(Sse(
            """{"type":"message_delta","delta":{"stop_reason":"refusal","stop_details":{"category":"cyber"}}}"""));

        var turn = await provider.RunTurnAsync(Ask(new AiMessage("user", "explain this malware")), null, CancellationToken.None);

        turn.StopReason.Should().Be(AiStopReason.Refused);
        turn.HasToolCalls.Should().BeFalse();
        turn.Notice.Should().Contain("declined").And.Contain("cyber");
        ((string?)stub.Bodies.Single()["fallbacks"]).Should().Be("default");
        stub.Requests.Single().Headers.GetValues("anthropic-beta").Should().Equal("server-side-fallback-2026-07-01");
    }

    [Fact]
    public async Task The_fallback_is_only_asked_for_where_it_exists()
    {
        var stub = new Stub(HttpStatusCode.OK, AnthropicToolTurn);
        var gateway = new AnthropicProvider(new HttpClient(stub), AnthropicProvider.DefaultModel, () => "k", new Uri("https://gateway.example/v1"));
        await gateway.RunTurnAsync(Ask(new AiMessage("user", "go")), null, CancellationToken.None);
        var (older, olderStub) = Anthropic(AnthropicToolTurn, model: "claude-haiku-4-5");
        await older.RunTurnAsync(Ask(new AiMessage("user", "go")), null, CancellationToken.None);

        foreach (var s in new[] { stub, olderStub })
        {
            s.Bodies.Single().AsObject().ContainsKey("fallbacks").Should().BeFalse();
            s.Requests.Single().Headers.Contains("anthropic-beta").Should().BeFalse();
        }
    }

    [Fact]
    public async Task What_a_model_thought_before_another_took_over_is_not_sent_back()
    {
        var (provider, _) = Anthropic(Sse(
            """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"x","signature":"OLD"}}""",
            """{"type":"content_block_start","index":1,"content_block":{"type":"text","text":"Part one."}}""",
            """{"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"dead","name":"hex_goto","input":{}}}""",
            """{"type":"content_block_start","index":3,"content_block":{"type":"fallback"}}""",
            """{"type":"content_block_start","index":4,"content_block":{"type":"text","text":"Part two."}}""",
            """{"type":"message_delta","delta":{"stop_reason":"end_turn"}}"""));

        var turn = await provider.RunTurnAsync(Ask(new AiMessage("user", "go")), null, CancellationToken.None);

        turn.ToolCalls.Should().BeEmpty();
        turn.ProviderContent.Should().NotContain("OLD").And.NotContain("dead").And.Contain("fallback").And.Contain("Part one.");
        turn.Notice.Should().Contain("another Anthropic model");
    }

    // ---------------------------------------------------------------- OpenAI-compatible and Ollama

    private static OpenAiCompatibleProvider OpenAi(HttpMessageHandler stub) =>
        new(new HttpClient(stub), "openai", "OpenAI", new Uri("https://api.openai.com/v1"), "gpt-6.2-sol", () => "sk-test");

    [Fact]
    public async Task OpenAi_tool_calls_are_put_together_from_their_pieces_while_text_streams()
    {
        var stub = new Stub(HttpStatusCode.OK, ": keep-alive\n\n" + Sse(
            """{"choices":[{"delta":{"content":"Jumping."}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","function":{"name":"hex_goto","arguments":"{\"off"}}]}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"set\":\"0x1\"}"}}]}}]}""",
            """{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""",
            "[DONE]"));
        var pieces = new List<string>();

        var turn = await OpenAi(stub).RunTurnAsync(Ask(new AiMessage("user", "go")), pieces.Add, CancellationToken.None);

        pieces.Should().Equal("Jumping.");
        turn.ToolCalls.Should().ContainSingle().Which.Should().Be(new AiToolCall("call_1", "hex_goto", """{"offset":"0x1"}"""));
        stub.Bodies.Single().AsObject().ContainsKey("temperature").Should().BeFalse();
        stub.Bodies.Single().AsObject().ContainsKey("max_tokens").Should().BeFalse();
    }

    [Fact]
    public async Task A_reply_cut_off_at_the_limit_runs_none_of_its_tool_calls()
    {
        var stub = new Stub(HttpStatusCode.OK, Sse(
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c","function":{"name":"hex_goto","arguments":"{\"offset\":\"0x1"}}]},"finish_reason":"length"}]}""",
            "[DONE]"));

        var turn = await OpenAi(stub).RunTurnAsync(Ask(new AiMessage("user", "go")), null, CancellationToken.None);

        turn.StopReason.Should().Be(AiStopReason.Length);
        turn.HasToolCalls.Should().BeFalse();
    }

    [Fact]
    public async Task A_connection_that_drops_half_way_is_an_error_not_a_short_answer()
    {
        var openAi = () => OpenAi(new Stub(HttpStatusCode.OK, Sse("""{"choices":[{"delta":{"content":"The file is"}}]}""")))
            .RunTurnAsync(Ask(new AiMessage("user", "go")), null, CancellationToken.None);
        var ollama = () => new OllamaProvider(new HttpClient(new Stub(HttpStatusCode.OK, """{"message":{"content":"The file is"},"done":false}""")))
            .RunTurnAsync(Ask(new AiMessage("user", "go")), null, CancellationToken.None);

        await openAi.Should().ThrowAsync<AiProviderException>().WithMessage("*before the reply was complete*");
        await ollama.Should().ThrowAsync<AiProviderException>().WithMessage("*before the reply was complete*");
    }

    [Fact]
    public async Task Ollama_streams_line_by_line_and_is_asked_for_a_real_context_window()
    {
        var stub = new Stub(HttpStatusCode.OK,
            """{"message":{"content":"Hel"},"done":false}""" + "\n" +
            """{"message":{"content":"lo","tool_calls":[{"function":{"name":"hex_goto","arguments":{"offset":"0x1"}}}]},"done":false}""" + "\n" +
            """{"message":{"content":""},"done":true,"done_reason":"stop"}""" + "\n");
        var pieces = new List<string>();

        var turn = await new OllamaProvider(new HttpClient(stub)).RunTurnAsync(Ask(new AiMessage("user", "go")), pieces.Add, CancellationToken.None);

        pieces.Should().Equal("Hel", "lo");
        turn.ToolCalls.Should().ContainSingle().Which.ArgumentsJson.Should().Be("""{"offset":"0x1"}""");
        ((int)stub.Bodies.Single()["options"]!["num_ctx"]!).Should().Be(16_384);
    }

    // ---------------------------------------------------------------- failures

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":{"message":"invalid x-api-key"}}""", "*401: invalid x-api-key*API key*")]
    [InlineData(HttpStatusCode.NotFound, """{"error":"model 'nope' not found"}""", "*404: model 'nope' not found*model name*")]
    [InlineData(HttpStatusCode.BadGateway, "<html>nginx</html>", "*refused the request (502).")]
    public async Task The_servers_own_reason_reaches_the_examiner(HttpStatusCode status, string body, string expected)
    {
        var (provider, _) = Anthropic(body, status);
        var ask = () => provider.RunTurnAsync(Ask(new AiMessage("user", "go")), null, CancellationToken.None);
        (await ask.Should().ThrowAsync<AiProviderException>().WithMessage(expected)).Which.StatusCode.Should().Be((int)status);
    }

    [Fact]
    public async Task Silence_ends_the_wait_but_stop_stays_a_cancellation()
    {
        var provider = OpenAi(new SilentStub("data: {\"choices\":[{\"delta\":{\"content\":\"a\"}}]}\n\n"));
        var brief = Ask(new AiMessage("user", "go")) with { Options = new AiPromptOptions(IdleTimeout: TimeSpan.FromMilliseconds(200)) };

        var silent = () => provider.RunTurnAsync(brief, null, CancellationToken.None);
        await silent.Should().ThrowAsync<AiProviderException>().WithMessage("*sent nothing*");

        using var stop = new CancellationTokenSource(200);
        var stopped = () => provider.RunTurnAsync(Ask(new AiMessage("user", "go")), null, stop.Token);
        await stopped.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData("http://10.0.0.5:11434", true)]
    [InlineData("https://api.example.com/v1", false)]
    [InlineData("http://localhost:11434", false)]
    [InlineData("nonsense", false)]
    public void Plain_http_to_another_machine_is_warned_about(string endpoint, bool warned) =>
        (AiProviderPresets.EndpointWarning(endpoint) is not null).Should().Be(warned);
}
