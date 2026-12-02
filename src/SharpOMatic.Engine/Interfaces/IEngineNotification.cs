#pragma warning disable OPENAI001
namespace SharpOMatic.Engine.Interfaces;

public interface IEngineNotification
{
    public Task RunCompleted(Guid runId, Guid workflowId, string? conversationId, RunStatus runStatus, string? outputContext, string? error) => Task.CompletedTask;

    public Task EvalRunCompleted(Guid evalRunId, EvalRunStatus runStatus, string? error) => Task.CompletedTask;

    public ValueTask<bool?> ModelFallbackOverride(ModelFallbackDecisionContext context, CancellationToken cancellationToken = default) => ValueTask.FromResult<bool?>(null);

    public ValueTask<ModelRetryDecision?> ModelRetryOverride(ModelRetryDecisionContext context, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<ModelRetryDecision?>(null);

    public ValueTask<IList<ChatMessage>?> EvalChatMessages(EvalChatMessageContext context, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IList<ChatMessage>?>(null);

    public void ConnectionOverride(Guid runId, Guid workflowId, string? conversationId, string connectorId, AuthenticationModeConfig authenticationModel, Dictionary<string, string?> parameters) { }

    // Each client override has a second overload that also receives the settings resolved for the call (the
    // timeout). The engine calls the overload with settings, which by default forwards to the original one, so
    // existing hosts keep working. A host that builds its own client should override the settings overload and
    // apply the timeout, and should disable the SDK's own retries because the engine owns retry and fallback.
    public (ResponsesClient client, string modelName)? OpenAIOverride(
        Model model,
        ModelConfig modelConfig,
        AuthenticationModeConfig authenticationModeConfig,
        Dictionary<string, string?> connectionFields
    ) => null;

    public (ResponsesClient client, string modelName)? OpenAIOverride(
        Model model,
        ModelConfig modelConfig,
        AuthenticationModeConfig authenticationModeConfig,
        Dictionary<string, string?> connectionFields,
        ModelClientSettings settings
    ) => OpenAIOverride(model, modelConfig, authenticationModeConfig, connectionFields);

    public (ResponsesClient client, string modelName)? AzureOpenAIOverride(
        Model model,
        ModelConfig modelConfig,
        AuthenticationModeConfig authenticationModeConfig,
        Dictionary<string, string?> connectionFields
    ) => null;

    public (ResponsesClient client, string modelName)? AzureOpenAIOverride(
        Model model,
        ModelConfig modelConfig,
        AuthenticationModeConfig authenticationModeConfig,
        Dictionary<string, string?> connectionFields,
        ModelClientSettings settings
    ) => AzureOpenAIOverride(model, modelConfig, authenticationModeConfig, connectionFields);

    public IChatClient? GoogleGenAIOverride(Model model, ModelConfig modelConfig, AuthenticationModeConfig authenticationModeConfig, Dictionary<string, string?> connectionFields) => null;

    public IChatClient? GoogleGenAIOverride(
        Model model,
        ModelConfig modelConfig,
        AuthenticationModeConfig authenticationModeConfig,
        Dictionary<string, string?> connectionFields,
        ModelClientSettings settings
    ) => GoogleGenAIOverride(model, modelConfig, authenticationModeConfig, connectionFields);

    public (AnthropicClient client, string modelName)? AnthropicOverride(
        Model model,
        ModelConfig modelConfig,
        AuthenticationModeConfig authenticationModeConfig,
        Dictionary<string, string?> connectionFields
    ) => null;

    public (AnthropicClient client, string modelName)? AnthropicOverride(
        Model model,
        ModelConfig modelConfig,
        AuthenticationModeConfig authenticationModeConfig,
        Dictionary<string, string?> connectionFields,
        ModelClientSettings settings
    ) => AnthropicOverride(model, modelConfig, authenticationModeConfig, connectionFields);

    public (AnthropicClient client, string modelName)? FoundryAnthropicOverride(
        Model model,
        ModelConfig modelConfig,
        AuthenticationModeConfig authenticationModeConfig,
        Dictionary<string, string?> connectionFields
    ) => null;

    public (AnthropicClient client, string modelName)? FoundryAnthropicOverride(
        Model model,
        ModelConfig modelConfig,
        AuthenticationModeConfig authenticationModeConfig,
        Dictionary<string, string?> connectionFields,
        ModelClientSettings settings
    ) => FoundryAnthropicOverride(model, modelConfig, authenticationModeConfig, connectionFields);
}
