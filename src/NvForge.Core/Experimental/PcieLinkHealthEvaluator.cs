namespace NvForge.Core.Experimental;

/// <summary>
/// Classifies PCIe Gen/Width health, distinguishing normal idle Gen1/Gen2 power-saving from real lane-width bottlenecks.
/// </summary>
public static class PcieLinkHealthEvaluator
{
    private const uint HighLoadThresholdPercent = 35;

    public static PcieLinkEvaluation Evaluate(
        uint? currentGen,
        uint? currentWidth,
        uint? maxGen,
        uint? maxWidth,
        uint? gpuUtilizationPercent,
        ulong? throttleBitmask)
    {
        string currentDisplay = currentGen.HasValue && currentWidth.HasValue
            ? $"Gen{currentGen.Value} x{currentWidth.Value}"
            : "--";

        string maxDisplay = maxGen.HasValue && maxWidth.HasValue
            ? $"Max Gen{maxGen.Value} x{maxWidth.Value}"
            : "--";

        if (!currentGen.HasValue || !currentWidth.HasValue || !maxGen.HasValue || !maxWidth.HasValue)
        {
            return new PcieLinkEvaluation(
                PcieLinkHealthStatus.Unknown,
                currentDisplay,
                maxDisplay,
                "Lab_Pcie_Unknown");
        }

        // Degraded lane width (e.g. x4 or x8 instead of x16) indicates physical slot, bifurcation, or riser bottleneck.
        if (currentWidth.Value < maxWidth.Value)
        {
            return new PcieLinkEvaluation(
                PcieLinkHealthStatus.DegradedLaneWidth,
                currentDisplay,
                maxDisplay,
                "Lab_Pcie_DegradedWidth");
        }

        if (currentGen.Value >= maxGen.Value)
        {
            return new PcieLinkEvaluation(
                PcieLinkHealthStatus.Healthy,
                currentDisplay,
                maxDisplay,
                "Lab_Pcie_Healthy");
        }

        bool isIdleFlag = throttleBitmask.HasValue &&
                          (throttleBitmask.Value & NvmlThrottleReasonDecoder.GpuIdleMask) != 0;
        bool isLowLoad = !gpuUtilizationPercent.HasValue || gpuUtilizationPercent.Value < HighLoadThresholdPercent;

        if (isIdleFlag || isLowLoad)
        {
            return new PcieLinkEvaluation(
                PcieLinkHealthStatus.IdlePowerSaving,
                currentDisplay,
                maxDisplay,
                "Lab_Pcie_IdlePowerSaving");
        }

        return new PcieLinkEvaluation(
            PcieLinkHealthStatus.DegradedGenerationUnderLoad,
            currentDisplay,
            maxDisplay,
            "Lab_Pcie_DegradedGenLoad");
    }
}
