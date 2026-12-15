namespace SharpOMatic.Engine.Services;

public class GoogleGenAIModelCaller(IEnumerable<IEngineNotification> engineNotifications) : BaseModelCaller
{
    private readonly IEnumerable<IEngineNotification> _engineNotifications = engineNotifications;

    public GoogleGenAIModelCaller()
        : this([]) { }

    public override ModelFallbackFailure? ModelFallbackFailureOverride(Exception exception)
    {
        if (ModelFallbackFailureClassifier.Find<ClientError>(exception) is { } clientError)
        {
            return clientError.StatusCode > 0
                ? ModelFallbackFailureClassifier.ClassifyStatusCode(clientError.StatusCode)
                : new ModelFallbackFailure(ModelFallbackFailureCategory.InvalidRequest, StatusCode: null, RetryAfter: null, IsTransient: false);
        }

        if (ModelFallbackFailureClassifier.Find<ServerError>(exception) is { } serverError)
        {
            return serverError.StatusCode > 0
                ? ModelFallbackFailureClassifier.ClassifyStatusCode(serverError.StatusCode)
                : new ModelFallbackFailure(ModelFallbackFailureCategory.ProviderUnavailable, StatusCode: null, RetryAfter: null, IsTransient: true);
        }

        if (ModelFallbackFailureClassifier.Find<System.Net.WebSockets.WebSocketException>(exception) is not null)
            return new ModelFallbackFailure(ModelFallbackFailureCategory.Network, StatusCode: null, RetryAfter: null, IsTransient: true);

        return null;
    }

    public override ModelRetryDecision? ModelRetryOverride(ModelRetryDecisionContext context)
    {
        // Google reports both capacity shedding and a genuinely overrunning request as
        // "Deadline expired before operation could complete", separated only by the status code.
        // A 503 is shed before generation and normally clears, but a 504 means the request could not
        // finish inside Google's own deadline, so repeating it unchanged just spends another deadline.
        if (ModelFallbackFailureClassifier.Find<ServerError>(context.Exception) is { StatusCode: 504 })
            return new ModelRetryDecision(false, TimeSpan.Zero);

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
        var chatOptions = SetupGoogleBasicCapabilities(model, modelConfig, processContext, threadContext, node);
        var jsonOutput = SetupStrucuturedOutput(chatOptions, model, modelConfig, processContext, node);
        var modelCallExitState = new ModelCallExitState();
        var agentServiceProvider = SetupToolCalling(chatOptions, model, modelConfig, processContext, threadContext, node, modelCallExitState);

        // Generate the chat messages for input to the model
        List<ChatMessage> chat = [];
        AddChatInputPathMessages(chat, threadContext, node);
        await AddImageMessages(chat, model, modelConfig, processContext, threadContext, node);

        // Resolve the instructions and prompts as templates
        (var instructions, var prompt) = await ResolveInstructionsAndPrompt(chat, processContext, threadContext, node);
        (var chatClient, var modelName) = GetChatClient(model, modelConfig, authenticationModeConfig, connectionFields, await ResolveClientSettingsAsync(processContext.RepositoryService, node));

        // Use the Microsoft Agent Framework by creating a chat client based agent
        var agent = ApplyAgentTelemetry(
            new ChatClientAgent(CreateFunctionInvokingChatClient(chatClient, agentServiceProvider, progressSink, node.MaximumIterations), BuildAgentOptions(node, instructions), services: agentServiceProvider),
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

    protected virtual ChatOptions SetupGoogleBasicCapabilities(
        Model model,
        ModelConfig modelConfig,
        ProcessContext processContext,
        ThreadContext threadContext,
        ModelCallNodeEntity node,
        ChatOptions? chatOptions = null
    )
    {
        // Mostly we have set the ChatOptions but sometimes we have to drop down to the Google AI specific GenerateContentConfig
        List<Action<Google.GenAI.Types.GenerateContentConfig>> rawActions = [];
        chatOptions =
            chatOptions
            ?? new ChatOptions()
            {
                AdditionalProperties = [],
                RawRepresentationFactory = (_) =>
                {
                    var config = new Google.GenAI.Types.GenerateContentConfig();
                    foreach (var rawAction in rawActions)
                        rawAction(config);
                    return config;
                },
            };

        chatOptions = SetupBasicCapabilities(model, modelConfig, processContext, threadContext, node, chatOptions);

        if (GetCapabilityInt(model, modelConfig, node, "SupportsSampling", "top_k", out int topK))
            chatOptions.TopK = topK;

        // Gemini 2.5 models have a thinking enum and budget
        if (GetCapabilityString(model, modelConfig, node, "SupportsThinkingBudget", "thinking_enum", out string thinkingEnum))
        {
            int thinkingBudget = -1;
            switch (thinkingEnum)
            {
                case "No thinking":
                    thinkingBudget = 0;
                    break;
                case "Thinking budget":
                    GetCapabilityInt(model, modelConfig, node, "SupportsThinkingBudget", "thinking_budget", out thinkingBudget);
                    break;
                case "Dynamic thinking":
                default:
                    thinkingBudget = -1;
                    break;
            }

            rawActions.Add((config) => config.ThinkingConfig = new Google.GenAI.Types.ThinkingConfig() { ThinkingBudget = thinkingBudget, IncludeThoughts = true });
        }

        // Gemini 3 models have a thinking level
        if (GetCapabilityString(model, modelConfig, node, "SupportsThinkingLevel", "thinking_level", out string thinkingLevel))
            rawActions.Add((config) => config.ThinkingConfig = new Google.GenAI.Types.ThinkingConfig() { ThinkingLevel = FindThinkingLevel(thinkingLevel), IncludeThoughts = true });

        return chatOptions;
    }

    internal static Google.GenAI.Types.ThinkingLevel FindThinkingLevel(string thinkingLevel)
    {
        return thinkingLevel.ToLower() switch
        {
            "minimal" => Google.GenAI.Types.ThinkingLevel.Minimal,
            "low" => Google.GenAI.Types.ThinkingLevel.Low,
            "medium" => Google.GenAI.Types.ThinkingLevel.Medium,
            "high" => Google.GenAI.Types.ThinkingLevel.High,
            "xhigh" => Google.GenAI.Types.ThinkingLevel.Xhigh,
            _ => Google.GenAI.Types.ThinkingLevel.ThinkingLevelUnspecified,
        };
    }

    protected virtual (IChatClient, string) GetChatClient(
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
            var chatClient = notification.GoogleGenAIOverride(model, modelConfig, authenticationModeConfig, connectionFields, settings);
            if (chatClient is not null)
                return (chatClient, ResolveProviderModelName(model, modelConfig));
        }

        if (authenticationModeConfig.Id != "gen_ai")
            throw new SharpOMaticException($"Unrecognized authentication method of '{authenticationModeConfig.Id}'");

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

        var client = new Client(apiKey: apiKey, httpOptions: CreateHttpOptions(settings));
        return (client.AsIChatClient(modelName), modelName);
    }

    // No RetryOptions are set, so the SDK makes a single attempt and the engine owns retry and fallback.
    internal static Google.GenAI.Types.HttpOptions CreateHttpOptions(ModelClientSettings settings) => new() { Timeout = settings.TimeoutMilliseconds };

    private static string ResolveProviderModelName(Model model, ModelConfig modelConfig)
    {
        if (modelConfig.IsCustom && model.ParameterValues.TryGetValue("model_name", out var modelName) && !string.IsNullOrWhiteSpace(modelName))
            return modelName;

        return modelConfig.DisplayName;
    }
}
