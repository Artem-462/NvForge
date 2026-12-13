using NvForge.Core.Abstractions;
using NvForge.Core.Logging;
using NvForge.Core.Tweaks;
using Xunit;

namespace NvForge.Tests;

public sealed class MsiModeSafetyTests
{
    [Theory]
    [InlineData(@"PCI\VEN_10DE&DEV_2786&SUBSYS_51111462&REV_A1\4&1A2B3C4D&0&0008")]
    [InlineData(@"PCI\VEN_10DE&DEV_1B80&SUBSYS_33621462&REV_A1\4&123456&0&0008")]
    [InlineData(@"PCI\VEN_10DE&DEV_2206\4&1234&0&0008")]
    public void IsValidNvidiaPciInstanceId_AcceptsGenuineNvidiaPciIds(string validId)
    {
        Assert.True(MsiModeSafetyPolicy.IsValidNvidiaPciInstanceId(validId));
        Assert.True(MsiModeSafetyPolicy.TryBuildValidatedRegistryPaths(validId, out string msiPath, out string affPath));
        Assert.StartsWith(@"SYSTEM\CurrentControlSet\Enum\PCI\VEN_10DE&", msiPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(@"\MessageSignaledInterruptProperties", msiPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(@"\Affinity Policy", affPath, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"PCI\VEN_8086&DEV_A780&SUBSYS_12345678&REV_04\3&11583659&0&10")]
    [InlineData(@"PCI\VEN_1002&DEV_744C&SUBSYS_12345678&REV_C8\4&123456&0&0008")]
    [InlineData(@"PCI\VEN_10EC&DEV_8168&SUBSYS_12345678&REV_15\4&123456&0&00E0")]
    [InlineData(@"PCI\VEN_144D&DEV_A80A\4&123456&0&0008")]
    [InlineData(@"USB\VID_10DE&PID_0001\12345")]
    [InlineData(@"PCI\VEN_10DE&DEV_2786\..\Microsoft\Windows")]
    [InlineData(@"PCI\VEN_10DE&DEV_2786/4&1234&0&0008")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows")]
    [InlineData(@"PCI\VEN_10DE&DEV_2786\4&1234;calc.exe")]
    public void IsValidNvidiaPciInstanceId_RejectsNonNvidiaAndAdversarialPaths(string adversarialId)
    {
        Assert.False(MsiModeSafetyPolicy.IsValidNvidiaPciInstanceId(adversarialId));
        Assert.False(MsiModeSafetyPolicy.TryBuildValidatedRegistryPaths(adversarialId, out _, out _));
    }

    [Fact]
    public async Task InspectAndApply_StrictlyRejectsNonNvidiaAndNonDisplayDevicesWithZeroRegistryWrites()
    {
        var pciDevices = new FakePciDeviceEnumerator(
        [
            new PciDisplayDeviceInfo(@"PCI\VEN_8086&DEV_A780&SUBSYS_00000000&REV_04\3&11583659&0&10", "Intel(R) UHD Graphics 770", "Display", "Intel Corporation", "OK"),
            new PciDisplayDeviceInfo(@"PCI\VEN_1002&DEV_744C&SUBSYS_00000000&REV_C8\4&123456&0&0008", "AMD Radeon RX 7900", "Display", "Advanced Micro Devices, Inc.", "OK"),
            new PciDisplayDeviceInfo(@"PCI\VEN_10EC&DEV_8168&SUBSYS_00000000&REV_15\4&123456&0&00E0", "Realtek Gaming GbE", "Net", "Realtek", "OK"),
            new PciDisplayDeviceInfo(@"PCI\VEN_10DE&DEV_228E&SUBSYS_51111462&REV_A1\4&1A2B3C4D&0&0009", "NVIDIA High Definition Audio", "MEDIA", "NVIDIA", "OK"),
            new PciDisplayDeviceInfo(@"PCI\VEN_10DE&DEV_2786&SUBSYS_51111462&REV_A1\4&1A2B3C4D&0&0008", "NVIDIA GeForce RTX 4070", "Display", "NVIDIA", "OK")
        ]);

        var reg = new FakeRegistryOperator();
        var logger = new DiagnosticLogger();
        var msiTweak = new MsiModeTweak(pciDevices, reg, logger);

        MsiModeTweakState state = await msiTweak.InspectAsync();

        Assert.Single(state.Devices);
        Assert.Equal("NVIDIA GeForce RTX 4070", state.Devices[0].DeviceName);
        Assert.Equal(4, state.RejectedUnsafeDeviceCount);

        // Adversarial direct Apply with forged non-NVIDIA / traversal entries must write zero times for those entries.
        var tamperedTargets = new List<MsiModeDeviceState>
        {
            new(@"PCI\VEN_8086&DEV_A780\3&11583659&0&10", "Intel Spoof", "Intel", false, null, MsiDevicePriority.Undefined, null),
            new(@"PCI\VEN_1002&DEV_744C\4&1234&0&0008", "AMD Spoof", "AMD", false, null, MsiDevicePriority.Undefined, null),
            new(@"PCI\VEN_10DE&DEV_2786\..\Evil", "Traversal Spoof", "NVIDIA", false, null, MsiDevicePriority.Undefined, null)
        };

        (int applied, int rejected, bool changed) = msiTweak.Apply(tamperedTargets, enableMsiMode: true, MsiDevicePriority.High, isDryRun: false);

        Assert.Equal(0, applied);
        Assert.Equal(3, rejected);
        Assert.False(changed);
        Assert.Empty(reg.WrittenDwords);
    }
}

internal sealed class FakePciDeviceEnumerator(IReadOnlyList<PciDisplayDeviceInfo> devices) : IPciDeviceEnumerator
{
    public Task<IReadOnlyList<PciDisplayDeviceInfo>> EnumerateDisplayDevicesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(devices);
}
