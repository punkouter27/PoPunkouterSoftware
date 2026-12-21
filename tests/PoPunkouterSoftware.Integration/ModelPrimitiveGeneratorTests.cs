using PoPunkouterSoftware.Api;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Integration;

public sealed class ModelPrimitiveGeneratorTests
{
    [Fact]
    public void BuildUserPrompt_DefaultsHouseholdItemsToMotorizedJoints()
    {
        var autoPrompt = ModelPrimitiveGenerator.BuildUserPrompt(new ModelGenerateRequest
        {
            Prompt = "A wooden armchair with cushioned seat",
        });
        autoPrompt.Should().Contain("motorized 1-DoF hinge/slide joints")
            .And.Contain("move around");

        var actuatedPrompt = ModelPrimitiveGenerator.BuildUserPrompt(new ModelGenerateRequest
        {
            Prompt = "A wooden table",
            Actuated = true,
        });
        actuatedPrompt.Should().Contain("matching <actuator><position");

        var rigidPrompt = ModelPrimitiveGenerator.BuildUserPrompt(new ModelGenerateRequest
        {
            Prompt = "A static crate",
            Actuated = false,
        });
        rigidPrompt.Should().Contain("0 internal joints");
    }

    [Fact]
    public void ValidateGeneratedMotion_RequiresJointsAndActuatorsForHouseholdItemsUnlessExplicitlyRigid()
    {
        var armchair = new ModelGenerateRequest { Prompt = "A cozy wooden armchair" };
        var rigidPreview = new ModelGeneratePreviewDto { Ok = true, Category = "object", Joints = 0, Actuators = 0 };
        var unactuatedPreview = new ModelGeneratePreviewDto { Ok = true, Category = "object", Joints = 8, Actuators = 4 };
        var jointedPreview = new ModelGeneratePreviewDto { Ok = true, Category = "object", Joints = 8, Actuators = 8 };

        ModelPrimitiveGenerator.ValidateGeneratedMotion(armchair, rigidPreview)
            .Should().NotBeNull("default household items must have joints so they can move around");
        ModelPrimitiveGenerator.ValidateGeneratedMotion(armchair, unactuatedPreview)
            .Should().NotBeNull("every internal joint needs a matching actuator");
        ModelPrimitiveGenerator.ValidateGeneratedMotion(armchair, jointedPreview)
            .Should().BeNull();

        ModelPrimitiveGenerator.ValidateGeneratedMotion(
                new ModelGenerateRequest { Prompt = "A wooden armchair", Actuated = false }, rigidPreview)
            .Should().BeNull("explicitly rigid mode allows 0 joints");

        ModelPrimitiveGenerator.ValidateGeneratedMotion(
                new ModelGenerateRequest { Prompt = "A rigid prop wooden crate with 0 joints" }, rigidPreview)
            .Should().BeNull("an explicit rigid prompt allows 0 joints");

        ModelPrimitiveGenerator.IsExplicitlyRigidPrompt("A sturdy wooden armchair with a rigid backrest and movable legs")
            .Should().BeFalse();
        ModelPrimitiveGenerator.IsExplicitlyRigidPrompt("A static prop chair with no joints")
            .Should().BeTrue();
        ModelPrimitives.ChairMotors.Should().Be(8);

        // Non-blocking morphology warnings for under-actuated worms, low-actuator quadrupeds, extreme mass, and empty geoms.
        var wormWarn = ModelPrimitiveGenerator.AnalyzeMorphologyWarnings(
            new ModelGenerateRequest { Prompt = "A tiny worm" },
            new ModelGeneratePreviewDto { Ok = true, Kind = "worm", Bodies = 4, Actuators = 2, MassKg = 0.01 });
        wormWarn.Should().Contain(w => w.Contains("Worm has only 2 actuator(s)"))
            .And.Contain(w => w.Contains("very low"))
            .And.Contain(w => w.Contains("No primitive geoms"));

        var quadWarn = ModelPrimitiveGenerator.AnalyzeMorphologyWarnings(
            null,
            new ModelGeneratePreviewDto { Ok = true, Kind = "quadruped", Bodies = 5, Actuators = 4, MassKg = 250, Geoms = [new()] });
        quadWarn.Should().Contain(w => w.Contains("quadruped has only 4 actuator(s)"))
            .And.Contain(w => w.Contains("very high"));
    }
}
