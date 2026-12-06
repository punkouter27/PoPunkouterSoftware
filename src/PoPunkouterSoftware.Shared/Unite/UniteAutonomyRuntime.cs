namespace PoPunkouterSoftware.Shared;

/// <summary>
/// Pure, zero-I/O, AOT-compatible .NET 10 twin of the UNITE edge-autonomy modules
/// (<c>unite-autonomy.js</c> and UE 5.8 <c>UniteAutonomy.h</c>):
/// Actuator thermal/BEMF pre-trip governor &amp; anti-chatter deadband (#1/#2),
/// fixed-slot working-memory blackboard (#13), online RLS surface estimator (#14),
/// and DWA-Lite slope/friction-adaptive velocity planner (#9/#10).
/// </summary>
public sealed class UniteAutonomyRuntime
{
    public const int BlackboardSize = 64;
    public const int SlotLastPushX = 0;
    public const int SlotLastPushY = 1;
    public const int SlotLastPushAge = 2;
    public const int SlotSlipStreak = 3;
    public const int SlotPeakThermalC = 4;
    public const int SlotEstFriction = 5;
    public const int SlotEstPayloadKg = 6;
    public const int SlotSlopeDeg = 7;

    private static readonly float[] YawOffsets = [-0.8f, -0.55f, -0.35f, -0.15f, 0.0f, 0.15f, 0.35f, 0.55f, 0.8f];

    public float[] Blackboard { get; } = new float[BlackboardSize];
    public bool FaultLatched { get; private set; }
    public float EstFriction { get; private set; } = 1.0f;
    public float EstPayloadKg { get; private set; }

    private readonly float[] _prevFiltered;
    private float _pFriction = 0.35f;
    private float _pPayload = 4.0f;
    private readonly float _nominalFriction;
    private readonly float _nominalMassKg;

    public UniteAutonomyRuntime(int actionDim = 28, float nominalFriction = 1.0f, float nominalMassKg = 25.0f)
    {
        _prevFiltered = new float[Math.Clamp(actionDim, 1, 64)];
        _nominalFriction = nominalFriction;
        _nominalMassKg = Math.Max(1.0f, nominalMassKg);
        Reset();
    }

    public void Reset()
    {
        Array.Clear(Blackboard);
        Array.Clear(_prevFiltered);
        Blackboard[SlotLastPushAge] = 99.0f;
        Blackboard[SlotPeakThermalC] = 25.0f;
        Blackboard[SlotEstFriction] = _nominalFriction;
        FaultLatched = false;
        EstFriction = _nominalFriction;
        _pFriction = 0.35f;
        EstPayloadKg = 0.0f;
        _pPayload = 4.0f;
    }

    /// <summary>#1 + #2: Thermal/BEMF pre-trip derating, zero-torque NaN latch, and quiet double-support deadband.</summary>
    public float FilterActions(
        ReadOnlySpan<float> raw,
        Span<float> output,
        float peakThermalC,
        bool isQuietDoubleSupport,
        float derateStartC = 65.0f,
        float shutdownC = 85.0f,
        float deadbandRad = 0.008f)
    {
        var n = Math.Min(Math.Min(raw.Length, output.Length), _prevFiltered.Length);
        Blackboard[SlotPeakThermalC] = peakThermalC;
        if (FaultLatched || peakThermalC >= shutdownC)
        {
            FaultLatched = true;
            output[..n].Clear();
            return 0.0f;
        }

        var scale = peakThermalC > derateStartC
            ? Math.Max(0.15f, 1.0f - (peakThermalC - derateStartC) / Math.Max(1.0f, shutdownC - derateStartC))
            : 1.0f;

        for (var i = 0; i < n; i++)
        {
            var v = raw[i];
            if (!float.IsFinite(v))
            {
                FaultLatched = true;
                output[..n].Clear();
                return 0.0f;
            }
            var scaled = v * scale;
            var prev = _prevFiltered[i];
            var next = isQuietDoubleSupport && Math.Abs(scaled - prev) < deadbandRad ? prev : scaled;
            output[i] = next;
            _prevFiltered[i] = next;
        }
        return scale;
    }

    /// <summary>#14: Online scalar RLS estimator for ground friction and stance payload shift.</summary>
    public (float EstFriction, float EstPayloadKg) UpdateSurfaceEstimate(
        float maxSlipMps,
        float totalVerticalGrfN,
        float rootVelZ,
        bool hasContact)
    {
        if (!hasContact)
            return (EstFriction, EstPayloadKg);

        var obsMu = maxSlipMps > 0.14f
            ? Math.Max(0.25f, 0.95f - maxSlipMps * 1.45f)
            : Math.Min(1.4f, EstFriction * 0.85f + _nominalFriction * 0.15f);
        const float forgetF = 0.94f;
        var kF = _pFriction / (forgetF + _pFriction + 0.15f);
        EstFriction = Math.Clamp(EstFriction + kF * (obsMu - EstFriction), 0.25f, 1.5f);
        _pFriction = Math.Max(0.02f, (1.0f - kF) * _pFriction / forgetF);

        if (Math.Abs(rootVelZ) < 0.12f && totalVerticalGrfN > 20.0f)
        {
            var obsPayload = totalVerticalGrfN / 9.81f - _nominalMassKg;
            const float forgetM = 0.96f;
            var kM = _pPayload / (forgetM + _pPayload + 2.5f);
            EstPayloadKg = Math.Clamp(EstPayloadKg + kM * (obsPayload - EstPayloadKg), -5.0f, 10.0f);
            _pPayload = Math.Max(0.1f, (1.0f - kM) * _pPayload / forgetM);
        }

        Blackboard[SlotEstFriction] = EstFriction;
        Blackboard[SlotEstPayloadKg] = EstPayloadKg;
        return (EstFriction, EstPayloadKg);
    }

    /// <summary>#9 + #10: Kinodynamic DWA-Lite 9-arc velocity planner with slope/friction adaptive speed governor.</summary>
    public (float Vx, float Vy, float Wz) PlanVelocity(
        float rootX,
        float rootY,
        float rootYaw,
        float targetX,
        float targetY,
        float slopeDeg = 0.0f,
        float horizonS = 0.6f)
    {
        Blackboard[SlotSlopeDeg] = slopeDeg;
        var dx = targetX - rootX;
        var dy = targetY - rootY;
        var dist = MathF.Sqrt(dx * dx + dy * dy);
        if (dist < 0.25f)
            return (0.0f, 0.0f, 0.0f);

        var frictionScale = EstFriction < 0.55f ? Math.Max(0.45f, EstFriction / 0.55f) : 1.0f;
        var slopeScale = slopeDeg > 2.0f ? Math.Max(0.55f, 1.0f - (slopeDeg - 2.0f) * 0.065f) : 1.0f;
        var envScale = Math.Min(frictionScale, slopeScale);
        var maxVx = 0.85f * envScale;
        var maxWz = 0.80f * envScale;
        var desiredYaw = MathF.Atan2(dy, dx);

        var bestScore = float.NegativeInfinity;
        var bestVx = 0.0f;
        var bestWz = 0.0f;

        foreach (var rawWz in YawOffsets)
        {
            var wz = Math.Clamp(rawWz * envScale, -maxWz, maxWz);
            var predYaw = rootYaw + wz * horizonS;
            var yawErr = desiredYaw - predYaw;
            while (yawErr > MathF.PI) yawErr -= 2.0f * MathF.PI;
            while (yawErr < -MathF.PI) yawErr += 2.0f * MathF.PI;

            var align = MathF.Cos(yawErr);
            var vx = Math.Min(maxVx, dist * 0.55f) * Math.Max(0.12f, align);
            var px = rootX + MathF.Cos(predYaw) * vx * horizonS;
            var py = rootY + MathF.Sin(predYaw) * vx * horizonS;
            var rdx = targetX - px;
            var rdy = targetY - py;
            var remDist = MathF.Sqrt(rdx * rdx + rdy * rdy);
            var score = (dist - remDist) * 2.2f + align * 0.6f - Math.Abs(wz) * 0.18f;
            if (score > bestScore)
            {
                bestScore = score;
                bestVx = vx;
                bestWz = wz;
            }
        }

        return (bestVx, 0.0f, bestWz);
    }
}
