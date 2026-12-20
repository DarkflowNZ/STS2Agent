using System.Globalization;
using STS2AIAgent.Config;
using STS2AIAgent.Ui;

namespace STS2AIAgent.Tests;

internal static class SettingsExperienceRegressionTests
{
    public static void EndpointRemovalBlocksDisabledEndpointReferences()
    {
        var settings = AgentSettings.CreateDefault();
        settings.Endpoints[0].Enabled = false;

        var impact = SettingsBinding.EndpointRemoval(settings, settings.Endpoints[0].Id);

        Assert.True(impact.Blocked);
        Assert.Contains("模型绑定此端点", impact.Message);
    }

    public static void EndpointRemovalIncludesFallbackPlayReference()
    {
        var settings = AgentSettings.CreateDefault();
        settings.PlayModelId = null;

        var impact = SettingsBinding.EndpointRemoval(settings, settings.Endpoints[0].Id);

        Assert.True(impact.Blocked);
        Assert.Contains("对话模型", impact.Message);
        Assert.Contains("游玩模型", impact.Message);
    }

    public static void ModelRemovalReportsEveryRoleReference()
    {
        var settings = AgentSettings.CreateDefault();
        var model = settings.Models[0];
        settings.VisionModelId = model.Id;
        settings.PlayModelId = model.Id;

        var impact = SettingsBinding.ModelRemoval(settings, model.Id);

        Assert.True(impact.Blocked);
        Assert.Contains("对话模型", impact.Message);
        Assert.Contains("游玩模型", impact.Message);
        Assert.Contains("视觉模型", impact.Message);
    }

    public static void ModelRemovalAllowsUnreferencedModel()
    {
        var settings = AgentSettings.CreateDefault();
        var unreferenced = new LlmModelConfig
        {
            EndpointId = settings.Endpoints[0].Id,
            Model = "unreferenced-model"
        };
        settings.Models.Add(unreferenced);

        var impact = SettingsBinding.ModelRemoval(settings, unreferenced.Id);

        Assert.False(impact.Blocked);
    }

    public static void OptionalPositiveIntHandlesBlankZeroValidMalformedNegativeAndMax()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");

            Assert.True(SettingsInput.TryParseOptionalPositiveInt(null, 3600, out var vNull));
            Assert.Equal((int?)null, vNull);

            Assert.True(SettingsInput.TryParseOptionalPositiveInt("", 3600, out var vBlank));
            Assert.Equal((int?)null, vBlank);

            Assert.True(SettingsInput.TryParseOptionalPositiveInt("   ", 3600, out var vSpaces));
            Assert.Equal((int?)null, vSpaces);

            Assert.True(SettingsInput.TryParseOptionalPositiveInt("0", 3600, out var vZero));
            Assert.Equal((int?)null, vZero);

            Assert.True(SettingsInput.TryParseOptionalPositiveInt(" 90 ", 3600, out var vValid));
            Assert.Equal((int?)90, vValid);

            Assert.True(SettingsInput.TryParseOptionalPositiveInt("5000", 3600, out var vClamped));
            Assert.Equal((int?)3600, vClamped);

            Assert.False(SettingsInput.TryParseOptionalPositiveInt("90s", 3600, out _));
            Assert.False(SettingsInput.TryParseOptionalPositiveInt("128,000", 1_000_000, out _));
            Assert.False(SettingsInput.TryParseOptionalPositiveInt("128.000", 1_000_000, out _));
            Assert.False(SettingsInput.TryParseOptionalPositiveInt("-5", 3600, out _));
            Assert.False(SettingsInput.TryParseOptionalPositiveInt("+5", 3600, out _));
            Assert.False(SettingsInput.TryParseOptionalPositiveInt("999999999999", 3600, out _));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
