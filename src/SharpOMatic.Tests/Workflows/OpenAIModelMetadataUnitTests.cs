namespace SharpOMatic.Tests.Workflows;

public sealed class OpenAIModelMetadataUnitTests
{
    [Theory]
    [InlineData("openai", "gpt-6.2-astra", 8.0, 40.0, "Medium", new[] { "Low", "Medium", "High", "XHigh", "Max" })]
    [InlineData("openai", "gpt-6.2-sol", 2.0, 10.0, "Medium", new[] { "Low", "Medium", "High", "XHigh", "Max" })]
    [InlineData("openai", "gpt-6.1-terra", 1.0, 5.0, "Medium", new[] { "None", "Low", "Medium", "High", "XHigh", "Max" })]
    [InlineData("azure_openai", "gpt-6.2-astra", 8.0, 40.0, "Medium", new[] { "Low", "Medium", "High", "XHigh", "Max" })]
    [InlineData("azure_openai", "gpt-6.2-sol", 2.0, 10.0, "Medium", new[] { "Low", "Medium", "High", "XHigh", "Max" })]
    [InlineData("azure_openai", "gpt-6.1-terra", 1.0, 5.0, "Medium", new[] { "None", "Low", "Medium", "High", "XHigh", "Max" })]
    public void New_models_have_the_published_prices_and_reasoning_efforts(string connector, string model, double inputPrice, double outputPrice, string defaultEffort, string[] effortOptions)
    {
        var config = Assert.Single(LoadModelConfigs(connector), c => c.DisplayName == model);

        Assert.Equal($"{connector}_{model}", config.ConfigId);
        Assert.Equal(inputPrice, Information(config, "InputPrice"));
        Assert.Equal(outputPrice, Information(config, "OutputPrice"));
        Assert.Equal(1050000, Information(config, "ContextWindow"));

        var effort = config.ParameterFields.Single(f => f.Name == "reasoning_effort");
        Assert.Equal(defaultEffort, effort.DefaultValue?.ToString());
        Assert.Equal(effortOptions, effort.EnumOptions);
        Assert.Equal(128000, config.ParameterFields.Single(f => f.Name == "max_output_tokens").Max);
    }

    [Fact]
    public void Azure_models_ask_for_a_deployment_name_and_openai_models_do_not()
    {
        foreach (var config in LoadModelConfigs("azure_openai").Where(c => !c.IsCustom))
            Assert.Contains(config.ParameterFields, field => field.Name == "deployment_name");

        foreach (var config in LoadModelConfigs("openai").Where(c => !c.IsCustom))
            Assert.DoesNotContain(config.ParameterFields, field => field.Name == "deployment_name");
    }

    [Theory]
    [InlineData("gpt-4.1")]
    [InlineData("gpt-5")]
    [InlineData("gpt-5-mini")]
    [InlineData("gpt-5-nano")]
    [InlineData("gpt-5-pro")]
    [InlineData("gpt-5-codex")]
    [InlineData("gpt-5.1")]
    [InlineData("gpt-5.1-codex")]
    [InlineData("gpt-5.1-codex-max")]
    [InlineData("gpt-5.2-chat-latest")]
    [InlineData("gpt-5.3-chat-latest")]
    [InlineData("gpt-5.3-codex")]
    [InlineData("gpt-5.4-nano")]
    public void Models_deprecated_by_openai_are_not_defined(string model)
    {
        Assert.DoesNotContain(LoadModelConfigs("openai"), config => config.DisplayName == model);
    }

    [Theory]
    [InlineData("gpt-4.1")]
    [InlineData("gpt-5.2-chat")]
    [InlineData("gpt-5.3-chat-latest")]
    public void Models_retired_or_deprecated_by_azure_are_not_defined(string model)
    {
        Assert.DoesNotContain(LoadModelConfigs("azure_openai"), config => config.DisplayName == model);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("azure_openai")]
    public void Config_ids_are_unique_and_follow_the_connector_and_display_name(string connector)
    {
        var configs = LoadModelConfigs(connector);

        Assert.Equal(configs.Count, configs.Select(config => config.ConfigId).Distinct().Count());
        foreach (var config in configs.Where(config => !config.IsCustom))
            Assert.Equal($"{connector}_{config.DisplayName}", config.ConfigId);
    }

    private static double Information(ModelConfig config, string name) =>
        Convert.ToDouble(config.Information!.Single(i => i.Name == name).Value?.ToString(), System.Globalization.CultureInfo.InvariantCulture);

    private static List<ModelConfig> LoadModelConfigs(string connectorConfigId)
    {
        var assembly = typeof(ModelConfig).Assembly;
        var configs = new List<ModelConfig>();
        foreach (var resourceName in assembly.GetManifestResourceNames().Where(name => name.Contains("Metadata.Resources.ModelConfig") && name.EndsWith(".json")))
        {
            using var stream = assembly.GetManifestResourceStream(resourceName)!;
            var config = JsonSerializer.Deserialize<ModelConfig>(stream)!;
            if (config.ConnectorConfigId == connectorConfigId)
                configs.Add(config);
        }

        return configs;
    }
}
