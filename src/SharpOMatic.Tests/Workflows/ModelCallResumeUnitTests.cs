namespace SharpOMatic.Tests.Workflows;

public sealed class ModelCallResumeUnitTests
{
    private const string ConnectorConfigId = "resume-test";

    [Fact]
    public void Resume_messages_drop_reasoning_errors_and_usage_without_changing_the_original()
    {
        var reasoning = new TextReasoningContent("thinking") { ProtectedData = "encrypted" };
        List<ChatMessage> completed =
        [
            new(ChatRole.Assistant, [reasoning, new FunctionCallContent("call-1", "do_work", new Dictionary<string, object?>()), new UsageContent(new UsageDetails { InputTokenCount = 1 })]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "ok")]),
            new(ChatRole.Assistant, [new ErrorContent("Model deployment rate limit exceeded") { ErrorCode = "no_capacity" }]),
        ];

        var resume = ModelCallResumeHelper.BuildResumeMessages(completed);

        Assert.Equal(2, resume.Count);
        Assert.All(resume, message => Assert.DoesNotContain(message.Contents, content => content is TextReasoningContent or ErrorContent or UsageContent));
        Assert.Single(resume[0].Contents.OfType<FunctionCallContent>());
        Assert.Single(resume[1].Contents.OfType<FunctionResultContent>());
        Assert.Equal(3, completed[0].Contents.Count);
        Assert.Equal(3, completed.Count);
    }

    [Fact]
    public void Resume_messages_keep_every_complete_round_in_order()
    {
        List<ChatMessage> completed =
        [
            Call("call-1"),
            Result("call-1"),
            new(ChatRole.Assistant, "Working on the next part."),
            Call("call-2"),
            Result("call-2"),
        ];

        var resume = ModelCallResumeHelper.BuildResumeMessages(completed);

        Assert.Equal(completed.Select(Describe), resume.Select(Describe));
    }

    [Fact]
    public void Resume_messages_stop_at_a_tool_call_that_has_no_result()
    {
        List<ChatMessage> completed = [Call("call-1"), Result("call-1"), Call("call-2")];

        var resume = ModelCallResumeHelper.BuildResumeMessages(completed);

        Assert.Equal(2, resume.Count);
        Assert.Equal("call-1", Assert.Single(resume[0].Contents.OfType<FunctionCallContent>()).CallId);
    }

    [Fact]
    public void Resume_messages_stop_at_a_round_where_only_some_parallel_calls_have_results()
    {
        List<ChatMessage> completed =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("call-1", "do_work"), new FunctionCallContent("call-2", "do_work")]),
            Result("call-1"),
            Call("call-3"),
            Result("call-3"),
        ];

        var resume = ModelCallResumeHelper.BuildResumeMessages(completed);

        Assert.Empty(resume);
    }

    [Fact]
    public void Resume_messages_drop_a_result_that_has_no_call()
    {
        List<ChatMessage> completed = [Result("call-9"), new(ChatRole.Assistant, "Hello.")];

        var resume = ModelCallResumeHelper.BuildResumeMessages(completed);

        var message = Assert.Single(resume);
        Assert.Equal("Hello.", message.Text);
    }

    [Fact]
    public void Resume_messages_match_calls_and_results_by_count_when_the_provider_gives_no_ids()
    {
        List<ChatMessage> completed = [Call(string.Empty), Result(string.Empty)];

        var resume = ModelCallResumeHelper.BuildResumeMessages(completed);

        Assert.Equal(2, resume.Count);
    }

    [Fact]
    public async Task A_call_that_ran_tools_cannot_continue_on_the_next_model_without_a_captured_conversation()
    {
        var caller = new ScriptedModelCaller(async (model, progressSink) =>
        {
            if (model.Name == "Primary")
            {
                await progressSink.OnToolInvocationStartedAsync("do_work");
                await progressSink.OnToolCallResultAsync("tool-message", "call-1", "ok");
                throw new HttpRequestException("Unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable);
            }

            return Reply("fallback");
        });
        var (provider, workflow) = await CreateProviderAndWorkflow(caller, 1, "Primary", "Fallback");
        await using var providerScope = provider;

        var run = await RunWorkflow(provider, workflow);

        Assert.Equal(RunStatus.Failed, run.RunStatus);
        Assert.Equal(["Primary"], caller.ModelNames);
    }

    [Fact]
    public async Task A_request_that_streamed_output_is_never_continued_even_with_a_captured_conversation()
    {
        var caller = new ScriptedModelCaller(async (model, progressSink) =>
        {
            if (model.Name == "Primary")
            {
                await progressSink.OnToolInvocationStartedAsync("do_work");
                await progressSink.OnToolCallResultAsync("tool-message", "call-1", "ok");
                progressSink.RecordResumeCheckpoint([Call("call-1"), Result("call-1")], usage: null);
                await progressSink.OnTextDeltaAsync("partial", "Some words the user has already seen");
                throw new HttpRequestException("Unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable);
            }

            return Reply("fallback");
        });
        var (provider, workflow) = await CreateProviderAndWorkflow(caller, 1, "Primary", "Fallback");
        await using var providerScope = provider;

        var run = await RunWorkflow(provider, workflow);

        Assert.Equal(RunStatus.Failed, run.RunStatus);
        Assert.Equal(["Primary"], caller.ModelNames);
    }

    [Fact]
    public async Task A_captured_conversation_lets_the_next_model_continue_and_the_failed_attempt_reports_its_usage()
    {
        IReadOnlyList<ChatMessage>? handedOver = null;
        var caller = new ScriptedModelCaller(async (model, progressSink) =>
        {
            if (model.Name == "Primary")
            {
                await progressSink.OnToolInvocationStartedAsync("do_work");
                await progressSink.OnToolCallResultAsync("tool-message", "call-1", "ok");
                progressSink.RecordResumeCheckpoint([Call("call-1"), Result("call-1")], new UsageDetails { InputTokenCount = 1234, OutputTokenCount = 56 });
                throw new HttpRequestException("Unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable);
            }

            handedOver = progressSink.ResumeMessages.ToList();
            return Reply("fallback");
        });
        var (provider, workflow) = await CreateProviderAndWorkflow(caller, 1, "Primary", "Fallback");
        await using var providerScope = provider;

        var run = await RunWorkflow(provider, workflow);

        Assert.Equal(RunStatus.Success, run.RunStatus);
        Assert.Equal(["Primary", "Fallback"], caller.ModelNames);
        Assert.Equal(2, handedOver?.Count);

        // The user prompt was streamed by the first attempt, so the continuing attempt must not stream it again.
        Assert.Equal([false, true], caller.DisableStreamUser);
        var metrics = Assert.IsType<TestRepositoryService>(provider.GetRequiredService<IRepositoryService>()).GetModelCallMetrics().OrderBy(metric => metric.AttemptNumber).ToList();
        Assert.False(metrics[0].Succeeded);
        Assert.Equal(1234, metrics[0].InputTokens);
        Assert.Equal(56, metrics[0].OutputTokens);
        Assert.True(metrics[1].Succeeded);
        Assert.Null(metrics[1].InputTokens);
    }

    [Fact]
    public async Task Each_model_continues_from_everything_the_earlier_models_completed()
    {
        var seen = new List<int>();
        var caller = new ScriptedModelCaller(async (model, progressSink) =>
        {
            seen.Add(progressSink.ResumeMessages.Count);
            if (model.Name != "Third")
            {
                await progressSink.OnToolInvocationStartedAsync("do_work");
                await progressSink.OnToolCallResultAsync("tool-message", model.Name!, "ok");
                progressSink.RecordResumeCheckpoint([Call(model.Name!), Result(model.Name!)], usage: null);
                throw new HttpRequestException("Unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable);
            }

            return Reply("third");
        });
        var (provider, workflow) = await CreateProviderAndWorkflow(caller, 1, "First", "Second", "Third");
        await using var providerScope = provider;

        var run = await RunWorkflow(provider, workflow);

        Assert.Equal(RunStatus.Success, run.RunStatus);
        Assert.Equal([0, 2, 4], seen);
    }

    [Fact]
    public async Task A_failure_after_tool_calls_continues_on_the_fallback_without_repeating_the_tools_or_reasoning()
    {
        var toolRuns = 0;
        var primary = new ScriptedChatClient(request =>
            request switch
            {
                1 =>
                [
                    new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(string.Empty) { ProtectedData = "encrypted" }, new FunctionCallContent("call-1", "do_work", new Dictionary<string, object?>())]),
                    new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(new UsageDetails { InputTokenCount = 100, OutputTokenCount = 20 })]),
                ],
                _ => [new ChatResponseUpdate(ChatRole.Assistant, [new ErrorContent("Model deployment rate limit exceeded") { ErrorCode = "no_capacity" }])],
            }
        );
        var fallback = new ScriptedChatClient(_ => [new ChatResponseUpdate(ChatRole.Assistant, "all done")]);
        var caller = new ChatClientModelCaller(new Dictionary<string, IChatClient> { ["Primary"] = primary, ["Fallback"] = fallback }, () => AIFunctionFactory.Create(() => { toolRuns += 1; return "ok"; }, "do_work"));
        var (provider, workflow) = await CreateProviderAndWorkflow(caller, 1, "Primary", "Fallback");
        await using var providerScope = provider;

        var run = await RunWorkflow(provider, workflow);

        Assert.True(run.RunStatus == RunStatus.Success, run.Error);
        Assert.Equal(1, toolRuns);
        Assert.Equal(["Primary", "Fallback"], caller.ModelNames);
        Assert.Equal(2, primary.Requests.Count);
        Assert.Equal(["user:text", "assistant:call", "tool:result"], Assert.Single(fallback.Requests));
        Assert.Contains("all done", run.OutputContext, StringComparison.Ordinal);
        Assert.Contains("do_work", run.OutputContext, StringComparison.Ordinal);
        var metrics = Assert.IsType<TestRepositoryService>(provider.GetRequiredService<IRepositoryService>()).GetModelCallMetrics().OrderBy(metric => metric.AttemptNumber).ToList();
        Assert.Equal(2, metrics.Count);
        Assert.False(metrics[0].Succeeded);
        Assert.Equal(100, metrics[0].InputTokens);
        Assert.True(metrics[1].Succeeded);

        // What the first attempt streamed is recorded once, and the continuing attempt adds only its own output.
        var events = await Assert.IsType<TestRepositoryService>(provider.GetRequiredService<IRepositoryService>()).GetRunStreamEvents(run.RunId);
        Assert.Single(events, streamEvent => streamEvent.EventKind == StreamEventKind.ToolCallStart);
        Assert.Single(events, streamEvent => streamEvent.EventKind == StreamEventKind.ToolCallResult);
        Assert.Single(events, streamEvent => streamEvent.EventKind == StreamEventKind.TextStart);
    }

    [Fact]
    public async Task A_failed_request_is_retried_on_the_same_model_from_where_it_stopped()
    {
        var toolRuns = 0;
        var primary = new ScriptedChatClient(request =>
            request switch
            {
                1 => [new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call-1", "do_work", new Dictionary<string, object?>())])],
                2 => [new ChatResponseUpdate(ChatRole.Assistant, [new ErrorContent("Model deployment rate limit exceeded") { ErrorCode = "no_capacity" }])],
                _ => [new ChatResponseUpdate(ChatRole.Assistant, "all done")],
            }
        );
        var fallback = new ScriptedChatClient(_ => [new ChatResponseUpdate(ChatRole.Assistant, "fallback")]);
        var caller = new ChatClientModelCaller(new Dictionary<string, IChatClient> { ["Primary"] = primary, ["Fallback"] = fallback }, () => AIFunctionFactory.Create(() => { toolRuns += 1; return "ok"; }, "do_work"));
        var (provider, workflow) = await CreateProviderAndWorkflow(caller, 2, "Primary", "Fallback");
        await using var providerScope = provider;

        var run = await RunWorkflow(provider, workflow);

        Assert.True(run.RunStatus == RunStatus.Success, run.Error);
        Assert.Equal(1, toolRuns);
        Assert.Equal(["Primary", "Primary"], caller.ModelNames);
        Assert.Empty(fallback.Requests);
        Assert.Equal(["user:text", "assistant:call", "tool:result"], primary.Requests[2]);
        var metrics = Assert.IsType<TestRepositoryService>(provider.GetRequiredService<IRepositoryService>()).GetModelCallMetrics().OrderBy(metric => metric.TryNumber).ToList();
        Assert.Equal([1, 2], metrics.Select(metric => metric.TryNumber));
        Assert.Equal([1, 1], metrics.Select(metric => metric.AttemptNumber));
    }

    [Fact]
    public async Task A_request_that_failed_after_streaming_text_is_not_continued_on_the_fallback()
    {
        var toolRuns = 0;
        var primary = new ScriptedChatClient(request =>
            request switch
            {
                1 => [new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call-1", "do_work", new Dictionary<string, object?>())])],
                _ =>
                [
                    new ChatResponseUpdate(ChatRole.Assistant, "Some words the user has already seen"),
                    new ChatResponseUpdate(ChatRole.Assistant, [new ErrorContent("Model deployment rate limit exceeded") { ErrorCode = "no_capacity" }]),
                ],
            }
        );
        var fallback = new ScriptedChatClient(_ => [new ChatResponseUpdate(ChatRole.Assistant, "fallback")]);
        var caller = new ChatClientModelCaller(new Dictionary<string, IChatClient> { ["Primary"] = primary, ["Fallback"] = fallback }, () => AIFunctionFactory.Create(() => { toolRuns += 1; return "ok"; }, "do_work"));
        var (provider, workflow) = await CreateProviderAndWorkflow(caller, 1, "Primary", "Fallback");
        await using var providerScope = provider;

        var run = await RunWorkflow(provider, workflow);

        Assert.Equal(RunStatus.Failed, run.RunStatus);
        Assert.Equal(1, toolRuns);
        Assert.Equal(["Primary"], caller.ModelNames);
        Assert.Empty(fallback.Requests);
    }

    [Fact]
    public async Task A_request_that_throws_is_continued_on_the_fallback_like_one_that_returns_an_error()
    {
        var toolRuns = 0;
        var primary = new ScriptedChatClient(request =>
        {
            if (request == 1)
                return [new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call-1", "do_work", new Dictionary<string, object?>())])];

            throw new HttpRequestException("Unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable);
        });
        var fallback = new ScriptedChatClient(_ => [new ChatResponseUpdate(ChatRole.Assistant, "all done")]);
        var caller = new ChatClientModelCaller(new Dictionary<string, IChatClient> { ["Primary"] = primary, ["Fallback"] = fallback }, () => AIFunctionFactory.Create(() => { toolRuns += 1; return "ok"; }, "do_work"));
        var (provider, workflow) = await CreateProviderAndWorkflow(caller, 1, "Primary", "Fallback");
        await using var providerScope = provider;

        var run = await RunWorkflow(provider, workflow);

        Assert.True(run.RunStatus == RunStatus.Success, run.Error);
        Assert.Equal(1, toolRuns);
        Assert.Equal(["user:text", "assistant:call", "tool:result"], Assert.Single(fallback.Requests));
    }

    [Fact]
    public async Task A_tool_that_keeps_failing_fails_the_call_instead_of_continuing_on_the_fallback()
    {
        var toolRuns = 0;
        var primary = new ScriptedChatClient(_ => [new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call-1", "do_work", new Dictionary<string, object?>())])]);
        var fallback = new ScriptedChatClient(_ => [new ChatResponseUpdate(ChatRole.Assistant, "fallback")]);
        var caller = new ChatClientModelCaller(
            new Dictionary<string, IChatClient> { ["Primary"] = primary, ["Fallback"] = fallback },
            () =>
                AIFunctionFactory.Create(
                    (Func<string>)(
                        () =>
                        {
                            toolRuns += 1;
                            throw new InvalidOperationException("The tool failed");
                        }
                    ),
                    "do_work"
                )
        );
        var (provider, workflow) = await CreateProviderAndWorkflow(caller, 1, "Primary", "Fallback");
        await using var providerScope = provider;

        var run = await RunWorkflow(provider, workflow);

        // The function-invoking chat client reports a failed tool to the model as a result and only gives up after
        // repeated failures, so the tool may run more than once. What matters is that the fallback never takes over.
        Assert.Equal(RunStatus.Failed, run.RunStatus);
        Assert.True(toolRuns >= 1);
        Assert.Equal(["Primary"], caller.ModelNames);
        Assert.Empty(fallback.Requests);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("Weighing up the next step", false)]
    public async Task Reasoning_before_a_failure_only_stops_the_fallback_when_it_showed_the_user_something(string reasoningText, bool continues)
    {
        var primary = new ScriptedChatClient(request =>
            request == 1
                ? [new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call-1", "do_work", new Dictionary<string, object?>())])]
                : [new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(reasoningText) { ProtectedData = "encrypted" }]), new ChatResponseUpdate(ChatRole.Assistant, [new ErrorContent("Model deployment rate limit exceeded") { ErrorCode = "no_capacity" }])]
        );
        var fallback = new ScriptedChatClient(_ => [new ChatResponseUpdate(ChatRole.Assistant, "all done")]);
        var caller = new ChatClientModelCaller(new Dictionary<string, IChatClient> { ["Primary"] = primary, ["Fallback"] = fallback }, () => AIFunctionFactory.Create(() => "ok", "do_work"));
        var (provider, workflow) = await CreateProviderAndWorkflow(caller, 1, "Primary", "Fallback");
        await using var providerScope = provider;

        var run = await RunWorkflow(provider, workflow);

        Assert.Equal(continues ? RunStatus.Success : RunStatus.Failed, run.RunStatus);
        Assert.Equal(continues ? 1 : 0, fallback.Requests.Count);
    }

    [Fact]
    public async Task A_failed_retry_does_not_carry_the_conversation_twice_when_the_fallback_takes_over()
    {
        var toolRuns = 0;
        var primary = new ScriptedChatClient(request =>
            request == 1
                ? [new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call-1", "do_work", new Dictionary<string, object?>())])]
                : [new ChatResponseUpdate(ChatRole.Assistant, [new ErrorContent("Model deployment rate limit exceeded") { ErrorCode = "no_capacity" }])]
        );
        var fallback = new ScriptedChatClient(_ => [new ChatResponseUpdate(ChatRole.Assistant, "all done")]);
        var caller = new ChatClientModelCaller(new Dictionary<string, IChatClient> { ["Primary"] = primary, ["Fallback"] = fallback }, () => AIFunctionFactory.Create(() => { toolRuns += 1; return "ok"; }, "do_work"));
        var (provider, workflow) = await CreateProviderAndWorkflow(caller, 2, "Primary", "Fallback");
        await using var providerScope = provider;

        var run = await RunWorkflow(provider, workflow);

        Assert.True(run.RunStatus == RunStatus.Success, run.Error);
        Assert.Equal(1, toolRuns);
        Assert.Equal(["Primary", "Primary", "Fallback"], caller.ModelNames);
        Assert.Equal(["user:text", "assistant:call", "tool:result"], primary.Requests[2]);
        Assert.Equal(["user:text", "assistant:call", "tool:result"], Assert.Single(fallback.Requests));
    }

    [Fact]
    public async Task The_result_keeps_the_text_the_earlier_attempt_produced_before_its_tool_call()
    {
        var primary = new ScriptedChatClient(request =>
            request == 1
                ? [new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("Step one. "), new FunctionCallContent("call-1", "do_work", new Dictionary<string, object?>())])]
                : [new ChatResponseUpdate(ChatRole.Assistant, [new ErrorContent("Model deployment rate limit exceeded") { ErrorCode = "no_capacity" }])]
        );
        var fallback = new ScriptedChatClient(_ => [new ChatResponseUpdate(ChatRole.Assistant, "Step two.")]);
        var caller = new ChatClientModelCaller(new Dictionary<string, IChatClient> { ["Primary"] = primary, ["Fallback"] = fallback }, () => AIFunctionFactory.Create(() => "ok", "do_work"));
        var (provider, workflow) = await CreateProviderAndWorkflow(caller, 1, "Primary", "Fallback");
        await using var providerScope = provider;

        var run = await RunWorkflow(provider, workflow);

        Assert.True(run.RunStatus == RunStatus.Success, run.Error);
        Assert.Contains("Step one. Step two.", run.OutputContext, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_batch_call_that_ran_tools_is_not_continued_because_its_completed_rounds_cannot_be_recovered()
    {
        var toolRuns = 0;
        var primary = new ScriptedChatClient(request =>
            request == 1
                ? [new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call-1", "do_work", new Dictionary<string, object?>())])]
                : [new ChatResponseUpdate(ChatRole.Assistant, [new ErrorContent("Model deployment rate limit exceeded") { ErrorCode = "no_capacity" }])]
        );
        var fallback = new ScriptedChatClient(_ => [new ChatResponseUpdate(ChatRole.Assistant, "fallback")]);
        var caller = new ChatClientModelCaller(new Dictionary<string, IChatClient> { ["Primary"] = primary, ["Fallback"] = fallback }, () => AIFunctionFactory.Create(() => { toolRuns += 1; return "ok"; }, "do_work"));
        var (provider, workflow) = await CreateProviderAndWorkflow(caller, 1, ["Primary", "Fallback"], batchOutput: true, notification: null);
        await using var providerScope = provider;

        var run = await RunWorkflow(provider, workflow);

        Assert.Equal(RunStatus.Failed, run.RunStatus);
        Assert.Equal(1, toolRuns);
        Assert.Equal(["Primary"], caller.ModelNames);
        Assert.Empty(fallback.Requests);
    }

    [Fact]
    public async Task A_host_can_still_veto_continuing_after_tool_calls()
    {
        var notification = new VetoNotification();
        var caller = new ScriptedModelCaller(async (model, progressSink) =>
        {
            if (model.Name == "Primary")
            {
                await progressSink.OnToolInvocationStartedAsync("do_work");
                await progressSink.OnToolCallResultAsync("tool-message", "call-1", "ok");
                progressSink.RecordResumeCheckpoint([Call("call-1"), Result("call-1")], usage: null);
                throw new HttpRequestException("Unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable);
            }

            return Reply("fallback");
        });
        var (provider, workflow) = await CreateProviderAndWorkflow(caller, 1, ["Primary", "Fallback"], batchOutput: false, notification);
        await using var providerScope = provider;

        var run = await RunWorkflow(provider, workflow);

        Assert.Equal(RunStatus.Failed, run.RunStatus);
        Assert.Equal(["Primary"], caller.ModelNames);
        Assert.True(Assert.Single(notification.Contexts).ToolInvocationStarted);
    }

    private static ChatMessage Call(string callId) => new(ChatRole.Assistant, [new FunctionCallContent(callId, "do_work", new Dictionary<string, object?>())]);

    private static ChatMessage Result(string callId) => new(ChatRole.Tool, [new FunctionResultContent(callId, "ok")]);

    private static ModelCallResult Reply(string text) =>
        new()
        {
            Chat = [],
            Responses = [new ChatMessage(ChatRole.Assistant, [new TextContent(text)])],
            ResultValue = text,
        };

    private static string Describe(ChatMessage message) =>
        $"{message.Role.Value}:{string.Join(",", message.Contents.Select(content => content switch
        {
            TextContent => "text",
            FunctionCallContent => "call",
            FunctionResultContent => "result",
            TextReasoningContent => "reasoning",
            _ => content.GetType().Name,
        }))}";

    private static Task<(ServiceProvider Provider, WorkflowEntity Workflow)> CreateProviderAndWorkflow(IModelCaller caller, int maxTries, params string[] modelNames) =>
        CreateProviderAndWorkflow(caller, maxTries, modelNames, batchOutput: false, notification: null);

    private static async Task<(ServiceProvider Provider, WorkflowEntity Workflow)> CreateProviderAndWorkflow(
        IModelCaller caller,
        int maxTries,
        string[] modelNames,
        bool batchOutput,
        IEngineNotification? notification
    )
    {
        var provider = WorkflowRunner.BuildProvider(services =>
        {
            if (notification is not null)
                services.AddSingleton(notification);

            services.Configure<ModelRetryOptions>(options =>
            {
                options.MaxTries = maxTries;
                options.BaseDelay = TimeSpan.Zero;
                options.JitterFactor = 0;
            });
            services.AddKeyedSingleton(ConnectorConfigId, caller);
        });
        var repository = provider.GetRequiredService<IRepositoryService>();

        var models = new List<Model>();
        foreach (var name in modelNames)
        {
            var model = new Model
            {
                Version = 1,
                ModelId = Guid.NewGuid(),
                Name = name,
                Description = name,
                ConfigId = "resume-model-config",
                ConnectorId = Guid.NewGuid(),
                CustomCapabilities = [],
                ParameterValues = [],
            };
            await SeedMetadata(repository, model);
            models.Add(model);
        }

        var workflow = new WorkflowBuilder().WithName("Resume Workflow").AddStart().AddModelCall("model").AddEnd().Connect("start", "model").Connect("model", "end").Build();
        WorkflowSchemaUpgrader.Upgrade(workflow);
        var node = Assert.IsType<ModelCallNodeEntity>(workflow.Nodes.Single(item => item.Title == "model"));
        node.Prompt = "Do the work";
        node.TextOutputPath = "reply";
        node.ChatOutputPath = "chat";
        node.BatchOutput = batchOutput;
        node.Models = models.Select(model => new ModelCallModelDefinition { ModelId = model.ModelId, ParameterValues = [] }).ToList();
        await repository.UpsertWorkflow(workflow);
        return (provider, workflow);
    }

    private static async Task SeedMetadata(IRepositoryService repository, Model model)
    {
        await repository.UpsertConnectorConfig(
            new ConnectorConfig
            {
                Version = 1,
                ConfigId = ConnectorConfigId,
                DisplayName = "Resume test",
                Description = string.Empty,
                AuthModes = [],
            }
        );
        await repository.UpsertConnector(
            new Connector
            {
                Version = 1,
                ConnectorId = model.ConnectorId!.Value,
                Name = $"{model.Name} connector",
                Description = string.Empty,
                ConfigId = ConnectorConfigId,
                AuthenticationModeId = string.Empty,
                FieldValues = [],
            }
        );
        await repository.UpsertModelConfig(
            new ModelConfig
            {
                Version = 1,
                ConfigId = model.ConfigId,
                DisplayName = "Resume model",
                Description = string.Empty,
                ConnectorConfigId = ConnectorConfigId,
                IsCustom = false,
                Capabilities = [new ModelCapability { Name = "SupportsTextIn", DisplayName = "Text input" }],
                ParameterFields = [],
            }
        );
        await repository.UpsertModel(model);
    }

    private static async Task<Run> RunWorkflow(ServiceProvider provider, WorkflowEntity workflow)
    {
        using var cts = new CancellationTokenSource();
        var executionService = provider.GetRequiredService<INodeExecutionService>();
        var queueTask = executionService.RunQueueAsync(cts.Token);
        try
        {
            await using var scope = provider.CreateAsyncScope();
            var engine = scope.ServiceProvider.GetRequiredService<IEngineService>();
            var run = await engine.StartWorkflowRunAndWait(workflow.Id, new ContextObject());
            await Task.Delay(50);
            return run;
        }
        finally
        {
            cts.Cancel();
            await queueTask;
        }
    }

    private sealed class VetoNotification : IEngineNotification
    {
        public List<ModelFallbackDecisionContext> Contexts { get; } = [];

        public ValueTask<bool?> ModelFallbackOverride(ModelFallbackDecisionContext context, CancellationToken cancellationToken = default)
        {
            Contexts.Add(context);
            return ValueTask.FromResult<bool?>(false);
        }
    }

    private sealed class ScriptedModelCaller(Func<Model, IModelCallProgressSink, Task<ModelCallResult>> script) : IModelCaller
    {
        public List<string?> ModelNames { get; } = [];

        public List<bool> DisableStreamUser { get; } = [];

        public ModelFallbackFailure? ModelFallbackFailureOverride(Exception exception) => null;

        public Task<ModelCallResult> Call(
            Model model,
            ModelConfig modelConfig,
            Connector connector,
            ConnectorConfig connectorConfig,
            ProcessContext processContext,
            ThreadContext threadContext,
            ModelCallNodeEntity node,
            IModelCallProgressSink progressSink
        )
        {
            ModelNames.Add(model.Name);
            DisableStreamUser.Add(node.DisableStreamUser);
            return script(model, progressSink);
        }
    }

    // Runs the real streaming path and tool loop, with a scripted chat client standing in for each provider.
    private sealed class ChatClientModelCaller(IReadOnlyDictionary<string, IChatClient> clients, Func<AITool> createTool) : BaseModelCaller
    {
        public List<string?> ModelNames { get; } = [];

        public override async Task<ModelCallResult> Call(
            Model model,
            ModelConfig modelConfig,
            Connector connector,
            ConnectorConfig connectorConfig,
            ProcessContext processContext,
            ThreadContext threadContext,
            ModelCallNodeEntity node,
            IModelCallProgressSink progressSink
        )
        {
            ModelNames.Add(model.Name);
            var services = processContext.ServiceScope.ServiceProvider;
            var agent = new ChatClientAgent(CreateFunctionInvokingChatClient(clients[model.Name!], services, progressSink), BuildAgentOptions(node, node.Instructions, model.Name), services: services);

            return await CallConfiguredAgent(agent, [new ChatMessage(ChatRole.User, "Do the work")], new ChatOptions { Tools = [createTool()] }, jsonOutput: false, node, progressSink);
        }
    }

    private sealed class ScriptedChatClient(Func<int, IReadOnlyList<ChatResponseUpdate>> script) : IChatClient
    {
        private int _requestCount;

        public List<string[]> Requests { get; } = [];

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default
        )
        {
            Requests.Add(messages.Select(Describe).ToArray());
            _requestCount += 1;

            await Task.Yield();
            foreach (var update in script(_requestCount))
                yield return update;
        }

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.Select(Describe).ToArray());
            _requestCount += 1;

            await Task.Yield();
            return script(_requestCount).ToChatResponse();
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
