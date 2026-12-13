using NvForge.Core.Tweaks;
using Xunit;

namespace NvForge.Tests;

public sealed class SafeTweaksProfileSerializationTests
{
    [Fact]
    public void SerializeAndDeserialize_RoundTripsAllFieldsCleanly()
    {
        var original = new SafeTweaksDesiredConfig
        {
            EnableMsiMode = true,
            MsiPriority = MsiDevicePriority.High,
            DisableMpo = true,
            EnableHags = false,
            DisableNvidiaTelemetry = true,
            LowLatencyMode = LowLatencyModeOption.Ultra,
            FrameRateLimitFps = 141,
            PowerManagementMode = PowerManagementOption.PreferMaximumPerformance,
            ShaderCacheSize = ShaderCacheSizeOption.Size10Gb
        };

        string json = SafeTweaksProfileSerializer.Serialize(original, "Competitive 141", "0.3.0");
        ProfileValidationResult parsed = SafeTweaksProfileSerializer.DeserializeAndValidate(json);

        Assert.True(parsed.IsValid);
        Assert.Equal("Competitive 141", parsed.ProfileName);
        Assert.NotNull(parsed.Config);
        Assert.Equal(original, parsed.Config);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not valid json")]
    [InlineData("""{"SchemaVersion": 99}""")]
    [InlineData("""{"SchemaVersion": 1, "FrameRateLimitFps": -5}""")]
    [InlineData("""{"SchemaVersion": 1, "FrameRateLimitFps": 15}""")]
    [InlineData("""{"SchemaVersion": 1, "FrameRateLimitFps": 501}""")]
    [InlineData("""{"SchemaVersion": 1, "LowLatencyMode": "TurboHack"}""")]
    [InlineData("""{"SchemaVersion": 1, "MsiPriority": "Realtime"}""")]
    [InlineData("""{"SchemaVersion": 1, "ShaderCacheSize": "999TB"}""")]
    public void DeserializeAndValidate_RejectsMalformedAndOutOfRangeProfiles(string badJson)
    {
        ProfileValidationResult result = SafeTweaksProfileSerializer.DeserializeAndValidate(badJson);

        Assert.False(result.IsValid);
        Assert.Null(result.Config);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }
}
