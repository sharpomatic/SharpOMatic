#pragma warning disable OPENAI001
namespace SharpOMatic.Engine.Services;

public class AzureOpenAIModelCaller(IEnumerable<IEngineNotification> engineNotifications) : OpenAIModelCaller
{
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

        if (!connectionFields.TryGetValue("endpoint", out var endpoint))
            throw new SharpOMaticException("Connector endpoint not specified.");

        if (!model.ParameterValues.TryGetValue("deployment_name", out var deploymentName) || string.IsNullOrWhiteSpace(deploymentName))
            throw new SharpOMaticException("Model does not specify a deployment name");

        var options = new AzureOpenAIClientOptions();
        ApplyClientSettings(options, settings);

        AzureOpenAIClient? azureClient = null;
        switch (authenticationModeConfig.Id)
        {
            case "api_key":
                if (!connectionFields.TryGetValue("api_key", out var apiKey))
                    throw new SharpOMaticException("Connector api key not specified.");

                azureClient = new(new Uri(endpoint ?? ""), new ApiKeyCredential(apiKey ?? ""), options);
                break;
            case "default_azure_credential":
                azureClient = new(new Uri(endpoint ?? ""), new DefaultAzureCredential(), options);
                break;
            default:
                throw new SharpOMaticException($"Unsupported authentication method of '{authenticationModeConfig.Id}'");
        }

        return (azureClient.GetResponsesClient(), deploymentName);
    }
}
