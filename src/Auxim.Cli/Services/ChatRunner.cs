using Auxim.Core.Runtime;
using Auxim.Cli.Interactive;

namespace Auxim.Cli.Services;

public sealed class ChatRunner
{
    private readonly IAuximRuntime _runtime;
    private readonly IRuntimeEventSink? _eventSink;
    private readonly CliExecutionMode _mode;

    public ChatRunner(
        IAuximRuntime runtime,
        IRuntimeEventSink? eventSink = null)
    {
        _runtime = runtime;
        _eventSink = eventSink;
    }

    private readonly CliApprovalHandler _approval = new();

    internal ChatRunner(IAuximRuntime runtime, IRuntimeEventSink? eventSink, InteractiveView? view, CliExecutionMode mode)
        : this(runtime, eventSink)
    {
        _mode = mode;
        _approval = new CliApprovalHandler(view, allowRemember: mode == CliExecutionMode.Legacy);
    }

    public async Task<AuximChatResult> RunAsync(string prompt, CancellationToken cancellationToken = default)
    {
        var request = new AuximChatRequest(prompt);
        var options = new AuximRuntimeOptions
        {
            EventSink = _eventSink,
            ApprovalHandler = _approval,
        };
        return await (_mode == CliExecutionMode.Context
            ? _runtime.ChatInContextAsync(request, options, cancellationToken)
            : _runtime.ChatAsync(request, options, cancellationToken));
    }
}
