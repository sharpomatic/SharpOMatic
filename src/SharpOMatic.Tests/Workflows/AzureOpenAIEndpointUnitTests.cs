namespace SharpOMatic.Tests.Workflows;

public sealed class AzureOpenAIEndpointUnitTests
{
    [Theory]
    [InlineData("https://name.openai.azure.com/", "https://name.openai.azure.com/openai/v1/")]
    [InlineData("https://name.openai.azure.com", "https://name.openai.azure.com/openai/v1/")]
    [InlineData("  https://name.cognitiveservices.azure.com/  ", "https://name.cognitiveservices.azure.com/openai/v1/")]
    [InlineData("https://name.openai.azure.com/openai/v1", "https://name.openai.azure.com/openai/v1/")]
    [InlineData("https://name.openai.azure.com/OpenAI/V1/", "https://name.openai.azure.com/OpenAI/V1/")]
    public void Resource_endpoint_is_pointed_at_the_openai_v1_route(string endpoint, string expected)
    {
        Assert.Equal(new Uri(expected), AzureOpenAIModelCaller.CreateV1Endpoint(endpoint));
    }

    [Fact]
    public void Missing_endpoint_is_reported_before_a_client_is_built()
    {
        var caller = new AzureOpenAIModelCaller();
        var model = new Model
        {
            ModelId = Guid.NewGuid(),
            Version = 1,
            ConfigId = "test-model",
            ConnectorId = Guid.NewGuid(),
            Name = "Test model",
            Description = "",
            CustomCapabilities = [],
            ParameterValues = new Dictionary<string, string?> { ["deployment_name"] = "gpt-test" },
        };
        var modelConfig = new ModelConfig
        {
            Version = 1,
            ConfigId = "test-model",
            DisplayName = "gpt-test",
            Description = "",
            ConnectorConfigId = "azure_openai",
            IsCustom = false,
            Capabilities = [],
            ParameterFields = [],
        };
        var authMode = new AuthenticationModeConfig
        {
            Id = "api_key",
            DisplayName = "API Key",
            Kind = AuthenticationModeKind.ApiKey,
            IsDefault = true,
            Fields = [],
        };

        var exception = Assert.Throws<SharpOMaticException>(() => caller.GetOpenAIResponseClient(model, modelConfig, authMode, new() { ["endpoint"] = "  ", ["api_key"] = "key" }));

        Assert.Equal("Connector endpoint not specified.", exception.Message);
    }
}
