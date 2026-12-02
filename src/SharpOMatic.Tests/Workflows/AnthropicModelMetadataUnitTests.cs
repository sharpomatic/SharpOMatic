namespace SharpOMatic.Tests.Workflows;

public sealed class AnthropicModelMetadataUnitTests
{
    [Theory]
    [InlineData("anthropic")]
    [InlineData("azure_anthropic_foundry")]
    public void Claude_fable_5_2_has_the_published_price_and_effort_levels(string connector)
    {
        var config = Assert.Single(LoadModelConfigs(connector), c => c.DisplayName == "claude-fable-5-2");

        Assert.Equal($"{connector}_claude-fable-5-2", config.ConfigId);
        Assert.Equal(8.0, Information(config, "InputPrice"));
        Assert.Equal(40.0, Information(config, "OutputPrice"));
        Assert.Equal(1000000, Information(config, "ContextWindow"));
        Assert.Equal(128000, config.ParameterFields.Single(f => f.Name == "max_output_tokens").Max);

        var effort = config.ParameterFields.Single(f => f.Name == "effort_level");
        Assert.Equal("High", effort.DefaultValue?.ToString());
        Assert.Equal(new[] { "Low", "Medium", "High", "XHigh", "Max" }, effort.EnumOptions);

        // Thinking is always on for Fable, so there is no thinking mode to choose
        Assert.DoesNotContain(config.ParameterFields, field => field.Name == "thinking_mode");
    }

    [Theory]
    [InlineData("anthropic")]
    [InlineData("azure_anthropic_foundry")]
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
