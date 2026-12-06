using FluentAssertions;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

/// <summary>Unit tests for the pure .NET 10 UNITE edge-autonomy twin (<see cref="UniteAutonomyRuntime"/>).</summary>
public class UniteAutonomyRuntimeTests
{
    [Fact]
    public void UniteAutonomyRuntime_GovernorSurfaceEstimatorAndDwaPlanner()
    {
        Step.Run("ActuatorGovernor_DeratesOnHeat_SuppressesDeadband_AndLatchesNaN", () =>
        {
            var rt = new UniteAutonomyRuntime(actionDim: 4);
            Span<float> outBuf = stackalloc float[4];

            // Nominal pass-through
            var scale1 = rt.FilterActions([0.5f, -0.5f, 0.2f, 0.0f], outBuf, peakThermalC: 35f, isQuietDoubleSupport: false);
            scale1.Should().BeApproximately(1.0f, 1e-5f);
            outBuf[0].Should().BeApproximately(0.5f, 1e-5f);

            // Quiet double-support deadband suppresses micro-chatter (< 0.008 rad)
            rt.FilterActions([0.504f, -0.502f, 0.25f, 0.0f], outBuf, peakThermalC: 35f, isQuietDoubleSupport: true);
            outBuf[0].Should().BeApproximately(0.5f, 1e-5f);
            outBuf[2].Should().BeApproximately(0.25f, 1e-5f);

            // High motor temperature linearly derates output
            var derated = rt.FilterActions([1.0f, 1.0f, 1.0f, 1.0f], outBuf, peakThermalC: 75f, isQuietDoubleSupport: false);
            derated.Should().BeLessThan(0.6f).And.BeGreaterThan(0.4f);
            outBuf[0].Should().BeApproximately(derated, 1e-4f);

            // NaN input latches zero-torque safety fault
            var faultScale = rt.FilterActions([float.NaN, 1.0f, 1.0f, 1.0f], outBuf, peakThermalC: 35f, isQuietDoubleSupport: false);
            faultScale.Should().Be(0f);
            rt.FaultLatched.Should().BeTrue();
            outBuf[1].Should().Be(0f);
        });

        Step.Run("OnlineSurfaceEstimator_TracksSlipAndPayloadShift", () =>
        {
            var rt = new UniteAutonomyRuntime(nominalFriction: 1.0f, nominalMassKg: 25.0f);
            for (var i = 0; i < 15; i++)
                rt.UpdateSurfaceEstimate(maxSlipMps: 0.45f, totalVerticalGrfN: 28.0f * 9.81f, rootVelZ: 0.0f, hasContact: true);

            rt.EstFriction.Should().BeLessThan(0.55f);
            rt.EstPayloadKg.Should().BeGreaterThan(1.5f);
            rt.Blackboard[UniteAutonomyRuntime.SlotEstFriction].Should().Be(rt.EstFriction);
        });

        Step.Run("DwaPlanner_SteersTowardTarget_AndThrottlesOnSlipperySlope", () =>
        {
            var rt = new UniteAutonomyRuntime();
            var (vxNom, _, wzNom) = rt.PlanVelocity(0f, 0f, 0f, 3.0f, 2.0f, slopeDeg: 0f);
            vxNom.Should().BeGreaterThan(0.4f);
            wzNom.Should().BeGreaterThan(0.1f);

            // Low friction + 8 deg slope throttles planned speed
            for (var i = 0; i < 20; i++)
                rt.UpdateSurfaceEstimate(maxSlipMps: 0.50f, totalVerticalGrfN: 25.0f * 9.81f, rootVelZ: 0.0f, hasContact: true);
            var (vxSlip, _, _) = rt.PlanVelocity(0f, 0f, 0f, 3.0f, 2.0f, slopeDeg: 8f);
            vxSlip.Should().BeLessThan(vxNom);

            // Arrival deadzone returns zero velocity
            var (vxArr, vyArr, wzArr) = rt.PlanVelocity(0f, 0f, 0f, 0.1f, 0.0f);
            (vxArr, vyArr, wzArr).Should().Be((0f, 0f, 0f));
        });
    }
}
