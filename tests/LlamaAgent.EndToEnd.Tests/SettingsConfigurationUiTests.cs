using System.ComponentModel;
using System.Globalization;
using LlamaAgent.Application.Configuration;
using LlamaAgent.Core.Configuration;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class SettingsConfigurationUiTests
{
    [Fact]
    public void SettingsSections_AreExpandableAndExposeFriendlyMetadata()
    {
        var settingsProperties = TypeDescriptor.GetProperties(typeof(LlamaAgentSettings));
        var llmSection = settingsProperties[nameof(LlamaAgentSettings.Llm)];
        Assert.NotNull(llmSection);
        Assert.Equal("LLM - model and API", llmSection.DisplayName);
        Assert.False(string.IsNullOrWhiteSpace(llmSection.Description));

        var llmConverter = TypeDescriptor.GetConverter(typeof(LlmSettings));
        Assert.True(llmConverter.GetPropertiesSupported());

        var llmProperties = TypeDescriptor.GetProperties(typeof(LlmSettings));
        var baseUrl = llmProperties[nameof(LlmSettings.BaseUrl)];
        Assert.NotNull(baseUrl);
        Assert.Equal("API URL", baseUrl.DisplayName);
        Assert.Contains("8081", baseUrl.Description, StringComparison.Ordinal);

        var parallelCalls = TypeDescriptor
            .GetProperties(typeof(AgentRuntimeSettings))[nameof(AgentRuntimeSettings.ParallelLlmCalls)];
        Assert.NotNull(parallelCalls);
        Assert.True(parallelCalls.IsReadOnly);

        var minimumLevel = TypeDescriptor
            .GetProperties(typeof(LoggingSettings))[nameof(LoggingSettings.MinimumLevel)];
        Assert.NotNull(minimumLevel);
        var levelConverter = minimumLevel.Converter;
        Assert.True(levelConverter.GetStandardValuesSupported());
        Assert.Contains("Information", levelConverter.GetStandardValues()!.Cast<string>());
    }

    [Theory]
    [InlineData("72%", 0.72)]
    [InlineData("72", 0.72)]
    [InlineData("0,72", 0.72)]
    public void PercentageConverter_AcceptsUserFriendlyFormats(string text, double expected)
    {
        var converter = new PercentageDoubleConverter();
        var culture = CultureInfo.GetCultureInfo("pl-PL");

        var converted = Assert.IsType<double>(converter.ConvertFrom(null, culture, text));

        Assert.Equal(expected, converted, precision: 8);
        Assert.Equal("72%", converter.ConvertTo(null, culture, converted, typeof(string)));
    }

    [Fact]
    public void Save_RejectsInvalidValueWithFieldSpecificMessage()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.SettingsTests", Guid.NewGuid().ToString("N"));
        try
        {
            var settings = CreateValidSettings();
            settings.Llm.BaseUrl = "not-an-address";

            var exception = Assert.Throws<InvalidDataException>(() => SettingsLoader.Save(root, settings));

            Assert.Contains("API URL", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void Save_WritesValidatedEditableConfiguration()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.SettingsTests", Guid.NewGuid().ToString("N"));
        try
        {
            var settings = CreateValidSettings();
            settings.Context.SoftCompressionThreshold = 0.70;

            SettingsLoader.Save(root, settings);

            var path = Path.Combine(root, "config", "appsettings.json");
            Assert.True(File.Exists(path));
            Assert.Contains("qwen3-coder-30b", File.ReadAllText(path), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static LlamaAgentSettings CreateValidSettings()
        => new()
        {
            Llm = new LlmSettings
            {
                BaseUrl = "http://127.0.0.1:8081/v1",
                Model = "qwen3-coder-30b"
            },
            Mcp = new McpSettings
            {
                Servers =
                [
                    new McpServerSettings
                    {
                        Name = "local",
                        BaseUrl = "http://127.0.0.1:5056/mcp"
                    }
                ]
            }
        };
}
