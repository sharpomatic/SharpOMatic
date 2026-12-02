namespace SharpOMatic.Tests.Workflows;

public sealed class GoogleModelMetadataUnitTests
{
    [Fact]
    public void Every_thinking_level_option_maps_to_a_google_sdk_level()
    {
        var thinkingModels = LoadGoogleModelConfigs()
            .Select(config => (config, field: config.ParameterFields.FirstOrDefault(f => f.Name == "thinking_level")))
            .Where(item => item.field is not null)
            .ToList();

        Assert.NotEmpty(thinkingModels);
        foreach (var (config, field) in thinkingModels)
        {
            Assert.NotNull(field!.EnumOptions);
            foreach (var option in field.EnumOptions)
                Assert.True(
                    GoogleGenAIModelCaller.FindThinkingLevel(option) != Google.GenAI.Types.ThinkingLevel.ThinkingLevelUnspecified,
                    $"{config.ConfigId} offers thinking level '{option}', which the Google caller cannot map."
                );

            Assert.Contains(field.DefaultValue?.ToString(), field.EnumOptions);
        }
    }

    [Fact]
    public void Xhigh_maps_to_the_google_xhigh_thinking_level()
    {
        Assert.Equal(Google.GenAI.Types.ThinkingLevel.Xhigh, GoogleGenAIModelCaller.FindThinkingLevel("XHigh"));
    }

    [Theory]
    [InlineData("google_gemini-4-carbon", 4.0, 20.0, "Medium", new[] { "Low", "Medium", "High" })]
    [InlineData("google_gemini-4-neon", 3.0, 15.0, "High", new[] { "Low", "Medium", "High", "XHigh" })]
    [InlineData("google_gemini-4-hydrogen", 1.5, 7.5, "High", new[] { "Low", "Medium", "High", "XHigh" })]
    public void Gemini_4_models_have_the_published_prices_and_thinking_levels(string configId, double inputPrice, double outputPrice, string defaultThinking, string[] thinkingOptions)
    {
        var config = Assert.Single(LoadGoogleModelConfigs(), c => c.ConfigId == configId);

        Assert.Equal(inputPrice, Convert.ToDouble(config.Information!.Single(i => i.Name == "InputPrice").Value?.ToString(), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(outputPrice, Convert.ToDouble(config.Information!.Single(i => i.Name == "OutputPrice").Value?.ToString(), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("1048576", config.Information!.Single(i => i.Name == "ContextWindow").Value?.ToString());

        var thinking = config.ParameterFields.Single(f => f.Name == "thinking_level");
        Assert.Equal(defaultThinking, thinking.DefaultValue?.ToString());
        Assert.Equal(thinkingOptions, thinking.EnumOptions);

        // Google ignores the sampling parameters on these models, so they are not offered
        Assert.DoesNotContain(config.Capabilities, capability => capability.Name == "SupportsSampling");
    }

    [Theory]
    [InlineData("google_gemini-2.5-flash")]
    [InlineData("google_gemini-2.5-pro")]
    [InlineData("google_gemini-3.5-flash")]
    [InlineData("google_gemini-3.7-flash")]
    public void Deprecated_models_are_not_defined(string configId)
    {
        Assert.DoesNotContain(LoadGoogleModelConfigs(), config => config.ConfigId == configId);
    }

    [Fact]
    public void Config_ids_are_unique_and_match_their_display_names()
    {
        var configs = LoadGoogleModelConfigs();

        Assert.Equal(configs.Count, configs.Select(config => config.ConfigId).Distinct().Count());
        foreach (var config in configs.Where(config => !config.IsCustom))
            Assert.Equal($"google_{config.DisplayName}", config.ConfigId);
    }

    private static List<ModelConfig> LoadGoogleModelConfigs()
    {
        var assembly = typeof(ModelConfig).Assembly;
        var configs = new List<ModelConfig>();
        foreach (var resourceName in assembly.GetManifestResourceNames().Where(name => name.Contains("Metadata.Resources.ModelConfig.google") && name.EndsWith(".json")))
        {
            using var stream = assembly.GetManifestResourceStream(resourceName)!;
            configs.Add(JsonSerializer.Deserialize<ModelConfig>(stream)!);
        }

        return configs;
    }
}
