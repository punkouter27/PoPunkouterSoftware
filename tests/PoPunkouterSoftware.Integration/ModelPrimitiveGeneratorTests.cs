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
    }
}
