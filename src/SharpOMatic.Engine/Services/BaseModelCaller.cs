#pragma warning disable OPENAI001
namespace SharpOMatic.Engine.Services;

public abstract class BaseModelCaller : IModelCaller
{
    private const string ModelCallExitToolResultSentinel = "__SharpOMaticModelCallExit__";

    public abstract Task<ModelCallResult> Call(
        Model model,
        ModelConfig modelConfig,
        Connector connector,
        ConnectorConfig connectorConfig,
        ProcessContext processContext,
        ThreadContext threadContext,
        ModelCallNodeEntity node,
        IModelCallProgressSink progressSink
    );

    public virtual ModelFallbackFailure? ModelFallbackFailureOverride(Exception exception) => null;

    public virtual ModelRetryDecision? ModelRetryOverride(ModelRetryDecisionContext context) => null;

    internal static async Task<ModelClientSettings> ResolveClientSettingsAsync(IRepositoryService repository, ModelCallNodeEntity node)
    {
        var timeoutSeconds = node.TimeoutSeconds ?? (await repository.GetSetting(ModelClientSettings.TimeoutSettingName))?.ValueInteger ?? ModelClientSettings.DefaultTimeoutSeconds;
        if (timeoutSeconds <= 0)
            throw new SharpOMaticException("Model call timeout must be greater than zero seconds.");

        return new ModelClientSettings(TimeSpan.FromSeconds(timeoutSeconds));
    }

    protected virtual async Task<ModelCallResult> CallAgent(AIAgent agent, List<ChatMessage> chat, ChatOptions? chatOptions, bool jsonOutput, ModelCallNodeEntity node)
    {
        AgentResponse response;
        try
        {
            response = await agent.RunAsync(chat, options: new ChatClientAgentRunOptions(chatOptions));
        }
        catch (Exception ex) when (TryGetModelCallExitException(ex, out var modelCallExitException))
        {
            return new ModelCallResult()
            {
                Chat = chat,
                Responses = [],
                ResultValue = string.Empty,
                ExitContext = modelCallExitException.Context,
                ExitContextPath = modelCallExitException.ContextPath,
            };
        }

        var exited = RemoveModelCallExitToolResults(response.Messages);
        var resultValue = ResponseToOutputValue(jsonOutput && !exited, response);
        return new ModelCallResult()
        {
            Chat = chat,
            Responses = response.Messages,
            ResultValue = resultValue,
            Usage = response.Usage,
        };
    }

    protected virtual async Task<ModelCallResult> CallStreamingAgent(
        AIAgent agent,
        List<ChatMessage> chat,
        ChatOptions? chatOptions,
        bool jsonOutput,
        ModelCallNodeEntity node,
        IModelCallProgressSink progressSink
    )
    {
        List<AgentResponseUpdate> updates = [];
        var resumeMessages = progressSink.ResumeMessages;
        string syntheticMessageId = $"assistant-{Guid.NewGuid():N}";
        string? currentAssistantMessageId = null;
        bool exited = false;
        ModelCallExitException? directExitException = null;

        try
        {
            await foreach (var update in agent.RunStreamingAsync(chat.Concat(resumeMessages), options: new ChatClientAgentRunOptions(chatOptions)))
            {
                updates.Add(update);
                var messageId = ResolveMessageId(update, syntheticMessageId);

                if ((update.Role is not null) && (update.Role != ChatRole.Assistant) && (currentAssistantMessageId is not null))
                {
                    await progressSink.OnTextEndAsync(currentAssistantMessageId);
                    currentAssistantMessageId = null;
                }

                if ((update.Role is null || update.Role == ChatRole.Assistant) && !string.Equals(currentAssistantMessageId, messageId, StringComparison.Ordinal))
                {
                    if (currentAssistantMessageId is not null)
                        await progressSink.OnTextEndAsync(currentAssistantMessageId);

                    currentAssistantMessageId = null;
                }

                bool handledTextContent = false;
                if ((update.Contents is not null) && (update.Contents.Count > 0))
                {
                    foreach (var content in update.Contents)
                    {
                        switch (content)
                        {
                            case TextContent textContent when (update.Role is null || update.Role == ChatRole.Assistant) && !string.IsNullOrEmpty(textContent.Text):
                                if (currentAssistantMessageId is null)
                                {
                                    await progressSink.OnTextStartAsync(messageId);
                                    currentAssistantMessageId = messageId;
                                }

                                await progressSink.OnTextDeltaAsync(messageId, textContent.Text);
                                handledTextContent = true;
                                break;

                            case TextReasoningContent reasoningContent when update.Role is null || update.Role == ChatRole.Assistant:
                                await progressSink.OnReasoningAsync(BuildReasoningId(messageId), reasoningContent.Text ?? string.Empty);
                                break;

                            case FunctionCallContent functionCallContent:
                                await progressSink.OnToolCallAsync(
                                    BuildToolCallId(messageId, functionCallContent),
                                    functionCallContent.Name,
                                    SerializeToolArguments(functionCallContent),
                                    messageId,
                                    SerializeToolCall(functionCallContent)
                                );
                                break;

                            case FunctionResultContent functionResultContent when IsModelCallExitToolResult(functionResultContent):
                                exited = true;
                                break;

                            case FunctionResultContent functionResultContent:
                                var toolResultMessageId = ResolveToolResultMessageId(update, functionResultContent, syntheticMessageId);
                                await progressSink.OnToolCallResultAsync(
                                    toolResultMessageId,
                                    ResolveToolResultCallId(functionResultContent, toolResultMessageId),
                                    SerializeToolResult(functionResultContent)
                                );
                                break;
                        }
                    }
                }

                if ((update.Role is null || update.Role == ChatRole.Assistant) && !handledTextContent && !string.IsNullOrEmpty(update.Text))
                {
                    if (currentAssistantMessageId is null)
                    {
                        await progressSink.OnTextStartAsync(messageId);
                        currentAssistantMessageId = messageId;
                    }

                    await progressSink.OnTextDeltaAsync(messageId, update.Text);
                }
            }
        }
        catch (Exception ex) when (TryGetModelCallExitException(ex, out var modelCallExitException))
        {
            exited = true;
            directExitException = modelCallExitException;
        }
        catch (Exception)
        {
            RecordResumeCheckpoint(progressSink, updates);
            throw;
        }
        finally
        {
            if (currentAssistantMessageId is not null)
                await progressSink.OnTextEndAsync(currentAssistantMessageId);

            await progressSink.CompleteAsync();
        }

        var response = updates.ToAgentResponse();
        exited |= RemoveModelCallExitToolResults(response.Messages);

        // A reply that is an error ends the stream normally, so it is found here rather than thrown by the stream.
        if (ContainsErrorContent(response))
            RecordResumeCheckpoint(progressSink, response);

        // The caller sees the whole conversation of this call, including what earlier attempts completed.
        for (var index = 0; index < resumeMessages.Count; index += 1)
            response.Messages.Insert(index, resumeMessages[index]);

        var resultValue = ResponseToOutputValue(jsonOutput && !exited, response);
        return new ModelCallResult()
        {
            Chat = chat,
            Responses = response.Messages,
            ResultValue = resultValue,
            Usage = response.Usage,
            ExitContext = directExitException?.Context,
            ExitContextPath = directExitException?.ContextPath ?? "exit",
        };
    }

    protected virtual IChatClient CreateFunctionInvokingChatClient(
        IChatClient chatClient,
        IServiceProvider? toolServiceProvider,
        IModelCallProgressSink? progressSink = null,
        int maximumIterations = ModelCallNodeEntity.DefaultMaximumIterations
    )
    {
        if (maximumIterations < 1)
            throw new SharpOMaticException("Model call maximum iterations must be at least 1.");

        var telemetryOptions = toolServiceProvider?.GetService<IOptions<SharpOMaticTelemetryOptions>>()?.Value ?? new SharpOMaticTelemetryOptions();
        if (telemetryOptions.Enabled)
        {
            chatClient = chatClient
                .AsBuilder()
                .UseOpenTelemetry(
                    sourceName: SharpOMaticDiagnostics.SourceName,
                    configure: otel =>
                    {
                        // Only force sensitive data on; otherwise leave the middleware default,
                        // which honors OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT.
                        if (telemetryOptions.EnableSensitiveData)
                            otel.EnableSensitiveData = true;
                    }
                )
                .Build();
        }

        return new FunctionInvokingChatClient(chatClient, loggerFactory: null, functionInvocationServices: toolServiceProvider)
        {
            MaximumIterationsPerRequest = maximumIterations,
            FunctionInvoker = async (context, cancellationToken) =>
            {
                try
                {
                    if (progressSink is not null)
                        await progressSink.OnToolInvocationStartedAsync(context.Function.Name);

                    return await context.Function.InvokeAsync(context.Arguments, cancellationToken);
                }
                catch (Exception ex) when (TryGetModelCallExitException(ex, out var modelCallExitException))
                {
                    toolServiceProvider?.GetService<ModelCallExitState>()?.Capture(modelCallExitException);
                    context.Terminate = true;
                    return ModelCallExitToolResultSentinel;
                }
            },
        };
    }

    protected static bool TryGetModelCallExitException(Exception exception, [NotNullWhen(true)] out ModelCallExitException? modelCallExitException)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is ModelCallExitException currentModelCallExitException)
            {
                modelCallExitException = currentModelCallExitException;
                return true;
            }

            if (current is AggregateException aggregateException)
            {
                foreach (var innerException in aggregateException.Flatten().InnerExceptions)
                {
                    if (TryGetModelCallExitException(innerException, out modelCallExitException))
                        return true;
                }
            }
        }

        modelCallExitException = null;
        return false;
    }

    private static bool RemoveModelCallExitToolResults(IList<ChatMessage> messages)
    {
        var removed = false;
        for (var messageIndex = messages.Count - 1; messageIndex >= 0; messageIndex -= 1)
        {
            var message = messages[messageIndex];
            for (var contentIndex = message.Contents.Count - 1; contentIndex >= 0; contentIndex -= 1)
            {
                if (message.Contents[contentIndex] is not FunctionResultContent functionResultContent || !IsModelCallExitToolResult(functionResultContent))
                    continue;

                message.Contents.RemoveAt(contentIndex);
                removed = true;
            }

            if (message.Contents.Count == 0)
                messages.RemoveAt(messageIndex);
        }

        return removed;
    }

    private static bool IsModelCallExitToolResult(FunctionResultContent functionResultContent)
    {
        return functionResultContent.Result switch
        {
            string result => string.Equals(result, ModelCallExitToolResultSentinel, StringComparison.Ordinal),
            JsonElement { ValueKind: JsonValueKind.String } element => string.Equals(element.GetString(), ModelCallExitToolResultSentinel, StringComparison.Ordinal),
            _ => false,
        };
    }

    /// <summary>
    /// Builds the agent options every provider creates its agent from, so the agent identity a model call
    /// reports is derived the same way regardless of provider. The node id becomes the agent id because node
    /// titles are user-authored and not unique: without it, two model call nodes sharing a title are
    /// indistinguishable in telemetry, since the Agent Framework middleware records the agent name as
    /// <c>gen_ai.agent.name</c> and names the activity after it.
    /// </summary>
    protected static ChatClientAgentOptions BuildAgentOptions(ModelCallNodeEntity node, string? instructions, string? modelId = null)
    {
        return new ChatClientAgentOptions
        {
            Id = node.Id.ToString(),
            Name = node.Title,
            ChatOptions = new ChatOptions { Instructions = instructions, ModelId = modelId },
        };
    }

    /// <summary>
    /// Wraps the agent with the Agent Framework OpenTelemetry middleware so each model call emits an
    /// <c>invoke_agent</c> activity around the <c>chat</c> activities of its individual provider round trips.
    /// A model call with tools runs a model-directed loop whose turn count is not known up front, so the
    /// agent activity is what carries the whole-call duration and token totals. It is applied to every model
    /// call, tools or not, to keep the activity shape uniform across nodes and configuration changes.
    /// <para>
    /// The middleware records the agent name as <c>gen_ai.agent.name</c> and the agent id as
    /// <c>gen_ai.agent.id</c>, and appends the id to the activity display name. Node titles are user-authored
    /// and not unique, so <see cref="BuildAgentOptions"/> supplies the node id as the agent id to keep two
    /// model call nodes sharing a title distinguishable in a backend.
    /// </para>
    /// </summary>
    protected AIAgent ApplyAgentTelemetry(AIAgent agent, IServiceProvider? serviceProvider)
    {
        var telemetryOptions = serviceProvider?.GetService<IOptions<SharpOMaticTelemetryOptions>>()?.Value ?? new SharpOMaticTelemetryOptions();
        if (!telemetryOptions.Enabled)
            return agent;

        SharpOMaticDiagnostics.EnsureListenerInstalled();

        return agent
            .AsBuilder()
            .UseOpenTelemetry(
                sourceName: SharpOMaticDiagnostics.SourceName,
                configure: otel =>
                {
                    // Only force sensitive data on; otherwise leave the middleware default,
                    // which honors OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT.
                    if (telemetryOptions.EnableSensitiveData)
                        otel.EnableSensitiveData = true;
                }
            )
            .Build();
    }

    protected virtual async Task<ModelCallResult> CallConfiguredAgent(
        AIAgent agent,
        List<ChatMessage> chat,
        ChatOptions? chatOptions,
        bool jsonOutput,
        ModelCallNodeEntity node,
        IModelCallProgressSink progressSink,
        ModelCallExitState? modelCallExitState = null
    )
    {
        // Use the (non-streaming) batch path when the author explicitly requested batch output, OR when the
        // response cannot produce any incremental AG-UI events anyway. In the latter case streaming from the
        // provider would only add per-chunk parsing/allocation cost for updates that are all suppressed, so we
        // fetch the whole response in one RunAsync call instead. The progress sink derives the same predicate,
        // so event materialisation (informations + any Always-tool events) is unchanged.
        var useBatch = node.BatchOutput || node.IsAgUiResponseStreamSuppressed();
        var result = useBatch
            ? await CallAgent(agent, chat, chatOptions, jsonOutput, node)
            : await CallStreamingAgent(agent, chat, chatOptions, jsonOutput, node, progressSink);

        return ApplyCapturedModelCallExit(result, modelCallExitState);
    }

    private static ModelCallResult ApplyCapturedModelCallExit(ModelCallResult result, ModelCallExitState? modelCallExitState)
    {
        if (result.ExitContext is not null || modelCallExitState?.Context is null)
            return result;

        return new ModelCallResult()
        {
            Chat = result.Chat,
            Responses = result.Responses,
            ResultValue = result.ResultValue,
            Usage = result.Usage,
            ProviderModelName = result.ProviderModelName,
            ExitContext = modelCallExitState.Context,
            ExitContextPath = modelCallExitState.ContextPath,
        };
    }

    protected virtual string ResolveMessageId(AgentResponseUpdate update, string syntheticMessageId)
    {
        if (!string.IsNullOrWhiteSpace(update.MessageId))
            return update.MessageId.Trim();

        if (!string.IsNullOrWhiteSpace(update.ResponseId))
            return update.ResponseId.Trim();

        return syntheticMessageId;
    }

    protected virtual string BuildReasoningId(string messageId)
    {
        return messageId;
    }

    protected virtual string BuildToolCallId(string messageId, FunctionCallContent functionCallContent)
    {
        if (!string.IsNullOrWhiteSpace(functionCallContent.CallId))
            return functionCallContent.CallId.Trim();

        return $"tool:{messageId}:{functionCallContent.Name}";
    }

    protected virtual string ResolveToolResultCallId(FunctionResultContent functionResultContent, string fallbackMessageId)
    {
        if (!string.IsNullOrWhiteSpace(functionResultContent.CallId))
            return functionResultContent.CallId.Trim();

        return $"tool-result:{fallbackMessageId}";
    }

    protected virtual string ResolveToolResultMessageId(AgentResponseUpdate update, FunctionResultContent functionResultContent, string syntheticMessageId)
    {
        if (!string.IsNullOrWhiteSpace(update.MessageId))
            return update.MessageId.Trim();

        if (!string.IsNullOrWhiteSpace(update.ResponseId))
            return update.ResponseId.Trim();

        return $"tool-result:{syntheticMessageId}";
    }

    protected virtual string? SerializeToolArguments(FunctionCallContent functionCallContent)
    {
        if (functionCallContent.Arguments is null)
            return null;

        try
        {
            return JsonSerializer.Serialize(functionCallContent.Arguments);
        }
        catch
        {
            return functionCallContent.Arguments.ToString();
        }
    }

    protected virtual string? SerializeToolCall(FunctionCallContent functionCallContent)
    {
        try
        {
            return JsonSerializer.Serialize(
                new
                {
                    functionCallContent.CallId,
                    functionCallContent.Name,
                    functionCallContent.Arguments,
                }
            );
        }
        catch
        {
            return null;
        }
    }

    protected virtual string SerializeToolResult(FunctionResultContent functionResultContent)
    {
        return ToolResultStreamHelper.Serialize(functionResultContent);
    }

    protected virtual ChatOptions SetupBasicCapabilities(
        Model model,
        ModelConfig modelConfig,
        ProcessContext processContext,
        ThreadContext threadContext,
        ModelCallNodeEntity node,
        ChatOptions? chatOptions = null
    )
    {
        chatOptions = chatOptions ?? new ChatOptions() { AdditionalProperties = [] };

        if (GetCapabilityInt(model, modelConfig, node, "SupportsMaxOutputTokens", "max_output_tokens", out int maxOutputTokens))
            chatOptions.MaxOutputTokens = maxOutputTokens;

        if (GetCapabilityFloat(model, modelConfig, node, "SupportsSampling", "temperature", out float temperature))
            chatOptions.Temperature = temperature;

        if (GetCapabilityFloat(model, modelConfig, node, "SupportsSampling", "top_p", out float topP))
            chatOptions.TopP = topP;

        return chatOptions;
    }

    protected virtual bool SetupStrucuturedOutput(ChatOptions chatOptions, Model model, ModelConfig modelConfig, ProcessContext processContext, ModelCallNodeEntity node)
    {
        bool jsonOutput = false;
        if (GetCapabilityString(model, modelConfig, node, "SupportsStructuredOutput", "structured_output", out string structuredOutput))
        {
            switch (structuredOutput)
            {
                case "Text":
                    // No structured output, just plain text output
                    chatOptions.ResponseFormat = ChatResponseFormat.Text;
                    break;

                case "Json":
                    // Json formatted output, but no schema defined
                    chatOptions.ResponseFormat = ChatResponseFormat.Json;
                    jsonOutput = true;
                    break;

                case "Schema":
                    // Json formatted output with manually defined schema provided by the user
                    if ((node.ParameterValues ?? []).TryGetValue("structured_output_schema", out var outputSchema) && !string.IsNullOrWhiteSpace(outputSchema))
                    {
                        (node.ParameterValues ?? []).TryGetValue("structured_output_schema_name", out var schemaName);
                        (node.ParameterValues ?? []).TryGetValue("structured_output_schema_description", out var schemaDescription);

                        if (string.IsNullOrWhiteSpace(schemaName))
                            schemaName = null;
                        else
                            schemaName = schemaName.Trim();

                        if (string.IsNullOrWhiteSpace(schemaDescription))
                            schemaDescription = null;
                        else
                            schemaDescription = schemaDescription.Trim();

                        var element = JsonSerializer.Deserialize<JsonElement>(outputSchema);
                        chatOptions.ResponseFormat = ChatResponseFormat.ForJsonSchema(element, schemaName: schemaName, schemaDescription: schemaDescription);
                        jsonOutput = true;
                    }
                    break;
                case "Configured Type":
                    // Json formatted output with C# type as the definition to match
                    if ((node.ParameterValues ?? []).TryGetValue("structured_output_configured_type", out var configuredType) && !string.IsNullOrWhiteSpace(configuredType))
                    {
                        (node.ParameterValues ?? []).TryGetValue("structured_output_schema_name", out var schemaName);
                        (node.ParameterValues ?? []).TryGetValue("structured_output_schema_description", out var schemaDescription);

                        var configuredSchema = processContext.SchemaTypeRegistry.GetSchema(configuredType);
                        if (string.IsNullOrWhiteSpace(configuredSchema))
                            throw new SharpOMaticException($"Configured type '{configuredType}' not found, check it is specified in the AddSchemaTypes setup.");

                        var element = JsonSerializer.Deserialize<JsonElement>(configuredSchema);
                        chatOptions.ResponseFormat = ChatResponseFormat.ForJsonSchema(element, schemaName: schemaName, schemaDescription: schemaDescription);
                        jsonOutput = true;
                    }
                    break;

                default:
                    throw new SharpOMaticException($"Unrecognized structured output setting of '{structuredOutput}'");
            }
        }

        return jsonOutput;
    }

    protected virtual IServiceProvider SetupToolCalling(
        ChatOptions chatOptions,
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
            if (GetCapabilityCallString(model, modelConfig, node, "SupportsToolCalling", "selected_tools", out string selectedTools))
            {
                object[] localServices = modelCallExitState is null
                    ? [threadContext.NodeContext, new StreamEventHelper(processContext, threadContext.NodeContext)]
                    : [threadContext.NodeContext, new StreamEventHelper(processContext, threadContext.NodeContext), modelCallExitState];
                agentServiceProvider = new OverlayServiceProvider(agentServiceProvider, localServices);

                List<AITool> tools = [];
                var selectionsByToolName = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var selectedTool in ToolSelectionHelper.ParseSelectedTools(selectedTools))
                {
                    if (!IsToolProvided(threadContext, node, selectedTool))
                        continue;

                    var resolution = processContext.ToolMethodRegistry.ResolveTool(selectedTool);
                    if (resolution is null)
                        continue;

                    // Providers restrict function names to letters, digits, underscores and hyphens, so the model is
                    // always given the bare tool name even when the selection is class qualified.
                    var toolName = resolution.Descriptor.ToolName;
                    if (selectionsByToolName.TryGetValue(toolName, out var existingSelection))
                        throw new SharpOMaticException(
                            $"Selected tools '{existingSelection}' and '{selectedTool}' both present the tool name '{toolName}' to the model. Select only one of them on this model call node."
                        );

                    selectionsByToolName[toolName] = selectedTool;
                    tools.Add(AIFunctionFactory.Create(resolution.Method, toolName));
                }

                if (tools.Count > 0)
                    chatOptions.Tools = tools;
            }

            if (GetCapabilityCallString(model, modelConfig, node, "SupportsToolCalling", "tool_choice", out string toolChoice))
            {
                switch (toolChoice)
                {
                    case "None":
                        chatOptions.ToolMode = ChatToolMode.None;
                        break;

                    case "Auto":
                        chatOptions.ToolMode = ChatToolMode.Auto;
                        break;

                    default:
                        throw new SharpOMaticException($"Unrecognized tool choice setting of '{toolChoice}'");
                }
            }
        }

        return agentServiceProvider;
    }

    private static bool IsToolProvided(ThreadContext threadContext, ModelCallNodeEntity node, string toolName)
    {
        if (!ToolSelectionHelper.TryGetToolSetting(node.ToolContextPaths, toolName, out var contextPath) || string.IsNullOrWhiteSpace(contextPath))
            return true;

        var path = contextPath.Trim();
        if (!threadContext.NodeContext.TryGet<object?>(path, out var value))
            throw new SharpOMaticException($"Tool '{toolName}' context path '{path}' could not be resolved.");

        if (value is not bool provided)
            throw new SharpOMaticException(
                $"Tool '{toolName}' context path '{path}' resolved to a value of type '{value?.GetType().FullName ?? "null"}' instead of a boolean."
            );

        return provided;
    }

    protected virtual void AddChatInputPathMessages(List<ChatMessage> chat, ThreadContext threadContext, ModelCallNodeEntity node)
    {
        if (!string.IsNullOrWhiteSpace(node.ChatInputPath))
            ChatHistoryReplayHelper.AddPreparedInputMessages(chat, threadContext.NodeContext, node.ChatInputPath);
    }

    protected virtual async Task AddImageMessages(List<ChatMessage> chat, Model model, ModelConfig modelConfig, ProcessContext processContext, ThreadContext threadContext, ModelCallNodeEntity node)
    {
        if (HasCapability(model, modelConfig, "SupportsImageIn"))
        {
            if (!string.IsNullOrWhiteSpace(node.ImageInputPath))
            {
                if (!threadContext.NodeContext.TryGet<object?>(node.ImageInputPath, out var imageValue))
                    throw new SharpOMaticException($"Image input path '{node.ImageInputPath}' could not be resolved.");

                if (imageValue is null)
                    return;

                if (imageValue is AssetRef assetRef)
                    await AddAssetImageMessage(chat, processContext, assetRef);
                else if (imageValue is ContextList assetList)
                {
                    for (var i = 0; i < assetList.Count; i += 1)
                    {
                        var item = assetList[i];
                        if (item is AssetRef listAssetRef)
                            await AddAssetImageMessage(chat, processContext, listAssetRef);
                        else if (item is string listUrl)
                            chat.Add(CreateUriMessage(node.ImageInputPath, listUrl));
                        else
                            throw new SharpOMaticException($"Image input path '{node.ImageInputPath}' contains an entry at index {i} that is not an asset or file URL.");
                    }
                }
                else if (imageValue is string url)
                    chat.Add(CreateUriMessage(node.ImageInputPath, url));
                else
                    throw new SharpOMaticException($"Image input path '{node.ImageInputPath}' must be an asset, asset list, or file URL.");
            }
        }
    }

    private static async Task AddAssetImageMessage(List<ChatMessage> chat, ProcessContext processContext, AssetRef entry)
    {
        var asset = await processContext.RepositoryService.GetAsset(entry.AssetId);
        if (!asset.MediaType.StartsWith("image/"))
            throw new SharpOMaticException($"Asset '{entry.Name}' is not an image.");

        await using var stream = await processContext.AssetStore.OpenReadAsync(asset.StorageKey);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);

        var content = new DataContent(buffer.ToArray(), asset.MediaType);
        chat.Add(new ChatMessage(ChatRole.User, [content]));
    }

    private static ChatMessage CreateUriMessage(string imageInputPath, string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new SharpOMaticException($"Image input path '{imageInputPath}' must be an asset, asset list, or file URL.");

        var mediaType = GetMediaType(uri);
        if (string.IsNullOrWhiteSpace(mediaType))
            throw new SharpOMaticException($"Image input URL '{uri}' must resolve to a supported media type.");

        return new ChatMessage(ChatRole.User, [new UriContent(uri.ToString(), mediaType)]);
    }

    private static string? GetMediaType(Uri uri)
    {
        return Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
        {
            ".avif" => "image/avif",
            ".bmp" => "image/bmp",
            ".gif" => "image/gif",
            ".heic" => "image/heic",
            ".heif" => "image/heif",
            ".jpeg" => "image/jpeg",
            ".jpg" => "image/jpeg",
            ".png" => "image/png",
            ".svg" => "image/svg+xml",
            ".tif" => "image/tiff",
            ".tiff" => "image/tiff",
            ".webp" => "image/webp",
            ".csv" => "text/csv",
            ".doc" => "application/msword",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".htm" => "text/html",
            ".html" => "text/html",
            ".json" => "application/json",
            ".jsonl" => "application/x-ndjson",
            ".md" => "text/markdown",
            ".ndjson" => "application/x-ndjson",
            ".pdf" => "application/pdf",
            ".ppt" => "application/vnd.ms-powerpoint",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".tsv" => "text/tab-separated-values",
            ".txt" => "text/plain",
            ".xls" => "application/vnd.ms-excel",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".xml" => "application/xml",
            ".yaml" => "application/yaml",
            ".yml" => "application/yaml",
            _ => null,
        };
    }

    protected virtual async Task<(string? instructions, string? prompt)> ResolveInstructionsAndPrompt(
        List<ChatMessage> chat,
        ProcessContext processContext,
        ThreadContext threadContext,
        ModelCallNodeEntity node
    )
    {
        string? instructions = null;
        if (!string.IsNullOrWhiteSpace(node.Instructions))
        {
            instructions = await ContextHelpers.SubstituteValuesAsync(
                node.Instructions,
                threadContext.NodeContext,
                processContext.RepositoryService,
                processContext.AssetStore,
                processContext.Run.RunId,
                processContext.Run.ConversationId
            );
        }

        if (!string.IsNullOrWhiteSpace(node.Prompt))
        {
            var prompt = await ContextHelpers.SubstituteValuesAsync(
                node.Prompt,
                threadContext.NodeContext,
                processContext.RepositoryService,
                processContext.AssetStore,
                processContext.Run.RunId,
                processContext.Run.ConversationId
            );

            chat.Add(new ChatMessage(ChatRole.User, [new TextContent(prompt)]));
            return (instructions, prompt);
        }

        return (instructions, null);
    }

    protected virtual Task EmitPromptStreamEvents(ProcessContext processContext, string? prompt, bool disableStreamUser)
    {
        if (disableStreamUser || string.IsNullOrWhiteSpace(prompt))
            return Task.CompletedTask;

        var messageId = $"user-{Guid.NewGuid():N}";
        return processContext.AppendStreamEvents([
            new StreamEventWrite()
            {
                EventKind = StreamEventKind.TextStart,
                MessageId = messageId,
                MessageRole = StreamMessageRole.User,
                Silent = true,
            },
            new StreamEventWrite()
            {
                EventKind = StreamEventKind.TextContent,
                MessageId = messageId,
                TextDelta = prompt,
                Silent = true,
            },
            new StreamEventWrite()
            {
                EventKind = StreamEventKind.TextEnd,
                MessageId = messageId,
                Silent = true,
            },
        ]);
    }

    protected static object? FastDeserializeString(string json)
    {
        var deserializer = new FastJsonDeserializer(json);
        return deserializer.Deserialize();
    }

    protected static bool HasCapability(Model model, ModelConfig modelConfig, string capability)
    {
        if ((model is null) || (modelConfig is null))
            return false;

        // If the config has the capability defined  (if custom then also selected in the model itself)
        return (modelConfig.Capabilities.Any(c => c.Name == capability) && (!modelConfig.IsCustom || (modelConfig.IsCustom && model.CustomCapabilities.Any(c => c == capability))));
    }

    protected static bool GetCapabilityString(Model model, ModelConfig modelConfig, ModelCallNodeEntity node, string capability, string field, out string paramValue)
    {
        if ((model is not null) && (modelConfig is not null) && HasCapability(model, modelConfig, capability))
        {
            var fieldDescription = modelConfig.ParameterFields.FirstOrDefault(c => c.Name == field);
            if (fieldDescription is not null)
            {
                string? paramString;
                if (
                    (fieldDescription.CallDefined && (node.ParameterValues ?? []).TryGetValue(field, out paramString) && !string.IsNullOrWhiteSpace(paramString))
                    || (!fieldDescription.CallDefined && model.ParameterValues.TryGetValue(field, out paramString) && !string.IsNullOrWhiteSpace(paramString))
                )
                {
                    paramValue = paramString;
                    return true;
                }
            }
        }

        paramValue = "";
        return false;
    }

    protected static bool GetCapabilityCallString(Model model, ModelConfig modelConfig, ModelCallNodeEntity node, string capability, string field, out string paramValue)
    {
        if (
            (model is not null)
            && (modelConfig is not null)
            && HasCapability(model, modelConfig, capability)
            && (node.ParameterValues ?? []).TryGetValue(field, out var paramString)
            && !string.IsNullOrWhiteSpace(paramString)
        )
        {
            paramValue = paramString;
            return true;
        }

        paramValue = "";
        return false;
    }

    protected static bool GetCapabilityInt(Model model, ModelConfig modelConfig, ModelCallNodeEntity node, string capability, string field, out int paramValue)
    {
        if ((model is not null) && (modelConfig is not null) && HasCapability(model, modelConfig, capability))
        {
            var fieldDescription = modelConfig.ParameterFields.FirstOrDefault(c => c.Name == field);
            if (fieldDescription is not null)
            {
                string? paramString;
                int paramInteger;
                if (
                    (fieldDescription.CallDefined && (node.ParameterValues ?? []).TryGetValue(field, out paramString) && int.TryParse(paramString, out paramInteger))
                    || (!fieldDescription.CallDefined && model.ParameterValues.TryGetValue(field, out paramString) && int.TryParse(paramString, out paramInteger))
                )
                {
                    paramValue = paramInteger;
                    return true;
                }
            }
        }

        paramValue = 0;
        return false;
    }

    protected static bool GetCapabilityFloat(Model model, ModelConfig modelConfig, ModelCallNodeEntity node, string capability, string field, out float paramValue)
    {
        if ((model is not null) && (modelConfig is not null) && HasCapability(model, modelConfig, capability))
        {
            var fieldDescription = modelConfig.ParameterFields.FirstOrDefault(c => c.Name == field);
            if (fieldDescription is not null)
            {
                string? paramString;
                float paramFloat;
                if (
                    (fieldDescription.CallDefined && (node.ParameterValues ?? []).TryGetValue(field, out paramString) && float.TryParse(paramString, out paramFloat))
                    || (!fieldDescription.CallDefined && model.ParameterValues.TryGetValue(field, out paramString) && float.TryParse(paramString, out paramFloat))
                )
                {
                    paramValue = paramFloat;
                    return true;
                }
            }
        }

        paramValue = 0;
        return false;
    }

    protected static bool GetCapabilityBool(Model model, ModelConfig modelConfig, ModelCallNodeEntity node, string capability, string field, out bool paramValue)
    {
        if ((model is not null) && (modelConfig is not null) && HasCapability(model, modelConfig, capability))
        {
            var fieldDescription = modelConfig.ParameterFields.FirstOrDefault(c => c.Name == field);
            if (fieldDescription is not null)
            {
                string? paramString;
                bool paramBool;
                if (
                    (fieldDescription.CallDefined && (node.ParameterValues ?? []).TryGetValue(field, out paramString) && bool.TryParse(paramString, out paramBool))
                    || (!fieldDescription.CallDefined && model.ParameterValues.TryGetValue(field, out paramString) && bool.TryParse(paramString, out paramBool))
                )
                {
                    paramValue = paramBool;
                    return true;
                }
            }
        }

        paramValue = false;
        return false;
    }

    protected virtual object? ResponseToOutputValue(bool jsonOutput, AgentResponse response)
    {
        ThrowIfErrorResponse(response);

        StringBuilder sb = new();
        foreach (var message in response.Messages)
            if (!string.IsNullOrEmpty(message.Text))
                sb.Append(message.Text);

        if (jsonOutput)
        {
            try
            {
                return FastDeserializeString(sb.ToString());
            }
            catch (Exception ex)
            {
                throw new SharpOMaticException($"Model response could not be parsed as json. {ex.Message}", ex);
            }
        }

        return sb.ToString();
    }

    private static bool ContainsErrorContent(AgentResponse response)
    {
        return response.Messages.Any(message => message.Contents.Any(content => content is ErrorContent));
    }

    private static void RecordResumeCheckpoint(IModelCallProgressSink progressSink, List<AgentResponseUpdate> updates)
    {
        try
        {
            RecordResumeCheckpoint(progressSink, updates.ToAgentResponse());
        }
        catch
        {
        }
    }

    // A checkpoint that cannot be built only costs the ability to continue, so it must never hide the failure.
    private static void RecordResumeCheckpoint(IModelCallProgressSink progressSink, AgentResponse response)
    {
        try
        {
            progressSink.RecordResumeCheckpoint(ModelCallResumeHelper.BuildResumeMessages(response.Messages), response.Usage);
        }
        catch
        {
        }
    }

    private static void ThrowIfErrorResponse(AgentResponse response)
    {
        foreach (var message in response.Messages)
            foreach (var content in message.Contents)
                if (content is ErrorContent errorContent)
                    throw new ModelResponseErrorException(errorContent.ErrorCode, errorContent.Message, errorContent.Details);
    }
}
