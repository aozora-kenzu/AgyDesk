using AgyDesk.Core.Agy;
using AgyDesk.Core.Models;
using AgyDesk.Core.Providers;
using Xunit;

namespace AgyDesk.Core.Tests;

public sealed class ModelEffortTests
{
    [Fact]
    public void Detector_RespectsAcpThoughtLevelMetadata()
    {
        var acpModel = new ModelDescriptor
        {
            Id = "gemini-3-pro",
            DisplayName = "Gemini 3 Pro",
            ProviderKind = ProviderKind.AntigravityCli,
            SupportedParameters = ["thought_level"],
            SupportedEfforts = [ThinkingEffort.Standard, ThinkingEffort.Low, ThinkingEffort.High, ThinkingEffort.Max]
        };

        ModelEffortDetector.Apply(acpModel);
        Assert.True(acpModel.SupportsReasoning);
        Assert.Equal([ThinkingEffort.Standard, ThinkingEffort.Low, ThinkingEffort.High, ThinkingEffort.Max], acpModel.SupportedEfforts);
    }

    [Theory]
    [InlineData("auto", false, 1)]
    [InlineData("gemini-2.5-pro", true, 6)]
    [InlineData("gemini-3-flash", true, 6)]
    [InlineData("claude-sonnet-4-20250514", true, 6)]
    [InlineData("gpt-5", true, 6)]
    [InlineData("o4-mini", true, 6)]
    [InlineData("legacy-fast-model", false, 1)]
    public void Detector_AlwaysProvidesAtLeastOneEffort(string id, bool expectedReasoning, int expectedCount)
    {
        var model = new ModelDescriptor
        {
            Id = id,
            DisplayName = id,
            ProviderKind = ProviderKind.AntigravityCli
        };
        ModelEffortDetector.Apply(model);
        Assert.Equal(expectedReasoning, model.SupportsReasoning);
        Assert.Equal(expectedCount, model.SupportedEfforts.Count);
        Assert.NotEmpty(model.EffortDetectionNote);
    }

    [Fact]
    public void ResolveEffort_FallsBackGracefully()
    {
        var standardModel = new ModelDescriptor { Id = "auto", ProviderKind = ProviderKind.AntigravityCli };
        Assert.Equal(ThinkingEffort.Standard, ModelEffortDetector.ResolveEffort(standardModel, ThinkingEffort.High));

        var limitedReasoning = new ModelDescriptor
        {
            Id = "custom-think",
            ProviderKind = ProviderKind.AntigravityCli,
            SupportedParameters = ["thought_level"],
            SupportedEfforts = [ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High]
        };
        Assert.Equal(ThinkingEffort.Medium, ModelEffortDetector.ResolveEffort(limitedReasoning, ThinkingEffort.Max));
        Assert.Equal(ThinkingEffort.High, ModelEffortDetector.ResolveEffort(limitedReasoning, ThinkingEffort.High));
    }

    [Fact]
    public void AgyAcpClient_ResolveThoughtLevelValue_MapsAllVariants()
    {
        var options = new[] { "None", "Low", "Medium", "High", "Extra", "Max" };
        Assert.Null(AgyAcpClient.ResolveThoughtLevelValue(ThinkingEffort.Standard, options));
        Assert.Equal("Low", AgyAcpClient.ResolveThoughtLevelValue(ThinkingEffort.Low, options));
        Assert.Equal("Medium", AgyAcpClient.ResolveThoughtLevelValue(ThinkingEffort.Medium, options));
        Assert.Equal("High", AgyAcpClient.ResolveThoughtLevelValue(ThinkingEffort.High, options));
        Assert.Equal("Extra", AgyAcpClient.ResolveThoughtLevelValue(ThinkingEffort.ExtraHigh, options));
        Assert.Equal("Max", AgyAcpClient.ResolveThoughtLevelValue(ThinkingEffort.Max, options));
    }
}
