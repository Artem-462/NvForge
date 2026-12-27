using NvForge.Core.Models;
using NvForge.Core.Services;
using Xunit;

namespace NvForge.Tests;

public sealed class GpuArchitectureClassifierTests
{
    [Theory]
    [InlineData(0x2B85U, "NVIDIA GeForce RTX 5090", GpuArchitecture.Blackwell)]
    [InlineData(0x2684U, "NVIDIA GeForce RTX 4090", GpuArchitecture.AdaLovelace)]
    [InlineData(0x2786U, "NVIDIA GeForce RTX 4070", GpuArchitecture.AdaLovelace)]
    [InlineData(0x2204U, "NVIDIA GeForce RTX 3090", GpuArchitecture.Ampere)]
    [InlineData(0x2484U, "NVIDIA GeForce RTX 3070", GpuArchitecture.Ampere)]
    [InlineData(0x1E82U, "NVIDIA GeForce RTX 2080", GpuArchitecture.Turing)]
    [InlineData(0x2184U, "NVIDIA GeForce GTX 1660", GpuArchitecture.Turing)]
    [InlineData(0x1D81U, "NVIDIA TITAN V", GpuArchitecture.Volta)]
    [InlineData(0x1B80U, "NVIDIA GeForce GTX 1080", GpuArchitecture.Pascal)]
    [InlineData(0x1C03U, "NVIDIA GeForce GTX 1060 6GB", GpuArchitecture.Pascal)]
    [InlineData(0x13C2U, "NVIDIA GeForce GTX 970", GpuArchitecture.Maxwell)]
    [InlineData(0x17C8U, "NVIDIA GeForce GTX TITAN X", GpuArchitecture.Maxwell)]
    [InlineData(0x1180U, "NVIDIA GeForce GTX 680", GpuArchitecture.Kepler)]
    public void Classify_UsesPciDeviceIdAccurately(uint deviceId, string modelName, GpuArchitecture expected)
    {
        GpuArchitecture actual = GpuArchitectureClassifier.Classify(deviceId, modelName);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("NVIDIA GeForce RTX 5080", GpuArchitecture.Blackwell)]
    [InlineData("NVIDIA GeForce RTX 4080 SUPER", GpuArchitecture.AdaLovelace)]
    [InlineData("NVIDIA GeForce RTX 3060 Ti", GpuArchitecture.Ampere)]
    [InlineData("NVIDIA GeForce GTX 1660 SUPER", GpuArchitecture.Turing)]
    [InlineData("NVIDIA TITAN V", GpuArchitecture.Volta)]
    [InlineData("NVIDIA GeForce GTX 1080 Ti", GpuArchitecture.Pascal)]
    [InlineData("NVIDIA GeForce GTX 980 Ti", GpuArchitecture.Maxwell)]
    [InlineData("NVIDIA GeForce GTX 780 Ti", GpuArchitecture.Kepler)]
    [InlineData("Microsoft Basic Display Adapter", GpuArchitecture.Unknown)]
    public void Classify_FallsBackToModelNameWhenDeviceIdMissing(string modelName, GpuArchitecture expected)
    {
        GpuArchitecture actual = GpuArchitectureClassifier.Classify((uint?)null, modelName);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Classify_HexStringOverloadParsesPrefixedHex()
    {
        GpuArchitecture actual = GpuArchitectureClassifier.Classify("0x2684", "Unknown GPU");
        Assert.Equal(GpuArchitecture.AdaLovelace, actual);
    }

    [Fact]
    public void Classify_DistinguishesWorkstationQuadroHopperAndBlackwellDataCenter()
    {
        Assert.Equal(GpuArchitecture.AdaLovelace, GpuArchitectureClassifier.Classify((uint?)null, "NVIDIA RTX 5000 Ada Generation"));
        Assert.Equal(GpuArchitecture.AdaLovelace, GpuArchitectureClassifier.Classify((uint?)null, "NVIDIA RTX 2000 Ada Generation"));
        Assert.Equal(GpuArchitecture.Turing, GpuArchitectureClassifier.Classify((uint?)null, "NVIDIA Quadro RTX 5000"));
        Assert.Equal(GpuArchitecture.Hopper, GpuArchitectureClassifier.Classify((uint?)null, "NVIDIA H100 PCIe"));
        Assert.Equal(GpuArchitecture.Hopper, GpuArchitectureClassifier.Classify(0x2330u, "NVIDIA H200"));
        Assert.Equal(GpuArchitecture.Blackwell, GpuArchitectureClassifier.Classify((uint?)null, "NVIDIA B200"));
        Assert.Equal(GpuArchitecture.Blackwell, GpuArchitectureClassifier.Classify(0x2901u, "NVIDIA GB200"));
    }
}
