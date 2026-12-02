using System.Text.Json;
using Auxim.Core.Approval;
using Auxim.Core.Config;
using Auxim.Core.Resources;
using Auxim.Core.Runtime;
using Auxim.Core.State;
using Auxim.Core.Tools;
using Auxim.Tools;
using Xunit;

namespace Auxim.Agent.Tests;

public sealed class AuximAgentContextExecutionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("auxim-agent-context-");

    [Fact]
    public async Task SessionTurnsReuseStructuredHistoryWithFreshCapabilitiesAndIdentities()
    {
        const string firstPrompt = "Create durable and temporary files.";
        const string secondPrompt = "Read the durable file.";
        const string thirdPrompt = "Try a second write.";
        const string savedFile = "/workspace/shared.txt";
        const string scratchFile = "/tmp/first-turn.txt";
        string? temporaryPath = null;
        var probe = Bind("fixture.tmp", (_, _) => Task.FromResult("unused"));
        probe = probe with
        {
            ResourceViewBinder = view =>
            {
                temporaryPath = view.ResolveToHostPath("/tmp");
                return probe with { ResourceViewBinder = null };
            },
        };
        var first = new StreamingModel(
            (messages, tools, _) =>
            {
                AssertPrompt(messages, ("user", firstPrompt));
                Assert.Equal(new[] { "file_write", "fixture_tmp" }, tools.Select(tool => tool.SchemaName).Order());
                return Calls(
                    new("model-write", "FILE_WRITE", """{"path":"/workspace/shared.txt","content":"durable"}"""),
                    new("model-scratch", "file.write", """{"path":"/tmp/first-turn.txt","content":"temporary"}"""));
            },
            (messages, _, _) =>
            {
                var request = Assert.Single(messages, m => m.ToolCalls is { Count: > 0 });
                Assert.Equal(new[] { "model-write", "model-scratch" }, request.ToolCalls!.Select(call => call.Id));
                Assert.Contains("Wrote 7 characters", ToolReply(messages, "model-write"));
                Assert.Contains("Wrote 9 characters", ToolReply(messages, "model-scratch"));
                Assert.Equal("temporary", File.ReadAllText(Path.Combine(temporaryPath!, "first-turn.txt")));
                return new("Created both files.", []);
            });
        var second = new Model(
            (messages, tools, _) =>
            {
                AssertPrompt(messages, ("user", firstPrompt), ("assistant", "Created both files."), ("user", secondPrompt));
                var read = Assert.Single(tools);
                Assert.Equal("file_read", read.SchemaName);
                Assert.Throws<UnauthorizedAccessException>(() => read.ResolveResourceAccesses(Args(scratchFile)));
                return Calls(
                    new("model-read", "file_read", """{"path":"/workspace/shared.txt"}"""),
                    new("model-hidden", "file_write", """{"path":"/workspace/shared.txt","content":"hidden"}"""));
            },
            (messages, _, _) =>
            {
                Assert.Equal("durable", ToolReply(messages, "model-read"));
                Assert.Contains("not available in this execution", ToolReply(messages, "model-hidden"));
                return new("Read the durable file.", []);
            });
        var third = new Model(
            (messages, tools, _) =>
            {
                AssertPrompt(messages, ("user", firstPrompt), ("assistant", "Created both files."),
                    ("user", secondPrompt), ("assistant", "Read the durable file."), ("user", thirdPrompt));
                Assert.Equal("file_write", Assert.Single(tools).SchemaName);
                return Calls(
                    new("model-outside", "file_write", """{"path":"/workspace/outside.txt","content":"outside"}"""),
                    new("model-denied", "file_write", """{"path":"/workspace/shared.txt","content":"denied"}"""));
            },
            (messages, _, _) =>
            {
                Assert.Contains("not allowed", ToolReply(messages, "model-outside"));
                Assert.Contains("declined", ToolReply(messages, "model-denied"));
                Assert.Contains(messages, m => m.Role == "user" && m.Content.Contains("My feedback: declined"));
                return new("No changes made.", []);
            });

        var clients = new Queue<IAgentClient>([first, second, third]);
        var (service, runner) = CreateRuntime(_ => clients.Dequeue(), [probe]);
        IAuximRuntime runtime = service;
        var events = new List<RuntimeEvent>();
        var approvedPaths = new List<string>();
        var firstResult = await runtime.ChatInContextAsync(new(firstPrompt), new AuximRuntimeOptions
        {
            AllowedToolNames = ["file.write", probe.Name],
            ResourcePermissions = [new(ResourceAction.Write, savedFile), new(ResourceAction.Write, scratchFile)],
            ApprovalHandler = new Approval((request, _) =>
            {
                approvedPaths.Add(request.Arguments["path"]!.ToString()!);
                return Task.FromResult(ApprovalResponse.Allow(remember: true));
            }),
            EventSink = Collect(events),
        });
        var firstContext = runner.Context!;
        AssertCommittedRun(firstResult, firstContext, events);
        Assert.Equal(new[] { savedFile, scratchFile }, approvedPaths);
        Assert.All(events.OfType<RuntimeApprovalResolvedEvent>(), e => Assert.True(e.Approved && !e.Remembered));
        Assert.Equal(2, events.OfType<RuntimeApprovalResolvedEvent>().Count());
        Assert.False(File.Exists(Path.Combine(_root.FullName, "approvals.json")));
        Assert.Equal(2, events.OfType<RuntimeContentDeltaEvent>().Count());
        Assert.IsType<RuntimeContentDeltaEvent>(events[1]);
        Assert.IsType<RuntimeContentDeltaEvent>(events[^2]);
        var started = events.OfType<RuntimeToolStartedEvent>().ToArray();
        Assert.Equal(2, started.Length);
        var completed = events.OfType<RuntimeToolCompletedEvent>().ToArray();
        Assert.Equal(started.Select(e => e.ToolCallId), completed.Select(e => e.ToolCallId));
        Assert.Equal(2, completed.Select(e => e.ToolCallId).Distinct().Count());
        Assert.All(completed, e =>
        {
            Assert.Equal("succeeded", e.Outcome);
            Assert.DoesNotContain(e.ToolCallId, new[] { "model-write", "model-scratch" });
        });
        Assert.NotNull(temporaryPath);
        Assert.False(Directory.Exists(temporaryPath));
        await AssertClosed(firstContext);

        events.Clear();
        var secondResult = await runtime.ChatInContextAsync(new(secondPrompt, SessionId: firstResult.SessionId),
            new AuximRuntimeOptions
            {
                AllowedToolNames = ["file.read"],
                ResourcePermissions = [new(ResourceAction.Read, savedFile)],
                EventSink = Collect(events),
            });
        var secondContext = runner.Context!;
        AssertCommittedRun(secondResult, secondContext, events);
        Assert.Equal("file.read", Assert.Single(events.OfType<RuntimeToolCompletedEvent>()).ToolName);
        Assert.Empty(events.OfType<RuntimeApprovalRequestedEvent>());

        events.Clear();
        var thirdResult = await runtime.ChatInContextAsync(new(thirdPrompt), new AuximRuntimeOptions
        {
            AllowedToolNames = ["file.write"],
            ResourcePermissions = [new(ResourceAction.Write, savedFile)],
            ApprovalHandler = new Approval((request, _) =>
            {
                Assert.Equal(savedFile, request.Arguments["path"]!.ToString());
                return Task.FromResult(ApprovalResponse.Deny("declined"));
            }),
            EventSink = Collect(events),
        });
        var thirdContext = runner.Context!;
        AssertCommittedRun(thirdResult, thirdContext, events);
        Assert.False(Assert.Single(events.OfType<RuntimeApprovalResolvedEvent>()).Approved);
        Assert.Equal(new[] { "denied", "denied" }, events.OfType<RuntimeToolCompletedEvent>().Select(e => e.Outcome));
        Assert.Equal(3, new[] { firstResult.RunId, secondResult.RunId, thirdResult.RunId }.Distinct().Count());
        Assert.Equal(3, new[] { firstContext.ExecutionId, secondContext.ExecutionId, thirdContext.ExecutionId }.Distinct().Count());
        Assert.Equal(firstResult.SessionId, secondResult.SessionId);
        Assert.Equal(firstResult.SessionId, thirdResult.SessionId);
        Assert.Equal(firstResult.SessionId, runtime.GetStatus().CurrentSessionId);
        Assert.Equal("durable", File.ReadAllText(Path.Combine(_root.FullName, "shared.txt")));
        Assert.False(File.Exists(Path.Combine(_root.FullName, "outside.txt")));
        var sessionPath = Assert.Single(Directory.GetFiles(Path.Combine(_root.FullName, "sessions"), "*.json"));
        Assert.Equal(SessionPath(firstResult.SessionId), sessionPath);
        var store = new SessionStore(_root.FullName);
        var saved = Assert.IsType<SessionDocument>(store.TryLoad(firstResult.SessionId));
        Assert.Equal(new[]
        {
            ("user", firstPrompt), ("assistant", "Created both files."),
            ("user", secondPrompt), ("assistant", "Read the durable file."),
            ("user", thirdPrompt), ("assistant", "No changes made."),
        }, saved.Messages.Select(message => (message.Role, message.Content)));
        AssertNoToolMetadata(saved.Messages);
        await AssertClosed(secondContext);
        await AssertClosed(thirdContext);
    }

    [Fact]
    public async Task StreamingUsesBoundCatalogApprovalAndKernelEvents()
    {
        var file = Path.Combine(_root.FullName, "allowed.txt");
        var approvalsPath = Path.Combine(_root.FullName, "approvals.json");
        var savedApprovals = JsonSerializer.Serialize(new ApprovalStore
        {
            Grants = [new ApprovalGrant("legacy", ResourceAction.Write, ResourceUri.Vafs("/workspace/allowed.txt"), "file.write")],
        });
        File.WriteAllText(approvalsPath, savedApprovals);
        var client = new StreamingModel(
            (messages, tools, token) =>
            {
                var tool = Assert.Single(tools);
                Assert.Equal("file_write", tool.SchemaName);
                var allowed = Assert.Single(tool.ResolveResourceAccesses(Args("/workspace/allowed.txt")));
                Assert.Equal("vafs:/workspace/allowed.txt", allowed.Resource.Value);
                Assert.Throws<UnauthorizedAccessException>(() =>
                    tool.ResolveResourceAccesses(Args("/workspace/blocked.txt")));
                Assert.Throws<InvalidOperationException>(() => { _ = tool.Handler(Args("/workspace/allowed.txt"), token); });
                return Calls(
                    new("model-write", "FILE_WRITE", """{"path":"/workspace/allowed.txt","content":"written"}"""),
                    new("model-hidden", "file_read", """{"path":"/workspace/allowed.txt"}"""));
            },
            (messages, _, _) =>
            {
                Assert.Contains("Wrote 7 characters", ToolReply(messages, "model-write"));
                Assert.Contains("not available in this execution", ToolReply(messages, "model-hidden"));
                return Answer();
            });
        AuximConfig? captured = null;
        var (runtime, runner) = CreateRuntime(_ => client, validateConfig: config => captured = config);
        var events = new List<RuntimeEvent>();
        var requests = new List<ApprovalRequest>();
        var result = await runtime.RunInContextAsync("write", new AuximRuntimeOptions
        {
            AllowedToolNames = ["FILE.WRITE"],
            ResourcePermissions = [new(ResourceAction.Write, "/workspace/allowed.txt")],
            ApprovalHandler = new Approval((request, _) =>
            {
                requests.Add(request);
                return Task.FromResult(ApprovalResponse.Allow(remember: true));
            }),
            EventSink = Collect(events),
        });

        Assert.Equal("done", result.FinalResponse);
        Assert.Equal("written", File.ReadAllText(file));
        Assert.Equal("snapshot-model", captured!.Model.Name);
        Assert.Equal("https://snapshot.example/v1", captured.Model.BaseUrl);
        Assert.Contains("Model=snapshot-model", result.Messages[0].Content);
        Assert.Contains("/workspace", result.Messages[0].Content);
        Assert.Equal(savedApprovals, File.ReadAllText(approvalsPath));
        Assert.False(Assert.Single(events.OfType<RuntimeApprovalResolvedEvent>()).Remembered);
        Assert.Equal(runner.Context!.RunId.Value, Assert.Single(requests).RunId);
        Assert.All(events, e =>
        {
            Assert.Equal(runner.Context!.RunId, e.RunId);
            Assert.Equal(runner.Context!.ExecutionId, e.ExecutionId);
            Assert.Null(e.ParentExecutionId);
        });
        Assert.IsType<RuntimeRunStartedEvent>(events[0]);
        Assert.IsType<RuntimeRunCompletedEvent>(events[^1]);
        Assert.Single(events.OfType<RuntimeRunCompletedEvent>());
        Assert.Empty(events.OfType<RuntimeRunFailedEvent>());
        Assert.Equal(2, events.OfType<RuntimeContentDeltaEvent>().Count());
        var start = Assert.Single(events.OfType<RuntimeToolStartedEvent>());
        var completed = Assert.Single(events.OfType<RuntimeToolCompletedEvent>());
        Assert.Equal(start.ToolCallId, completed.ToolCallId);
        Assert.NotEqual("model-write", completed.ToolCallId);
        Assert.Equal("succeeded", completed.Outcome);
        Assert.False(Directory.Exists(Path.Combine(_root.FullName, "sessions")));
        await AssertClosed(runner.Context!);
    }

    [Fact]
    public async Task SequentialContextsKeepToolScopesResourcesAndIdentitiesSeparate()
    {
        File.WriteAllText(Path.Combine(_root.FullName, "private.txt"), "first scope");
        var first = new Model(
            (_, tools, _) =>
            {
                Assert.Equal("file_read", Assert.Single(tools).SchemaName);
                return Calls(new ToolCallRequest("read", "file.read", """{"path":"/workspace/private.txt"}"""));
            },
            (messages, _, _) =>
            {
                Assert.Equal("first scope", ToolReply(messages, "read"));
                return Answer();
            });
        var second = new Model(
            (_, tools, _) =>
            {
                Assert.Equal("file_write", Assert.Single(tools).SchemaName);
                return Calls(
                    new("outside", "file_write", """{"path":"/workspace/outside.txt","content":"forbidden"}"""),
                    new("denied", "file.write", """{"path":"/workspace/denied.txt","content":"denied"}"""),
                    new("hidden", "file_read", """{"path":"/workspace/private.txt"}"""));
            },
            (messages, _, _) =>
            {
                Assert.Contains("not allowed", ToolReply(messages, "outside"));
                Assert.Contains("declined", ToolReply(messages, "denied"));
                Assert.Contains(messages, message => message.Role == "user" && message.Content.Contains("My feedback: declined"));
                Assert.Contains("not available", ToolReply(messages, "hidden"));
                return Answer();
            });

        var clients = new Queue<IAgentClient>([first, second]);
        var (runtime, runner) = CreateRuntime(_ => clients.Dequeue());
        await runtime.RunInContextAsync("first", new AuximRuntimeOptions
        {
            AllowedToolNames = ["file.read"],
            ResourcePermissions = [new(ResourceAction.Read, "/workspace/private.txt")],
        });
        var firstContext = runner.Context!;
        await AssertClosed(firstContext);

        var events = new List<RuntimeEvent>();
        var approvals = 0;
        await runtime.RunInContextAsync("second", new AuximRuntimeOptions
        {
            AllowedToolNames = ["file.write"],
            ResourcePermissions = [new(ResourceAction.Write, "/workspace/denied.txt")],
            ApprovalHandler = new Approval((_, _) =>
            {
                approvals++;
                return Task.FromResult(ApprovalResponse.Deny("declined"));
            }),
            EventSink = Collect(events),
        });

        Assert.NotEqual(firstContext.RunId, runner.Context!.RunId);
        Assert.NotEqual(firstContext.ExecutionId, runner.Context.ExecutionId);
        Assert.Equal(1, approvals);
        Assert.Equal(2, events.OfType<RuntimeToolCompletedEvent>().Count(e => e.Outcome == "denied"));
        Assert.False(File.Exists(Path.Combine(_root.FullName, "outside.txt")));
        Assert.False(File.Exists(Path.Combine(_root.FullName, "denied.txt")));
        await AssertClosed(runner.Context);
    }

    [Fact]
    public async Task EmptyCatalogRejectsCanonicalAliasesAndUnknownNamesWithoutSideEffects()
    {
        var model = new Model(
            (_, tools, _) =>
            {
                Assert.Empty(tools);
                return Calls(
                    new("canonical", "file.write", """{"path":"/workspace/canonical.txt"}"""),
                    new("alias", "FILE_WRITE", """{"path":"/workspace/alias.txt"}"""),
                    new("unknown", "missing_tool", "{}"));
            },
            (messages, tools, _) =>
            {
                Assert.Empty(tools);
                foreach (var id in new[] { "canonical", "alias", "unknown" })
                    Assert.Contains("not available in this execution", ToolReply(messages, id));
                return Answer();
            });
        var (runtime, _) = CreateRuntime(_ => model);
        var events = new List<RuntimeEvent>();
        var approvals = 0;
        var result = await runtime.RunInContextAsync("empty", new AuximRuntimeOptions
        {
            AllowedToolNames = [],
            ApprovalHandler = new Approval((_, _) =>
            {
                approvals++;
                return Task.FromResult(ApprovalResponse.Allow());
            }),
            EventSink = Collect(events),
        });

        Assert.Equal("done", result.FinalResponse);
        Assert.Empty(events.OfType<RuntimeToolStartedEvent>());
        Assert.Empty(events.OfType<RuntimeToolCompletedEvent>());
        Assert.Equal(0, approvals);
        Assert.Empty(_root.GetFiles("*.txt"));
        Assert.Single(events.OfType<RuntimeRunCompletedEvent>());
        Assert.Empty(events.OfType<RuntimeRunFailedEvent>());
    }

    [Theory]
    [InlineData("model")]
    [InlineData("delta")]
    [InlineData("tool")]
    public async Task CancellationStopsTheTurnAndPublishesOneTerminalEvent(string stage)
    {
        using var cancel = new CancellationTokenSource();
        var stepReached = false;
        var tool = Bind("fixture.cancel", (_, token) =>
        {
            stepReached = true;
            cancel.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult("late result");
        });
        AgentClientResponse Complete(IReadOnlyList<AgentMessage> messages,
            IReadOnlyList<ToolDefinition> tools, CancellationToken token)
        {
            if (stage == "model")
            {
                stepReached = true;
                cancel.Cancel();
                Assert.True(token.IsCancellationRequested);
                var fileRead = Assert.Single(tools, t => t.Name == "file.read");
                Assert.ThrowsAny<OperationCanceledException>(() =>
                    fileRead.ResolveResourceAccesses(Args("/workspace/missing.txt")));
                return Answer(); // Simulate a model returning success despite cancellation.
            }

            return Calls(new("first", "fixture_cancel", "{}"),
                new("later", "file_write", """{"path":"/workspace/too-late.txt"}"""));
        }

        var model = stage == "delta" ? new StreamingModel(Complete) : new Model(Complete);
        var (runtime, runner) = CreateRuntime(_ => model, [tool]);
        var events = new List<RuntimeEvent>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runtime.RunInContextAsync("stop", new AuximRuntimeOptions
            {
                EventSink = new DelegateRuntimeEventSink((value, token) =>
                {
                    events.Add(value);
                    if (stage == "delta" && value is RuntimeContentDeltaEvent)
                    {
                        stepReached = true;
                        cancel.Cancel();
                        token.ThrowIfCancellationRequested();
                    }
                    return ValueTask.CompletedTask;
                }),
            }, cancel.Token));

        Assert.True(stepReached);
        Assert.Equal(stage == "delta" ? 0 : 1, model.RequestCount);
        Assert.Empty(events.OfType<RuntimeRunCompletedEvent>());
        Assert.True(Assert.Single(events.OfType<RuntimeRunFailedEvent>()).IsCanceled);
        Assert.DoesNotContain(events.OfType<RuntimeToolStartedEvent>(), e => e.ToolName == "file.write");
        if (stage == "tool")
            Assert.Equal("canceled", Assert.Single(events.OfType<RuntimeToolCompletedEvent>()).Outcome);
        Assert.False(File.Exists(Path.Combine(_root.FullName, "too-late.txt")));
        await AssertClosed(runner.Context!);
    }

    [Theory]
    [InlineData("success", false)]
    [InlineData("failure", false)]
    [InlineData("cancel", false)]
    [InlineData("success", true)]
    [InlineData("failure", true)]
    [InlineData("cancel", true)]
    public async Task KernelOwnsCleanupAcrossRunOutcomes(string outcome, bool sessionAware)
    {
        using var cancellation = new CancellationTokenSource();
        string? temporaryPath = null;
        var fixture = new ToolDefinition("fixture.tmp", "test", "Observe the temporary mount.",
            (_, _) => throw new InvalidOperationException("Unbound fixture."))
        {
            ResourceViewBinder = view =>
            {
                temporaryPath = view.ResolveToHostPath("/tmp");
                return new ToolDefinition("fixture.tmp", "test", "Observe the temporary mount.",
                    (_, _) => Task.FromResult("observed"));
            },
        };
        var enteredApproval = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var modelFailure = new InvalidOperationException("model failed");
        var model = new Model(
            (_, _, _) => Calls(new ToolCallRequest("tmp", "file_write", """{"path":"/tmp/sentinel.txt","content":"temporary"}""")),
            (messages, _, _) =>
            {
                Assert.Contains("Wrote", ToolReply(messages, "tmp"));
                Assert.True(File.Exists(Path.Combine(temporaryPath!, "sentinel.txt")));
                if (outcome == "failure") throw modelFailure;
                if (outcome == "cancel")
                    return Calls(new ToolCallRequest("cancel", "file_write", """{"path":"/workspace/canceled.txt","content":"must not write"}"""));
                return Answer();
            });
        var (service, runner) = CreateRuntime(_ => model, [fixture]);
        IAuximRuntime runtime = service;
        var session = sessionAware ? new SessionStore(_root.FullName).NewSession() : null;
        var before = session is null ? null : File.ReadAllText(SessionPath(session.Id));
        var events = new List<RuntimeEvent>();
        var options = new AuximRuntimeOptions
        {
            ApprovalHandler = new Approval(async (request, token) =>
            {
                if (request.Arguments["path"]?.ToString() == "/workspace/canceled.txt")
                {
                    enteredApproval.SetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }
                return ApprovalResponse.Allow();
            }),
            EventSink = Collect(events),
        };
        Task task = session is null
            ? service.RunInContextAsync(outcome, options, cancellation.Token)
            : runtime.ChatInContextAsync(new(outcome, SessionId: session.Id), options, cancellation.Token);

        if (outcome == "cancel")
        {
            try { await enteredApproval.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { await cancellation.CancelAsync(); }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.False(File.Exists(Path.Combine(_root.FullName, "canceled.txt")));
            Assert.True(Assert.IsType<RuntimeRunFailedEvent>(events[^1]).IsCanceled);
            Assert.Contains(events.OfType<RuntimeToolCompletedEvent>(), e => e.Outcome == "canceled");
        }
        else if (outcome == "failure")
        {
            Assert.Same(modelFailure, await Assert.ThrowsAsync<InvalidOperationException>(() => task));
            Assert.Same(Assert.Single(events.OfType<RuntimeRunFailedEvent>()), events[^1]);
            Assert.False(Assert.IsType<RuntimeRunFailedEvent>(events[^1]).IsCanceled);
            Assert.Empty(events.OfType<RuntimeRunCompletedEvent>());
        }
        else
        {
            var response = task is Task<AuximChatResult> chat
                ? (await chat).FinalResponse
                : (await (Task<AgentResult>)task).FinalResponse;
            Assert.Equal("done", response);
            Assert.Equal("done", Assert.IsType<RuntimeRunCompletedEvent>(events[^1]).FinalResponse);
        }

        Assert.Single(events, e => e is RuntimeRunFailedEvent or RuntimeRunCompletedEvent);
        if (session is not null)
        {
            AssertRunIdentity(session.Id, runner.Context!, events);
            if (outcome != "success")
            {
                Assert.Equal(session.Id, Assert.IsType<RuntimeRunFailedEvent>(events[^1]).SessionId);
                Assert.Equal(before, File.ReadAllText(SessionPath(session.Id)));
            }
        }
        Assert.Equal(2, model.RequestCount);
        Assert.NotNull(temporaryPath);
        Assert.False(Directory.Exists(temporaryPath));
        await AssertClosed(runner.Context!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolTimeoutAndFailureStayLocalToTheTool(bool sessionAware)
    {
        using var timeout = new CancellationTokenSource();
        timeout.Cancel();
        var model = new Model(
            (_, _, _) => Calls(new("timeout", "fixture_timeout", "{}"), new("failure", "fixture_failure", "{}")),
            (messages, _, _) =>
            {
                foreach (var id in new[] { "timeout", "failure" })
                {
                    using var output = JsonDocument.Parse(ToolReply(messages, id));
                    Assert.True(output.RootElement.GetProperty("error").GetBoolean());
                }
                Assert.Contains("fixture failed", ToolReply(messages, "failure"));
                return Answer();
            });
        var (service, runner) = CreateRuntime(_ => model,
        [
            Bind("fixture.timeout", (_, _) => Task.FromCanceled<string>(timeout.Token)),
            Bind("fixture.failure", (_, _) => Task.FromException<string>(new InvalidOperationException("fixture failed"))),
        ]);
        var events = new List<RuntimeEvent>();
        var options = new AuximRuntimeOptions { EventSink = Collect(events) };
        if (sessionAware)
        {
            IAuximRuntime runtime = service;
            var result = await runtime.ChatInContextAsync(new("try tools"), options);
            Assert.Equal("done", result.FinalResponse);
            AssertCommittedRun(result, runner.Context!, events);
            var saved = new SessionStore(_root.FullName).TryLoad(result.SessionId)!;
            Assert.Equal(new[] { ("user", "try tools"), ("assistant", "done") },
                saved.Messages.Select(message => (message.Role, message.Content)));
        }
        else
        {
            var result = await service.RunInContextAsync("try tools", options);
            Assert.Equal("done", result.FinalResponse);
        }
        Assert.Equal(new[] { "failed", "failed" }, events.OfType<RuntimeToolCompletedEvent>().Select(e => e.Outcome));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StructuredToolHistoryReachesModelAndLateCancellationPreservesCompletion(bool append)
    {
        var store = new SessionStore(_root.FullName);
        var session = store.NewSession();
        var call = new ToolCallRequest("historical-id", "file_read", """{"path":"/workspace/old.txt"}""");
        session.Messages.AddRange(
        [
            new("user", "Read the old file."),
            new("assistant", "") { ToolCalls = [call] },
            new("tool", "old contents") { Name = call.Name, ToolCallId = call.Id },
            new("assistant", "The file was read."),
        ]);
        store.Save(session);
        var before = File.ReadAllText(SessionPath(session.Id));
        var model = new Model((messages, tools, _) =>
        {
            AssertPrompt(messages, ("user", "Read the old file."), ("assistant", ""),
                ("tool", "old contents"), ("assistant", "The file was read."), ("user", "Follow up."));
            Assert.Equal(call, Assert.Single(messages[2].ToolCalls!));
            Assert.Equal(call.Name, messages[3].Name);
            Assert.Equal("old contents", ToolReply(messages, call.Id));
            Assert.Empty(tools);
            return Answer();
        });
        var (service, runner) = CreateRuntime(_ => model);
        IAuximRuntime runtime = service;
        using var cancellation = new CancellationTokenSource();
        var events = new List<RuntimeEvent>();
        string? savedAtCompletion = null;
        bool? canceledDelivery = null;
        var result = await runtime.ChatInContextAsync(new("Follow up.", AppendToSession: append),
            new AuximRuntimeOptions
            {
                AllowedToolNames = [],
                EventSink = new DelegateRuntimeEventSink((value, token) =>
                {
                    events.Add(value);
                    if (value is RuntimeRunCompletedEvent)
                    {
                        savedAtCompletion = File.ReadAllText(SessionPath(session.Id));
                        canceledDelivery = token.IsCancellationRequested;
                        cancellation.Cancel();
                    }
                    return ValueTask.CompletedTask;
                }),
            }, cancellation.Token);

        Assert.Equal(session.Id, result.SessionId);
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(false, canceledDelivery);
        AssertCommittedRun(result, runner.Context!, events);
        Assert.Equal(savedAtCompletion, File.ReadAllText(SessionPath(session.Id)));
        var saved = store.TryLoad(session.Id)!;
        Assert.Equal(append ? 6 : 4, saved.Messages.Count);
        if (append)
        {
            Assert.Equal(new[] { ("user", "Follow up."), ("assistant", "done") },
                saved.Messages.Skip(4).Select(message => (message.Role, message.Content)));
            AssertNoToolMetadata(saved.Messages.Skip(4));
        }
        else
        {
            Assert.Equal(before, savedAtCompletion);
        }
        Assert.Equal(call, Assert.Single(saved.Messages[1].ToolCalls!));
        Assert.Equal(call.Id, saved.Messages[2].ToolCallId);
        await AssertClosed(runner.Context!);
    }

    [Fact]
    public async Task AmbiguousModelNamesFailBeforeCallingTheModel()
    {
        var model = new Model((_, _, _) => Answer());
        var (runtime, runner) = CreateRuntime(_ => model,
        [
            Bind("fixture.name", (_, _) => Task.FromResult("dotted")),
            Bind("fixture_name", (_, _) => Task.FromResult("underscored")),
        ]);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RunInContextAsync("ambiguous"));

        Assert.Contains("duplicate model tool names", error.Message);
        Assert.Equal(0, model.RequestCount);
        await AssertClosed(runner.Context!);
    }

    [Fact]
    public async Task LegacyChatStillUsesUnboundToolsModelCallIdsAndSessions()
    {
        var model = new Model(
            (_, tools, _) =>
            {
                Assert.Contains(tools, tool => tool.Name == "legacy.echo");
                return Calls(new ToolCallRequest("legacy-model-id", "legacy_echo", "{}"));
            },
            (messages, _, _) =>
            {
                Assert.Equal("legacy", ToolReply(messages, "legacy-model-id"));
                return Answer();
            });
        var (runtime, runner) = CreateRuntime(_ => model, useLegacy: true);
        var events = new List<RuntimeEvent>();
        var result = await runtime.ChatAsync(new AuximChatRequest("legacy"), new AuximRuntimeOptions { EventSink = Collect(events) });
        Assert.Equal("done", result.FinalResponse);
        Assert.Null(runner.Context);
        Assert.Equal("legacy-model-id", Assert.Single(events.OfType<RuntimeToolCompletedEvent>()).ToolCallId);
        Assert.All(events, e => Assert.Null(e.ExecutionId));
        Assert.Contains(runtime.GetSession(result.SessionId)!.Messages, message => message.Content == "done");
    }

    private (AuximRuntimeService Runtime, ObservingRunner Runner) CreateRuntime(
        Func<AuximConfig, IAgentClient> factory, ToolDefinition[]? fixtures = null, bool useLegacy = false,
        Action<AuximConfig>? validateConfig = null)
    {
        ToolRegistry Registry()
        {
            var registry = new ToolRegistry();
            FileTools.Register(registry);
            registry.Register(new ToolDefinition("legacy.echo", "test", "Legacy-only echo.", (_, _) => Task.FromResult("legacy")));
            foreach (var tool in fixtures ?? []) registry.Register(tool);
            return registry;
        }

        var tools = new RuntimeToolService(Registry);
        var runner = new ObservingRunner(new AuximAgentRunner(config =>
        {
            validateConfig?.Invoke(config);
            return factory(config);
        }, useLegacy ? Registry : () => throw new InvalidOperationException("Legacy registry requested."), tools));
        var runtime = new AuximRuntimeService(runner, tools, () => new SessionStore(_root.FullName),
            () => new AuximConfig
            {
                Model = new ModelConfig { Provider = "test", Name = "snapshot-model", BaseUrl = "https://snapshot.example/v1" },
                Sandbox = new SandboxConfig { Workspace = _root.FullName },
            }, () => _root.FullName);
        return (runtime, runner);
    }

    private string SessionPath(string id) => Path.Combine(_root.FullName, "sessions", id + ".json");

    private static void AssertPrompt(IReadOnlyList<AgentMessage> messages, params (string Role, string Content)[] expected)
    {
        Assert.Equal("system", messages[0].Role);
        Assert.Equal(expected, messages.Skip(1).Select(message => (message.Role, message.Content)));
    }

    private static void AssertNoToolMetadata(IEnumerable<AgentMessage> messages) =>
        Assert.All(messages, message =>
        {
            Assert.Null(message.ToolCalls);
            Assert.Null(message.ToolCallId);
            Assert.Null(message.Name);
        });

    private static void AssertCommittedRun(AuximChatResult result, AuximExecutionContext context, List<RuntimeEvent> events)
    {
        Assert.Equal(context.RunId, result.RunId);
        AssertRunIdentity(result.SessionId, context, events);
        var completed = Assert.Single(events.OfType<RuntimeRunCompletedEvent>());
        Assert.Same(completed, events[^1]);
        Assert.Equal(result.SessionId, completed.SessionId);
        Assert.Equal(result.FinalResponse, completed.FinalResponse);
        Assert.Empty(events.OfType<RuntimeRunFailedEvent>());
    }

    private static void AssertRunIdentity(string sessionId, AuximExecutionContext context, List<RuntimeEvent> events)
    {
        var start = Assert.Single(events.OfType<RuntimeRunStartedEvent>());
        Assert.Same(start, events[0]);
        Assert.Equal(sessionId, start.SessionId);
        Assert.Equal(sessionId, context.SessionId);
        Assert.All(events, e =>
        {
            Assert.Equal(context.RunId, e.RunId);
            Assert.Equal(context.ExecutionId, e.ExecutionId);
            Assert.Null(e.ParentExecutionId);
        });
    }

    private static ToolDefinition Bind(string name, Func<IReadOnlyDictionary<string, object?>, CancellationToken, Task<string>> handler) =>
        new(name, "test", "Fixture tool.", handler) { ResourceViewBinder = _ => new(name, "test", "Fixture tool.", handler) };

    private static async Task AssertClosed(AuximExecutionContext context)
    {
        Assert.Throws<ObjectDisposedException>(() => context.ListTools());
        Assert.Throws<ObjectDisposedException>(() => context.ResolveToolResourceAccesses("file.read", Args("/tmp/sentinel.txt")));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => context.InvokeToolAsync("file.read", Args("/tmp/sentinel.txt")));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => context.PublishContentDeltaAsync("late").AsTask());
    }

    private static Dictionary<string, object?> Args(string path) => new() { ["path"] = path };
    private static string ToolReply(IReadOnlyList<AgentMessage> messages, string id) =>
        Assert.Single(messages, message => message.Role == "tool" && message.ToolCallId == id).Content;

    private static AgentClientResponse Calls(params ToolCallRequest[] calls) => new("", calls);
    private static AgentClientResponse Answer() => new("done", []);

    private static IRuntimeEventSink Collect(List<RuntimeEvent> events) =>
        new DelegateRuntimeEventSink((value, _) =>
        {
            events.Add(value);
            return ValueTask.CompletedTask;
        });

    private sealed class Approval(Func<ApprovalRequest, CancellationToken, Task<ApprovalResponse>> request) : IApprovalHandler
    {
        public Task<ApprovalResponse> RequestAsync(ApprovalRequest input, CancellationToken token) => request(input, token);
    }

    private sealed class ObservingRunner(AuximAgentRunner runner) : IAgentRunner
    {
        public AuximExecutionContext? Context { get; private set; }

        public Task<AgentResult> RunAsync(AgentRunRequest request, CancellationToken token) => runner.RunAsync(request, token);

        public Task<AgentResult> RunInContextAsync(string input, AuximExecutionContext context)
        {
            Context = context;
            return runner.RunInContextAsync(input, context);
        }

        public Task<AgentResult> RunInContextAsync(
            string input, IReadOnlyList<AgentMessage> sessionContext, AuximExecutionContext context)
        {
            Context = context;
            return runner.RunInContextAsync(input, sessionContext, context);
        }
    }

    private class Model(params Func<IReadOnlyList<AgentMessage>, IReadOnlyList<ToolDefinition>, CancellationToken, AgentClientResponse>[] steps)
        : IToolCallingAgentClient
    {
        public int RequestCount { get; private set; }

        public Task<string> CompleteAsync(IReadOnlyList<AgentMessage> messages, CancellationToken token) =>
            throw new InvalidOperationException("Expected a tool-capable request.");

        public Task<AgentClientResponse> CompleteWithToolsAsync(
            IReadOnlyList<AgentMessage> messages, IReadOnlyList<ToolDefinition> tools, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.InRange(RequestCount, 0, steps.Length - 1);
            return Task.FromResult(steps[RequestCount++](messages, tools, token));
        }
    }

    private sealed class StreamingModel(params Func<IReadOnlyList<AgentMessage>, IReadOnlyList<ToolDefinition>, CancellationToken, AgentClientResponse>[] steps)
        : Model(steps), IStreamingToolCallingAgentClient
    {
        public async Task<AgentClientResponse> CompleteWithToolsStreamingAsync(IReadOnlyList<AgentMessage> messages,
            IReadOnlyList<ToolDefinition> tools, Func<string, CancellationToken, ValueTask> publishDelta, CancellationToken token)
        {
            await publishDelta("delta", token);
            return await CompleteWithToolsAsync(messages, tools, token);
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
