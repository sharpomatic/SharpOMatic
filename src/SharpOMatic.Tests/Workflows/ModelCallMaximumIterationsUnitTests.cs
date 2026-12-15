namespace SharpOMatic.Tests.Workflows;

public sealed class ModelCallMaximumIterationsUnitTests
{
    [Fact]
    public void Default_matches_the_function_invoking_chat_client()
    {
        using var client = new FunctionInvokingChatClient(new AlwaysCallsToolChatClient());

        Assert.Equal(ModelCallNodeEntity.DefaultMaximumIterations, client.MaximumIterationsPerRequest);
        Assert.Equal(ModelCallNodeEntity.DefaultMaximumIterations, GetNode(CreateWorkflow(maximumIterations: null)).MaximumIterations);
    }

    [Fact]
    public void Node_saved_before_the_property_existed_reads_back_with_the_default()
    {
        var root = JsonNode.Parse(WorkflowSnapshotSerializer.SerializeWorkflow(CreateWorkflow(maximumIterations: 120)))!;
        Assert.Equal(1, RemoveProperty(root, "maximumIterations"));

        var node = GetNode(WorkflowSnapshotSerializer.DeserializeWorkflow(root.ToJsonString()));

        Assert.Equal(ModelCallNodeEntity.DefaultMaximumIterations, node.MaximumIterations);
    }

    [Fact]
    public void Maximum_iterations_round_trips_through_the_workflow_snapshot()
    {
        var json = WorkflowSnapshotSerializer.SerializeWorkflow(CreateWorkflow(maximumIterations: 120));

        Assert.Contains("\"maximumIterations\":120", json.Replace(" ", string.Empty), StringComparison.Ordinal);
        Assert.Equal(120, GetNode(WorkflowSnapshotSerializer.DeserializeWorkflow(json)).MaximumIterations);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Limit_runs_that_many_tool_rounds_then_asks_once_more_without_tools(int maximumIterations)
    {
        var model = new AlwaysCallsToolChatClient();
        var invocations = 0;
        var tool = AIFunctionFactory.Create(
            () =>
            {
                invocations++;
                return "ok";
            },
            "Lookup"
        );
        using var client = new TestModelCaller().Create(model, maximumIterations);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "go")], new ChatOptions { Tools = [tool] });

        Assert.Equal(maximumIterations, invocations);
        Assert.Equal(maximumIterations + 1, model.Requests.Count);
        Assert.All(model.Requests.Take(maximumIterations), offeredTools => Assert.True(offeredTools));
        Assert.False(model.Requests[^1]);
        Assert.Equal("done", response.Text);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Maximum_iterations_below_one_is_rejected(int maximumIterations)
    {
        var exception = Assert.Throws<SharpOMaticException>(() => new TestModelCaller().Create(new AlwaysCallsToolChatClient(), maximumIterations));

        Assert.Contains("at least 1", exception.Message, StringComparison.Ordinal);
    }

    private static WorkflowEntity CreateWorkflow(int? maximumIterations)
    {
        var workflow = new WorkflowBuilder().WithName("Iterations").AddStart().AddModelCall("model").AddEnd().Connect("start", "model").Connect("model", "end").Build();
        if (maximumIterations is { } value)
            GetNode(workflow).MaximumIterations = value;

        return workflow;
    }

    private static ModelCallNodeEntity GetNode(WorkflowEntity workflow) => Assert.IsType<ModelCallNodeEntity>(workflow.Nodes.Single(item => item.Title == "model"));

    private static int RemoveProperty(JsonNode? node, string name)
    {
        var removed = 0;
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(pair => pair.Key).Where(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    obj.Remove(key);
                    removed++;
                }

                foreach (var child in obj.Select(pair => pair.Value).ToList())
                    removed += RemoveProperty(child, name);
                break;
            case JsonArray array:
                foreach (var child in array.ToList())
                    removed += RemoveProperty(child, name);
                break;
        }

        return removed;
    }

    /// <summary>Asks for a tool whenever one is offered and answers "done" otherwise, recording whether each request offered tools.</summary>
    private sealed class AlwaysCallsToolChatClient : IChatClient
    {
        public List<bool> Requests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var offersTools = options?.Tools is { Count: > 0 } && options.ToolMode is not NoneChatToolMode;
            Requests.Add(offersTools);
            var message = offersTools
                ? new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"call-{Requests.Count}", "Lookup", new Dictionary<string, object?>())])
                : new ChatMessage(ChatRole.Assistant, "done");
            return Task.FromResult(new ChatResponse(message));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class TestModelCaller : BaseModelCaller
    {
        public IChatClient Create(IChatClient chatClient, int maximumIterations) =>
            CreateFunctionInvokingChatClient(chatClient, toolServiceProvider: null, progressSink: null, maximumIterations);

        public override Task<ModelCallResult> Call(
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
            throw new NotSupportedException();
        }
    }
}
