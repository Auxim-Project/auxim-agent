using Auxim.Cli;
using Auxim.Cli.Interactive;
using Auxim.Cli.Services;
using Auxim.Core.Config;
using Auxim.Core.Runtime;
using Auxim.Core.State;
using Xunit;

namespace Auxim.Agent.Tests;

public sealed class ContextCliTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("auxim-cli-context-");

    [Fact]
    public void ContextIsAnExactInteractiveStartupFlag()
    {
        Assert.Equal(CliExecutionMode.Legacy, CliStartup.InteractiveMode([]));
        Assert.Equal(CliExecutionMode.Context, CliStartup.InteractiveMode(["--context"]));
        Assert.Null(CliStartup.InteractiveMode(["chat", "--context"]));
        Assert.Null(CliStartup.InteractiveMode(["--diagnose-input"]));
        Assert.Throws<ArgumentException>(() => CliStartup.InteractiveMode(["--context", "chat"]));
    }

    [Fact]
    public void ContextGuardsExecutionWithoutReclassifyingMessagesOrManagementCommands()
    {
        foreach (var text in new[] { "// echo test", "/tool run echo", "/TOOL RUN echo", "/tool \"run\" echo" })
        {
            var submission = InputSubmission.Fresh(text);
            var parts = InteractiveCommandParser.Tokenize(text[1..]);
            Assert.NotNull(InteractiveCommandCatalog.DisabledReason(CliExecutionMode.Context, submission.Kind, parts));
            Assert.Null(InteractiveCommandCatalog.DisabledReason(CliExecutionMode.Context, InputSubmissionKind.AgentMessage, parts));
            Assert.Null(InteractiveCommandCatalog.DisabledReason(CliExecutionMode.Legacy, submission.Kind, parts));
        }
        foreach (var text in new[] { "tool list", "approval clear", "sandbox mount", "context" })
            Assert.Null(InteractiveCommandCatalog.DisabledReason(CliExecutionMode.Context, InputSubmissionKind.CliCommand,
                InteractiveCommandParser.Tokenize(text)));
        Assert.Empty(InteractiveCommandCatalog.Complete("//", CliExecutionMode.Context));
        Assert.Empty(InteractiveCommandCatalog.Complete("/TOOL r", CliExecutionMode.Context));
        Assert.Equal(["/tool list", "/tool help"], InteractiveCommandCatalog.Complete("/tool ", CliExecutionMode.Context));
        Assert.Equal(["/tool run"], InteractiveCommandCatalog.Complete("/tool r"));
    }

    [Fact]
    public void ContextApprovalClearsSelectionForTwoAndRequiresAnExplicitChoice()
    {
        Assert.Equal(-1, ApprovalRenderer.SelectOption(false, -1, ConsoleKey.Enter));
        Assert.Equal(0, ApprovalRenderer.SelectOption(false, -1, ConsoleKey.D1));
        Assert.Equal(-1, ApprovalRenderer.SelectOption(false, 0, ConsoleKey.D2));
        Assert.Equal(-1, ApprovalRenderer.SelectOption(false, 1, ConsoleKey.NumPad2));
        Assert.Equal(1, ApprovalRenderer.SelectOption(false, -1, ConsoleKey.NumPad3));
        Assert.Equal(1, ApprovalRenderer.SelectOption(false, -1, ConsoleKey.UpArrow));
        Assert.Equal(0, ApprovalRenderer.SelectOption(false, -1, ConsoleKey.DownArrow));
        Assert.Equal(1, ApprovalRenderer.SelectOption(true, 0, ConsoleKey.D2));
        Assert.Equal(2, ApprovalRenderer.SelectOption(true, 0, ConsoleKey.D3));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShellPresentsCommittedResultAfterCancellationInBothModes(bool context)
    {
        var probe = new ProbeRunner();
        var runtime = CreateRuntime(probe);
        var mode = context ? CliExecutionMode.Context : CliExecutionMode.Legacy;
        using var output = new StringWriter();
        var view = new InteractiveView(runtime, DateTimeOffset.Now, output: output,
            size: () => (80, 24), fixedLayout: true, mode: mode);
        view.Initialize();
        view.PrepareConversation();
        using var cancellation = new CancellationTokenSource();
        await using var preview = view.BeginStreamingPreview("question");
        var sink = new DelegateRuntimeEventSink(async (value, token) =>
        {
            if (value is RuntimeRunCompletedEvent) cancellation.Cancel();
            await preview.PublishAsync(value, token);
        });
        var runner = new ChatRunner(runtime, sink, view, mode);
        await InteractiveShell.FinishChatTurnAsync(runner.RunAsync("question", cancellation.Token),
            preview, view, DateTimeOffset.Now);

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(context ? 1 : 0, probe.ContextCalls);
        Assert.Equal(context ? 0 : 1, probe.LegacyCalls);
        Assert.Equal(["question", "committed answer"],
            runtime.GetSession(runtime.GetStatus().CurrentSessionId)!.Messages.Select(m => m.Content));
        Assert.Contains("Response", output.ToString());
        Assert.Contains("committed answer", output.ToString());
    }

    [Fact]
    public async Task ContextFailureDoesNotTryLegacy()
    {
        var probe = new ProbeRunner { FailContext = true };
        var runtime = CreateRuntime(probe);
        var runner = new ChatRunner(runtime, null, null, CliExecutionMode.Context);
        await Assert.ThrowsAsync<NotSupportedException>(() => runner.RunAsync("question"));
        Assert.Equal(1, probe.ContextCalls);
        Assert.Equal(0, probe.LegacyCalls);
        Assert.Empty(runtime.GetSession(runtime.GetStatus().CurrentSessionId)!.Messages);
    }

    private IAuximRuntime CreateRuntime(ProbeRunner runner) =>
        new AuximRuntimeService(runner, sessionStoreFactory: () => new SessionStore(_home.FullName),
            configLoader: () => new AuximConfig { Sandbox = new SandboxConfig { Workspace = _home.FullName } },
            homeDirectory: () => _home.FullName);

    private sealed class ProbeRunner : IAgentRunner
    {
        public int LegacyCalls { get; private set; }
        public int ContextCalls { get; private set; }
        public bool FailContext { get; init; }

        public Task<AgentResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken)
        {
            LegacyCalls++;
            return Task.FromResult(new AgentResult("committed answer", []));
        }

        public Task<AgentResult> RunInContextAsync(
            string prompt, IReadOnlyList<AgentMessage> history, AuximExecutionContext context)
        {
            ContextCalls++;
            return FailContext
                ? Task.FromException<AgentResult>(new NotSupportedException("Test Context failure."))
                : Task.FromResult(new AgentResult("committed answer", []));
        }
    }

    public void Dispose() => _home.Delete(recursive: true);
}
