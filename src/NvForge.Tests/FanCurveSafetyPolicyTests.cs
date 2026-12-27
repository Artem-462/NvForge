using NvForge.Core.Experimental.Tuning;
using Xunit;

namespace NvForge.Tests;

public sealed class FanCurveSafetyPolicyTests
{
    [Fact]
    public void TryClampPowerLimitMilliwatts_ClampsWithinVbiosBoundsAndRejectsInvalidRanges()
    {
        Assert.True(FanCurveSafetyPolicy.TryClampPowerLimitMilliwatts(40.0, 60_000, 140_000, out uint low));
        Assert.Equal(60_000u, low);

        Assert.True(FanCurveSafetyPolicy.TryClampPowerLimitMilliwatts(250.0, 60_000, 140_000, out uint high));
        Assert.Equal(140_000u, high);

        Assert.True(FanCurveSafetyPolicy.TryClampPowerLimitMilliwatts(102.4, 60_000, 140_000, out uint mid));
        Assert.Equal(102_400u, mid);

        // Guard against uint milliwatt overflow above ~4294.967 W.
        Assert.True(FanCurveSafetyPolicy.TryClampPowerLimitMilliwatts(4295.0, 60_000, 350_000, out uint overflow1));
        Assert.Equal(350_000u, overflow1);
        Assert.True(FanCurveSafetyPolicy.TryClampPowerLimitMilliwatts(5_000_000.0, 60_000, 350_000, out uint overflow2));
        Assert.Equal(350_000u, overflow2);

        Assert.False(FanCurveSafetyPolicy.TryClampPowerLimitMilliwatts(100.0, null, 140_000, out _));
        Assert.False(FanCurveSafetyPolicy.TryClampPowerLimitMilliwatts(100.0, 0, 140_000, out _));
        Assert.False(FanCurveSafetyPolicy.TryClampPowerLimitMilliwatts(100.0, 150_000, 140_000, out _));
        Assert.False(FanCurveSafetyPolicy.TryClampPowerLimitMilliwatts(double.NaN, 60_000, 140_000, out _));
        Assert.False(FanCurveSafetyPolicy.TryClampPowerLimitMilliwatts(double.PositiveInfinity, 60_000, 140_000, out _));
    }

    [Fact]
    public void ValidateAndNormalizeCurve_RejectsInvalidPointCountsAndRanges()
    {
        Assert.False(FanCurveSafetyPolicy.ValidateAndNormalizeCurve(null).IsValid);
        Assert.False(FanCurveSafetyPolicy.ValidateAndNormalizeCurve([new(40, 30)]).IsValid);

        List<FanCurvePoint> tooMany = Enumerable.Range(0, 9)
            .Select(i => new FanCurvePoint(30 + (i * 5), 20 + (i * 5)))
            .ToList();
        Assert.False(FanCurveSafetyPolicy.ValidateAndNormalizeCurve(tooMany).IsValid);

        Assert.False(FanCurveSafetyPolicy.ValidateAndNormalizeCurve([new(40, -1), new(70, 50)]).IsValid);
        Assert.False(FanCurveSafetyPolicy.ValidateAndNormalizeCurve([new(40, 30), new(70, 101)]).IsValid);
    }

    [Fact]
    public void ValidateAndNormalizeCurve_SortsByTemperatureAndEnforcesMonotonicFanSpeed()
    {
        FanCurveValidationResult result = FanCurveSafetyPolicy.ValidateAndNormalizeCurve(
        [
            new(70, 50),
            new(40, 60),
            new(55, 40)
        ]);

        Assert.True(result.IsValid);
        Assert.Equal([40, 55, 70], result.NormalizedPoints.Select(p => p.TemperatureC).ToArray());
        Assert.Equal([60, 60, 60], result.NormalizedPoints.Select(p => p.FanSpeedPercent).ToArray());
    }

    [Theory]
    [InlineData(64, 0, false)]
    [InlineData(65, 40, false)]
    [InlineData(70, 40, false)]
    [InlineData(75, 65, false)]
    [InlineData(80, 65, false)]
    [InlineData(83, 100, true)]
    [InlineData(85, 100, true)]
    public void Evaluate_EnforcesUnbypassableHardThermalSafetyFloorsEvenForZeroPercentCurve(
        int tempC,
        int expectedMinFan,
        bool expectedEmergency)
    {
        IReadOnlyList<FanCurvePoint> zeroCurve = [new(20, 0), new(95, 0)];
        FanCurveHysteresisState state = FanCurveHysteresisState.Initial;

        FanCurveEvaluationResult eval = FanCurveSafetyPolicy.Evaluate(
            zeroCurve,
            tempC,
            hysteresisC: 3,
            shutdownThresholdC: 102,
            ref state);

        Assert.True(eval.EffectiveFanPercent >= expectedMinFan);
        Assert.Equal(expectedEmergency, eval.EmergencyOverrideTriggered);
        if (expectedMinFan > 0)
        {
            Assert.True(eval.SafetyFloorApplied);
        }
    }

    [Fact]
    public void ComputeEmergencyTemperatureC_PreservesTenDegreeMarginForLaptopGpus()
    {
        Assert.Equal(83, FanCurveSafetyPolicy.ComputeEmergencyTemperatureC(null));
        Assert.Equal(83, FanCurveSafetyPolicy.ComputeEmergencyTemperatureC(102));
        Assert.Equal(81, FanCurveSafetyPolicy.ComputeEmergencyTemperatureC(91));
        Assert.Equal(75, FanCurveSafetyPolicy.ComputeEmergencyTemperatureC(85));
        Assert.Equal(70, FanCurveSafetyPolicy.ComputeEmergencyTemperatureC(75));
    }

    [Fact]
    public void ValidateAndNormalizeCurve_DeduplicatesIdenticalTemperaturesKeepingHighestFan()
    {
        FanCurveValidationResult result = FanCurveSafetyPolicy.ValidateAndNormalizeCurve(
        [
            new(50, 30),
            new(50, 45),
            new(70, 70)
        ]);

        Assert.True(result.IsValid);
        Assert.Equal([50, 70], result.NormalizedPoints.Select(p => p.TemperatureC).ToArray());
        Assert.Equal([45, 70], result.NormalizedPoints.Select(p => p.FanSpeedPercent).ToArray());
        Assert.False(FanCurveSafetyPolicy.ValidateAndNormalizeCurve([new(50, 30), new(50, 50)]).IsValid);
    }

    [Fact]
    public void Evaluate_HysteresisCancelsRampDownOnTemperatureRebound()
    {
        // Case 1: Rebound while ramping down with target still below previousFan must cancel ramp-down and hold.
        IReadOnlyList<FanCurvePoint> steepCurve =
        [
            new(40, 20),
            new(65, 45),
            new(70, 95),
            new(80, 100)
        ];

        FanCurveHysteresisState state = FanCurveHysteresisState.Initial;

        FanCurveEvaluationResult t1 = FanCurveSafetyPolicy.Evaluate(steepCurve, 70, hysteresisC: 3, null, ref state);
        Assert.Equal(95, t1.EffectiveFanPercent);

        // Drop by 3 C starts ramp-down from 95% -> 87% (target at 67 C is 65%).
        FanCurveEvaluationResult t2 = FanCurveSafetyPolicy.Evaluate(steepCurve, 67, hysteresisC: 3, null, ref state);
        Assert.Equal(87, t2.EffectiveFanPercent);
        Assert.True(state.IsRampingDown);

        // Rebound 67 -> 68 C (target 75%) must cancel ramp-down and hold 87% instead of stepping down to 79%.
        FanCurveEvaluationResult t3 = FanCurveSafetyPolicy.Evaluate(steepCurve, 68, hysteresisC: 3, null, ref state);
        Assert.Equal(87, t3.EffectiveFanPercent);
        Assert.True(t3.HysteresisHeld);
        Assert.False(state.IsRampingDown);

        // Further rise to 69 C (target 85%) keeps holding 87% without spinning down.
        FanCurveEvaluationResult t4 = FanCurveSafetyPolicy.Evaluate(steepCurve, 69, hysteresisC: 3, null, ref state);
        Assert.Equal(87, t4.EffectiveFanPercent);
        Assert.True(t4.HysteresisHeld);
        Assert.False(state.IsRampingDown);

        // Case 2: Rebound 70 -> 67 -> 69 C where 69 C target exceeds current stepped speed immediately follows higher target.
        IReadOnlyList<FanCurvePoint> kneeCurve =
        [
            new(40, 20),
            new(66, 40),
            new(67, 50),
            new(69, 86),
            new(70, 90),
            new(80, 100)
        ];

        FanCurveHysteresisState kneeState = FanCurveHysteresisState.Initial;
        Assert.Equal(90, FanCurveSafetyPolicy.Evaluate(kneeCurve, 70, hysteresisC: 3, null, ref kneeState).EffectiveFanPercent);

        FanCurveEvaluationResult kneeDrop = FanCurveSafetyPolicy.Evaluate(kneeCurve, 67, hysteresisC: 3, null, ref kneeState);
        Assert.Equal(82, kneeDrop.EffectiveFanPercent);
        Assert.True(kneeState.IsRampingDown);

        FanCurveEvaluationResult kneeRebound = FanCurveSafetyPolicy.Evaluate(kneeCurve, 69, hysteresisC: 3, null, ref kneeState);
        Assert.Equal(86, kneeRebound.EffectiveFanPercent);
        Assert.False(kneeRebound.HysteresisHeld);
        Assert.False(kneeState.IsRampingDown);
    }

    [Fact]
    public void Evaluate_HysteresisSpinsUpImmediatelyHoldsSmallDropsAndRampsDownSmoothly()
    {
        IReadOnlyList<FanCurvePoint> curve =
        [
            new(40, 20),
            new(60, 60),
            new(80, 100)
        ];

        FanCurveHysteresisState state = FanCurveHysteresisState.Initial;

        FanCurveEvaluationResult t1 = FanCurveSafetyPolicy.Evaluate(curve, 60, hysteresisC: 3, null, ref state);
        Assert.Equal(60, t1.EffectiveFanPercent);
        Assert.False(t1.HysteresisHeld);

        // Heating ramps up immediately.
        FanCurveEvaluationResult t2 = FanCurveSafetyPolicy.Evaluate(curve, 65, hysteresisC: 3, null, ref state);
        Assert.Equal(70, t2.EffectiveFanPercent);
        Assert.False(t2.HysteresisHeld);

        // Small drop of 2 C (< 3 C hysteresis) holds steady.
        FanCurveEvaluationResult t3 = FanCurveSafetyPolicy.Evaluate(curve, 63, hysteresisC: 3, null, ref state);
        Assert.Equal(70, t3.EffectiveFanPercent);
        Assert.True(t3.HysteresisHeld);

        // Drop of 5 C (>= 3 C hysteresis) ramps down cleanly with step limit.
        FanCurveEvaluationResult t4 = FanCurveSafetyPolicy.Evaluate(curve, 60, hysteresisC: 3, null, ref state);
        Assert.True(t4.EffectiveFanPercent < 70);
        Assert.True(t4.EffectiveFanPercent >= 60);
        Assert.Equal(70 - FanCurveSafetyPolicy.MaxRampDownStepPercent, t4.EffectiveFanPercent);
        Assert.False(t4.HysteresisHeld);
    }

    [Fact]
    public void GetPresets_AllCuratedPresetsAreValid()
    {
        IReadOnlyList<GpuTuningPreset> presets = FanCurveSafetyPolicy.GetPresets();
        Assert.Equal(3, presets.Count);

        foreach (GpuTuningPreset preset in presets)
        {
            FanCurveValidationResult validation = FanCurveSafetyPolicy.ValidateAndNormalizeCurve(preset.CurvePoints);
            Assert.True(validation.IsValid, $"Preset {preset.Id} failed validation: {validation.ErrorLocalizationKey}");
        }
    }
}
