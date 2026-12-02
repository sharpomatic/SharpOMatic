#pragma warning disable OPENAI001
namespace SharpOMatic.Engine.Services;

public class AzureOpenAIModelCaller(IEnumerable<IEngineNotification> engineNotifications) : OpenAIModelCaller
{
    // Azure's Responses API is reached through the OpenAI SDK at the resource's /openai/v1/ route, which accepts the
    // OpenAI request shape with an API key or an Entra token. Azure.AI.OpenAI is not used because its newest release is
    // built against an older OpenAI SDK than the one the Microsoft Agents packages bring in, and fails when both are loaded.
    internal const string EntraTokenScope = "https://cognitiveservices.azure.com/.default";

    private readonly IEnumerable<IEngineNotification> _engineNotifications = engineNotifications;

    public AzureOpenAIModelCaller()
        : this([])
    {
    }

    public override (ResponsesClient client, string modelName) GetOpenAIResponseClient(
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
            var responseClient = notification.AzureOpenAIOverride(model, modelConfig, authenticationModeConfig, connectionFields, settings);
            if (responseClient is not null)
                return responseClient.Value;
        }

        if (!connectionFields.TryGetValue("endpoint", out var endpoint) || string.IsNullOrWhiteSpace(endpoint))
            throw new SharpOMaticException("Connector endpoint not specified.");

        if (!model.ParameterValues.TryGetValue("deployment_name", out var deploymentName) || string.IsNullOrWhiteSpace(deploymentName))
            throw new SharpOMaticException("Model does not specify a deployment name");

        var options = new OpenAIClientOptions { Endpoint = CreateV1Endpoint(endpoint) };
        ApplyClientSettings(options, settings);

        OpenAIClient client;
        switch (authenticationModeConfig.Id)
        {
            case "api_key":
                if (!connectionFields.TryGetValue("api_key", out var apiKey))
                    throw new SharpOMaticException("Connector api key not specified.");

                client = new OpenAIClient(new ApiKeyCredential(apiKey ?? ""), options);
                break;
            case "default_azure_credential":
                client = new OpenAIClient(new BearerTokenPolicy(new DefaultAzureCredential(), EntraTokenScope), options);
                break;
            default:
                throw new SharpOMaticException($"Unsupported authentication method of '{authenticationModeConfig.Id}'");
        }

        return (client.GetResponsesClient(), deploymentName);
    }

    // The connector holds the resource endpoint, e.g. https://name.openai.azure.com/. A value that already ends in /openai/v1 is kept.
    internal static Uri CreateV1Endpoint(string endpoint)
    {
        var trimmed = endpoint.Trim().TrimEnd('/');
        if (!trimmed.EndsWith("/openai/v1", StringComparison.OrdinalIgnoreCase))
            trimmed += "/openai/v1";

        return new Uri(trimmed + "/");
    }
}
