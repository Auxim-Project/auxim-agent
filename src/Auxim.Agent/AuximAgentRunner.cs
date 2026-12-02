using Auxim.Core.Config;
using Auxim.Core.Runtime;
using Auxim.Core.Tools;

namespace Auxim.Agent;

public sealed class AuximAgentRunner : IAgentRunner
{
    private readonly Func<AuximConfig, IAgentClient> _agentClientFactory;
    private readonly Func<AuximConfig, IAgentClient> _contextClientFactory;
    private readonly Func<ToolRegistry> _toolRegistryFactory;
    private readonly IRuntimeToolService _runtimeTools;

    public AuximAgentRunner(
        Func<AuximConfig, IAgentClient> agentClientFactory,
        Func<ToolRegistry> toolRegistryFactory,
        IRuntimeToolService runtimeTools)
        : this(agentClientFactory, agentClientFactory, toolRegistryFactory, runtimeTools)
    {
    }

    internal AuximAgentRunner(
        Func<AuximConfig, IAgentClient> agentClientFactory,
        Func<AuximConfig, IAgentClient> contextClientFactory,
        Func<ToolRegistry> toolRegistryFactory,
        IRuntimeToolService runtimeTools)
    {
        _agentClientFactory = agentClientFactory;
        _contextClientFactory = contextClientFactory;
        _toolRegistryFactory = toolRegistryFactory;
        _runtimeTools = runtimeTools;
    }

    public Task<AgentResult> RunInContextAsync(string userInput, AuximExecutionContext context)
        => RunContextConversationAsync(userInput, null, context);

    public Task<AgentResult> RunInContextAsync(
        string userInput, IReadOnlyList<AgentMessage> sessionContext, AuximExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(sessionContext);
        return RunContextConversationAsync(userInput, sessionContext, context);
    }

    private Task<AgentResult> RunContextConversationAsync(
        string userInput, IReadOnlyList<AgentMessage>? history, AuximExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var token = context.CancellationToken;
        token.ThrowIfCancellationRequested();
        var configuration = context.Configuration;
        var agent = new AuximAgent(_contextClientFactory(configuration), context, configuration);
        return agent.RunConversationAsync(userInput, history, token);
    }

    public Task<AgentResult> RunAsync(
        AgentRunRequest request,
        CancellationToken cancellationToken = default)
    {
        var options = new AgentOptions
        {
            Provider = request.Configuration.Model.Provider,
            Model = request.Configuration.Model.Name,
            MaxIterations = request.Configuration.Agent.MaxIterations,
            RunId = request.RunId,
            HomeDirectory = request.HomeDirectory,
            EnvironmentDescription = request.EnvironmentDescription,
            ApprovalHandler = request.ApprovalHandler,
            EventSink = request.EventSink,
        };
        var agent = new AuximAgent(
            _agentClientFactory(request.Configuration),
            _toolRegistryFactory(),
            _runtimeTools,
            options);
        return agent.RunConversationAsync(
            request.UserInput,
            request.SessionContext,
            cancellationToken);
    }
}
