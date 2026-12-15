#pragma warning disable OPENAI001, MAAI001
namespace SharpOMatic.Engine.Services;

public class OpenAIModelCaller(IEnumerable<IEngineNotification> engineNotifications) : BaseModelCaller
{
    private readonly IEnumerable<IEngineNotification> _engineNotifications = engineNotifications;

    public OpenAIModelCaller()
        : this([]) { }

    public override ModelFallbackFailure? ModelFallbackFailureOverride(Exception exception)
    {
        if (ModelFallbackFailureClassifier.Find<ClientResultException>(exception) is { } openAIException)
            return ModelFallbackFailureClassifier.ClassifyStatusCode(openAIException.Status);

        if (ModelFallbackFailureClassifier.Find<RequestFailedException>(exception) is { } azureException)
            return ModelFallbackFailureClassifier.ClassifyStatusCode(azureException.Status);

        return null;
    }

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
        // Get authentication method specific fields, allows for optional customization by user override mechanism
        (var authenticationModeConfig, var connectionFields) = GetAuthenticationFields(connector, connectorConfig, processContext);

        // Currently we only support models that can provide text input
        if (!HasCapability(model, modelConfig, "SupportsTextIn"))
            throw new SharpOMaticException("Model does not support text input.");

        // Setup the basic capabilities, then the more specialized options
        (var chatOptions, var rawActions) = SetupResponsesBasicCapabilities(model, modelConfig, processContext, threadContext, node);
        var jsonOutput = SetupStrucuturedOutput(chatOptions, model, modelConfig, processContext, node);
        var modelCallExitState = new ModelCallExitState();
        var agentServiceProvider = SetupToolCalling(chatOptions, rawActions, model, modelConfig, processContext, threadContext, node, modelCallExitState);

        // Generate the chat messages for input to the model
        List<ChatMessage> chat = [];
        AddChatInputPathMessages(chat, threadContext, node);
        await AddImageMessages(chat, model, modelConfig, processContext, threadContext, node);

        // Resolve the instructions and prompts as templates
        (var instructions, var prompt) = await ResolveInstructionsAndPrompt(chat, processContext, threadContext, node);
        (var agentClient, var modelName) = GetOpenAIResponseClient(model, modelConfig, authenticationModeConfig, connectionFields, await ResolveClientSettingsAsync(processContext.RepositoryService, node));

        // Use the Microsoft Agent Framework by creating an agent from the responses AI client, then run the agent call
        //
        // WORKAROUND: AsIChatClientWithStoredOutputDisabled forces stateless mode (StoredOutputEnabled=false).
        // The default stateful mode (StoredOutputEnabled=true) causes an intermittent HTTP 400
        // "No tool call found for function call output with call_id" when multiple tools are available.
        // The bug is inside FunctionInvokingChatClient (Microsoft.Extensions.AI): when the Responses API
        // returns a ConversationId on one turn but not the next, the framework misassembles the follow-up
        // request, breaking the strict function_call → function_call_output pairing the Responses API requires.
        // Track: https://github.com/microsoft/agent-framework/issues/3795
        // TO REVERT: replace the clientFactory lambda below with the commented-out original line.
        var agent = ApplyAgentTelemetry(
            agentClient.AsAIAgent(
                BuildAgentOptions(node, instructions),
                modelName,
                // Original (stateful): clientFactory: chatClient => CreateFunctionInvokingChatClient(chatClient, agentServiceProvider),
                clientFactory: _ => CreateFunctionInvokingChatClient(agentClient.AsIChatClientWithStoredOutputDisabled(modelName), agentServiceProvider, progressSink, node.MaximumIterations),
                services: agentServiceProvider
            ),
            agentServiceProvider
        );
        await EmitPromptStreamEvents(processContext, prompt, node.DisableStreamUser);
        var result = await CallConfiguredAgent(agent, chat, chatOptions, jsonOutput, node, progressSink, modelCallExitState);
        return result.ProviderModelName is null
            ? new ModelCallResult()
            {
                Chat = result.Chat,
                Responses = result.Responses,
                ResultValue = result.ResultValue,
                Usage = result.Usage,
                ProviderModelName = modelName,
                ExitContext = result.ExitContext,
                ExitContextPath = result.ExitContextPath,
            }
            : result;
    }

    public virtual (ResponsesClient client, string modelName) GetOpenAIResponseClient(
        Model model,
        ModelConfig modelConfig,
        AuthenticationModeConfig authenticationModeConfig,
        Dictionary<string, string?> connectionFields,
        ModelClientSettings? settings = null
    )
    {
        settings ??= ModelClientSettings.Default;

        foreach (var notification in _engineNotifications)
        {
            var responseClient = notification.OpenAIOverride(model, modelConfig, authenticationModeConfig, connectionFields, settings);
            if (responseClient is not null)
                return responseClient.Value;
        }

        var options = new OpenAIClientOptions();
        ApplyClientSettings(options, settings);
        if (!connectionFields.TryGetValue("api_key", out var apiKey) || string.IsNullOrWhiteSpace(apiKey))
            throw new SharpOMaticException("Connector api key not specified.");

        string? modelName;
        if (modelConfig.IsCustom)
        {
            if (!model.ParameterValues.TryGetValue("model_name", out modelName) || string.IsNullOrWhiteSpace(modelName))
                throw new SharpOMaticException("Model does not specify the custom model name");
        }
        else
            modelName = modelConfig.DisplayName;

        if (connectionFields.TryGetValue("organization_id", out var organizationId) && !string.IsNullOrWhiteSpace(organizationId))
            options.OrganizationId = organizationId;

        if (connectionFields.TryGetValue("project_id", out var projectId) && !string.IsNullOrWhiteSpace(projectId))
            options.ProjectId = projectId;

        var client = new OpenAIClient(new ApiKeyCredential(apiKey ?? ""), options);
        return (client.GetResponsesClient(), modelName);
    }

    // One try per call: the engine owns retry and fallback, so the SDK must not retry underneath it.
    internal static void ApplyClientSettings(ClientPipelineOptions options, ModelClientSettings settings)
    {
        options.NetworkTimeout = settings.Timeout;
        options.RetryPolicy = new ClientRetryPolicy(maxRetries: 0);
    }

    protected virtual (AuthenticationModeConfig, Dictionary<string, string?>) GetAuthenticationFields(Connector connector, ConnectorConfig connectorConfig, ProcessContext processContext)
    {
        var authenticationModel = connectorConfig.AuthModes.FirstOrDefault(a => a.Id == connector.AuthenticationModeId);
        if (authenticationModel is null)
            throw new SharpOMaticException("Connector has no selected authentication method");

        // Copy only the relevant connector fields into a new dictionary
        Dictionary<string, string?> connectionFields = [];
        foreach (var field in authenticationModel.Fields)
            if (connector.FieldValues.TryGetValue(field.Name, out var fieldValue))
                connectionFields.Add(field.Name, fieldValue);

        // Allow the user notifications to customize the field values
        var notifications = processContext.ServiceScope.ServiceProvider.GetServices<IEngineNotification>();
        foreach (var notification in notifications)
            notification.ConnectionOverride(processContext.Run.RunId, processContext.Run.WorkflowId, processContext.Run.ConversationId, connector.ConfigId, authenticationModel, connectionFields);

        return (authenticationModel, connectionFields);
    }

    protected virtual (ChatOptions, List<Action<CreateResponseOptions>>) SetupResponsesBasicCapabilities(
        Model model,
        ModelConfig modelConfig,
        ProcessContext processContext,
        ThreadContext threadContext,
        ModelCallNodeEntity node,
        ChatOptions? chatOptions = null
    )
    {
        // Mostly we have set the ChatOptions but sometimes we have to drop down to the Responses AI specific
        // ResponseCreationOptions. The factory must build a new instance per call: the chat client asks for one
        // on every provider round trip and then adds the converted messages, tools and instructions to it. A tool
        // loop makes several round trips within a single run, so handing back one captured instance lets each
        // round trip append to the previous one's content, sending N copies of the whole request on the Nth call.
        // The seed actions are replayed onto each new instance so configuration still applies to all of them.
        List<Action<CreateResponseOptions>> rawActions = [];
        chatOptions =
            chatOptions
            ?? new ChatOptions()
            {
                AdditionalProperties = [],
                RawRepresentationFactory = (_) =>
                {
                    var options = new CreateResponseOptions();
                    foreach (var rawAction in rawActions)
                        rawAction(options);
                    return options;
                },
            };

        // Setup common capabilites using base class
        chatOptions = SetupBasicCapabilities(model, modelConfig, processContext, threadContext, node, chatOptions);

        if (GetCapabilityString(model, modelConfig, node, "SupportsReasoningEffort", "reasoning_effort", out string reasoningEffort))
            rawActions.Add(options => options.ReasoningOptions = new ResponseReasoningOptions() { ReasoningEffortLevel = new ResponseReasoningEffortLevel(reasoningEffort.ToLower()) });

        return (chatOptions, rawActions);
    }

    protected virtual IServiceProvider SetupToolCalling(
        ChatOptions chatOptions,
        List<Action<CreateResponseOptions>> rawActions,
        Model model,
        ModelConfig modelConfig,
        ProcessContext processContext,
        ThreadContext threadContext,
        ModelCallNodeEntity node,
        ModelCallExitState? modelCallExitState = null
    )
    {
        var agentServiceProvider = processContext.ServiceScope.ServiceProvider;
        if (HasCapability(model, modelConfig, "SupportsToolCalling"))
        {
            if (GetCapabilityBool(model, modelConfig, node, "SupportsToolCalling", "parallel_tool_calls", out bool parallelToolCalls))
                rawActions.Add(options => options.ParallelToolCallsEnabled = parallelToolCalls);

            // Process all the other tool calling functionality which is common
            agentServiceProvider = SetupToolCalling(chatOptions, model, modelConfig, processContext, threadContext, node, modelCallExitState);
        }

        return agentServiceProvider;
    }
}
