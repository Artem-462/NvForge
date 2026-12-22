namespace NvForge.Core.Experimental.Tuning;

/// <summary>
/// Power limit clamping, curve normalization, thermal safety floors,
/// hysteresis evaluation, and preset definitions.
/// </summary>
public static class FanCurveSafetyPolicy
{
    public const int MinPoints = 2;
    public const int MaxPoints = 8;
    public const int MinTemperatureC = 20;
    public const int MaxTemperatureC = 95;
    public const int MinAllowedPointTemperatureC = 0;
    public const int MaxAllowedPointTemperatureC = 110;
    public const int MinFanPercent = 0;
    public const int MaxFanPercent = 100;

    public const int Tier1TempC = 65;
    public const int Tier1MinFanPercent = 40;
    public const int Tier2TempC = 75;
    public const int Tier2MinFanPercent = 65;

    public const int DefaultEmergencyTempC = 83;
    public const int EmergencyShutdownMarginC = 10;
    public const int EmergencyBoundMinC = 70;
    public const int EmergencyBoundMaxC = 90;

    public const int DefaultHysteresisC = 3;
    public const int MinHysteresisC = 1;
    public const int MaxHysteresisC = 10;
    public const int MaxRampDownStepPercent = 8;

    /// <summary>
    /// Computes the effective emergency thermal override threshold using the safer (lower)
    /// value between 83 C and (shutdown threshold - 10 C) clamped to [70, 90] C.
    /// </summary>
    public static int ComputeEmergencyTemperatureC(uint? shutdownThresholdC)
    {
        if (!shutdownThresholdC.HasValue || shutdownThresholdC.Value == 0)
        {
            return DefaultEmergencyTempC;
        }

        long derived = Math.Clamp(
            (long)shutdownThresholdC.Value - EmergencyShutdownMarginC,
            EmergencyBoundMinC,
            EmergencyBoundMaxC);

        return Math.Min(DefaultEmergencyTempC, (int)derived);
    }

    /// <summary>
    /// Strictly clamps a requested power limit in watts to VBIOS [minLimitMw, maxLimitMw].
    /// Returns false if VBIOS constraints are missing, zero, inverted, or input is non-finite.
    /// </summary>
    public static bool TryClampPowerLimitMilliwatts(
        double targetWatts,
        uint? minLimitMw,
        uint? maxLimitMw,
        out uint clampedMilliwatts)
    {
        clampedMilliwatts = 0;
        if (!minLimitMw.HasValue ||
            !maxLimitMw.HasValue ||
            minLimitMw.Value == 0 ||
            maxLimitMw.Value < minLimitMw.Value ||
            double.IsNaN(targetWatts) ||
            double.IsInfinity(targetWatts))
        {
            return false;
        }

        double rawMw = targetWatts * 1000.0;
        double clampedDoubleMw = Math.Clamp(rawMw, minLimitMw.Value, maxLimitMw.Value);
        long roundedMw = (long)Math.Round(clampedDoubleMw, MidpointRounding.AwayFromZero);
        clampedMilliwatts = (uint)Math.Clamp(roundedMw, minLimitMw.Value, maxLimitMw.Value);
        return true;
    }

    /// <summary>
    /// Validates curve point count and ranges, sorts ascending by temperature,
    /// and enforces monotonic non-decreasing fan speed.
    /// </summary>
    public static FanCurveValidationResult ValidateAndNormalizeCurve(IReadOnlyList<FanCurvePoint>? points)
    {
        if (points is null || points.Count < MinPoints || points.Count > MaxPoints)
        {
            return new FanCurveValidationResult(false, "Tuning_ErrorCurvePointCount", []);
        }

        for (int i = 0; i < points.Count; i++)
        {
            FanCurvePoint pt = points[i];
            if (pt.FanSpeedPercent is < MinFanPercent or > MaxFanPercent)
            {
                return new FanCurveValidationResult(false, "Tuning_ErrorFanSpeedRange", []);
            }

            if (pt.TemperatureC is < MinAllowedPointTemperatureC or > MaxAllowedPointTemperatureC)
            {
                return new FanCurveValidationResult(false, "Tuning_ErrorTempRange", []);
            }
        }

        List<FanCurvePoint> deduped = points
            .GroupBy(p => p.TemperatureC)
            .Select(g => new FanCurvePoint(g.Key, g.Max(p => p.FanSpeedPercent)))
            .OrderBy(p => p.TemperatureC)
            .ToList();

        if (deduped.Count < MinPoints)
        {
            return new FanCurveValidationResult(false, "Tuning_ErrorCurvePointCount", []);
        }

        var normalized = new List<FanCurvePoint>(deduped.Count);
        int runningMinFan = MinFanPercent;
        for (int i = 0; i < deduped.Count; i++)
        {
            int effectiveFan = Math.Max(deduped[i].FanSpeedPercent, runningMinFan);
            runningMinFan = effectiveFan;
            normalized.Add(new FanCurvePoint(deduped[i].TemperatureC, effectiveFan));
        }

        return new FanCurveValidationResult(true, string.Empty, normalized);
    }

    /// <summary>
    /// Returns the hard minimum safe fan speed percentage for the given GPU temperature.
    /// </summary>
    public static int GetHardSafetyFloorPercent(int temperatureC, uint? shutdownThresholdC = null)
    {
        int emergencyTempC = ComputeEmergencyTemperatureC(shutdownThresholdC);
        if (temperatureC >= emergencyTempC)
        {
            return MaxFanPercent;
        }

        if (temperatureC >= Tier2TempC)
        {
            return Tier2MinFanPercent;
        }

        if (temperatureC >= Tier1TempC)
        {
            return Tier1MinFanPercent;
        }

        return MinFanPercent;
    }

    /// <summary>
    /// Linearly interpolates a normalized (sorted, monotonic) curve at the given temperature.
    /// </summary>
    public static int EvaluateRawCurve(IReadOnlyList<FanCurvePoint> normalizedPoints, int temperatureC)
    {
        if (normalizedPoints.Count == 0)
        {
            return MaxFanPercent;
        }

        if (temperatureC <= normalizedPoints[0].TemperatureC)
        {
            return Math.Clamp(normalizedPoints[0].FanSpeedPercent, MinFanPercent, MaxFanPercent);
        }

        FanCurvePoint last = normalizedPoints[^1];
        if (temperatureC >= last.TemperatureC)
        {
            return Math.Clamp(last.FanSpeedPercent, MinFanPercent, MaxFanPercent);
        }

        for (int i = 0; i < normalizedPoints.Count - 1; i++)
        {
            FanCurvePoint a = normalizedPoints[i];
            FanCurvePoint b = normalizedPoints[i + 1];

            if (b.TemperatureC <= a.TemperatureC || temperatureC < a.TemperatureC || temperatureC > b.TemperatureC)
            {
                continue;
            }

            double ratio = (double)(temperatureC - a.TemperatureC) / (b.TemperatureC - a.TemperatureC);
            double interpolated = a.FanSpeedPercent + (ratio * (b.FanSpeedPercent - a.FanSpeedPercent));
            return Math.Clamp((int)Math.Round(interpolated, MidpointRounding.AwayFromZero), MinFanPercent, MaxFanPercent);
        }

        return Math.Clamp(last.FanSpeedPercent, MinFanPercent, MaxFanPercent);
    }

    /// <summary>
    /// Evaluates a fan curve against current temperature with thermal safety floors,
    /// emergency override, hysteresis on temperature drops, and ramp-down rate limiting.
    /// </summary>
    public static FanCurveEvaluationResult Evaluate(
        IReadOnlyList<FanCurvePoint> points,
        int currentTempC,
        int hysteresisC,
        uint? shutdownThresholdC,
        ref FanCurveHysteresisState state)
    {
        FanCurveValidationResult validation = ValidateAndNormalizeCurve(points);
        if (!validation.IsValid)
        {
            throw new ArgumentException($"Invalid fan curve ({validation.ErrorLocalizationKey}).", nameof(points));
        }

        int rawFan = EvaluateRawCurve(validation.NormalizedPoints, currentTempC);
        int emergencyThresholdC = ComputeEmergencyTemperatureC(shutdownThresholdC);
        int floorFan = GetHardSafetyFloorPercent(currentTempC, shutdownThresholdC);
        bool emergency = currentTempC >= emergencyThresholdC;
        int safeTarget = Math.Max(rawFan, floorFan);
        bool safetyFloorApplied = floorFan > rawFan;

        if (emergency)
        {
            state = new FanCurveHysteresisState(MaxFanPercent, currentTempC, false);
            return new FanCurveEvaluationResult(
                InputTemperatureC: currentTempC,
                RawCurveFanPercent: rawFan,
                SafetyFloorFanPercent: MaxFanPercent,
                EffectiveFanPercent: MaxFanPercent,
                SafetyFloorApplied: true,
                EmergencyOverrideTriggered: true,
                HysteresisHeld: false,
                EffectiveEmergencyThresholdC: emergencyThresholdC);
        }

        int clampedHysteresis = Math.Clamp(hysteresisC, MinHysteresisC, MaxHysteresisC);
        bool hysteresisHeld = false;
        int effective;

        if (!state.LastAppliedFanPercent.HasValue)
        {
            effective = safeTarget;
            state = new FanCurveHysteresisState(effective, currentTempC, false);
        }
        else
        {
            int previousFan = state.LastAppliedFanPercent.Value;
            if (safeTarget > previousFan)
            {
                // Immediate spin-up on heating.
                effective = safeTarget;
                state = new FanCurveHysteresisState(effective, currentTempC, false);
            }
            else if (safeTarget == previousFan)
            {
                int anchor = Math.Max(currentTempC, state.HoldAnchorTempC ?? currentTempC);
                effective = safeTarget;
                state = new FanCurveHysteresisState(effective, anchor, false);
            }
            else
            {
                int anchor = state.HoldAnchorTempC ?? currentTempC;
                bool tempRoseDuringRampDown = state.IsRampingDown && currentTempC > anchor;
                bool tempDroppedEnough = anchor - currentTempC >= clampedHysteresis;

                if (tempRoseDuringRampDown)
                {
                    // Cancel active ramp-down immediately when temperature rebounds.
                    effective = Math.Max(previousFan, floorFan);
                    hysteresisHeld = true;
                    state = new FanCurveHysteresisState(effective, currentTempC, false);
                }
                else if (state.IsRampingDown || tempDroppedEnough)
                {
                    int stepped = Math.Max(safeTarget, previousFan - MaxRampDownStepPercent);
                    effective = Math.Max(stepped, floorFan);
                    bool stillRampingDown = effective > safeTarget;
                    state = new FanCurveHysteresisState(effective, currentTempC, stillRampingDown);
                }
                else
                {
                    effective = Math.Max(previousFan, floorFan);
                    hysteresisHeld = true;
                    state = new FanCurveHysteresisState(effective, Math.Max(currentTempC, anchor), false);
                }
            }
        }

        return new FanCurveEvaluationResult(
            InputTemperatureC: currentTempC,
            RawCurveFanPercent: rawFan,
            SafetyFloorFanPercent: floorFan,
            EffectiveFanPercent: effective,
            SafetyFloorApplied: safetyFloorApplied,
            EmergencyOverrideTriggered: false,
            HysteresisHeld: hysteresisHeld,
            EffectiveEmergencyThresholdC: emergencyThresholdC);
    }

    public static IReadOnlyList<FanCurvePoint> GetDefaultCurvePoints() =>
    [
        new(40, 30),
        new(55, 45),
        new(65, 60),
        new(75, 80),
        new(83, 100)
    ];

    public static IReadOnlyList<GpuTuningPreset> GetPresets() =>
    [
        new(
            GpuTuningPresetId.HardwareDefaultAuto,
            "Tuning_Preset_Auto",
            PowerLimitPercentOfDefault: 100.0,
            UseHardwareAutoFan: true,
            HysteresisC: DefaultHysteresisC,
            CurvePoints: GetDefaultCurvePoints()),
        new(
            GpuTuningPresetId.QuietAndCool,
            "Tuning_Preset_QuietCool",
            PowerLimitPercentOfDefault: 85.0,
            UseHardwareAutoFan: false,
            HysteresisC: DefaultHysteresisC,
            CurvePoints:
            [
                new(40, 25),
                new(55, 38),
                new(65, 50),
                new(75, 70),
                new(83, 100)
            ]),
        new(
            GpuTuningPresetId.MaxCooling,
            "Tuning_Preset_MaxCooling",
            PowerLimitPercentOfDefault: 100.0,
            UseHardwareAutoFan: false,
            HysteresisC: 2,
            CurvePoints:
            [
                new(40, 45),
                new(55, 60),
                new(65, 75),
                new(75, 90),
                new(83, 100)
            ])
    ];
}
