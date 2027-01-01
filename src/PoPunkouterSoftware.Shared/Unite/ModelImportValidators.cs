using FluentValidation;

namespace PoPunkouterSoftware.Shared;

public sealed class ModelPrimitiveRequestValidator : AbstractValidator<ModelPrimitiveRequest>
{
    public ModelPrimitiveRequestValidator()
    {
        RuleFor(x => x.Id)
            .Must(ModelPrimitives.IsValidModelId)
            .WithMessage("Use a short lowercase id like worm3 or wood_chair: letters, digits or _, starting with a letter.");
        RuleFor(x => x.Kind)
            .Must(k => ModelPrimitives.Kinds.Contains(k))
            .WithMessage("Choose a valid preset: humanoid, worm, spider, chair, or cabinet.");
        When(x => x.Kind == ModelPrimitives.Worm, () =>
            RuleFor(x => x.Segments)
                .InclusiveBetween(ModelPrimitives.MinSegments, ModelPrimitives.MaxSegments)
                .WithMessage($"A worm has {ModelPrimitives.MinSegments} to {ModelPrimitives.MaxSegments} segments."));
        When(x => x.Kind == ModelPrimitives.Spider, () =>
            RuleFor(x => x.Legs)
                .Must(l => ModelPrimitives.SpiderLegCounts.Contains(l))
                .WithMessage("A spider has 4, 6, or 8 legs."));
        When(x => x.Kind == ModelPrimitives.Cabinet, () =>
            RuleFor(x => x.Doors)
                .Must(d => ModelPrimitives.CabinetDoorCounts.Contains(d))
                .WithMessage("A cabinet has 1 or 2 doors."));
    }
}

public sealed class ModelGenerateRequestValidator : AbstractValidator<ModelGenerateRequest>
{
    public ModelGenerateRequestValidator()
    {
        RuleFor(x => x.Prompt)
            .Must(p => !string.IsNullOrWhiteSpace(p) && p.Trim().Length is >= 3 and <= 1500)
            .WithMessage("Describe the creature or object in 3 to 1500 characters.");
        RuleFor(x => x.Category)
            .Must(c => ModelPrimitives.Categories.Contains(c))
            .WithMessage("Category must be auto, creature, or object.");
        RuleFor(x => x.Kind)
            .Must(k => ModelPrimitives.ContractKinds.Contains(k))
            .WithMessage("Archetype must be auto, free, worm, arachnid, quadruped, wheeled, or humanoid.");
        When(x => !string.IsNullOrWhiteSpace(x.Id), () =>
            RuleFor(x => x.Id)
                .Must(ModelPrimitives.IsValidModelId)
                .WithMessage("Model id must be lowercase letters, digits or _, starting with a letter (2–32 chars)."));
        When(x => !string.IsNullOrWhiteSpace(x.Feedback), () =>
            RuleFor(x => x.Feedback)
                .MaximumLength(1000)
                .WithMessage("Refinement feedback must be 1000 characters or fewer."));
        When(x => !string.IsNullOrEmpty(x.PreviousMjcf), () =>
            RuleFor(x => x.PreviousMjcf)
                .MaximumLength(ModelPrimitives.MaxMjcfBytes)
                .WithMessage($"Previous MJCF must be under {ModelPrimitives.MaxMjcfBytes} characters."));
    }
}

public sealed class ModelPreviewMjcfRequestValidator : AbstractValidator<ModelPreviewMjcfRequest>
{
    public ModelPreviewMjcfRequestValidator()
    {
        RuleFor(x => x.Mjcf)
            .Must(xml => !string.IsNullOrWhiteSpace(xml) && xml.Length <= ModelPrimitives.MaxMjcfBytes)
            .WithMessage($"Provide valid MJCF XML (up to {ModelPrimitives.MaxMjcfBytes} characters).");
        RuleFor(x => x.Kind)
            .Must(k => ModelPrimitives.SaveContractKinds.Contains(k))
            .WithMessage("Kind must be free, worm, arachnid, quadruped, wheeled, or humanoid.");
        RuleFor(x => x.Category)
            .Must(c => ModelPrimitives.Categories.Contains(c))
            .WithMessage("Category must be auto, creature, or object.");
    }
}

public sealed class ModelPreviewPresetRequestValidator : AbstractValidator<ModelPreviewPresetRequest>
{
    public ModelPreviewPresetRequestValidator()
    {
        RuleFor(x => x.Kind)
            .Must(k => ModelPrimitives.Kinds.Contains(k))
            .WithMessage("Choose a valid preset: humanoid, worm, spider, chair, or cabinet.");
        When(x => x.Kind == ModelPrimitives.Worm, () =>
            RuleFor(x => x.Segments)
                .InclusiveBetween(ModelPrimitives.MinSegments, ModelPrimitives.MaxSegments)
                .WithMessage($"A worm has {ModelPrimitives.MinSegments} to {ModelPrimitives.MaxSegments} segments."));
        When(x => x.Kind == ModelPrimitives.Spider, () =>
            RuleFor(x => x.Legs)
                .Must(l => ModelPrimitives.SpiderLegCounts.Contains(l))
                .WithMessage("A spider has 4, 6, or 8 legs."));
        When(x => x.Kind == ModelPrimitives.Cabinet, () =>
            RuleFor(x => x.Doors)
                .Must(d => ModelPrimitives.CabinetDoorCounts.Contains(d))
                .WithMessage("A cabinet has 1 or 2 doors."));
    }
}

public sealed class ModelCustomCreateRequestValidator : AbstractValidator<ModelCustomCreateRequest>
{
    public ModelCustomCreateRequestValidator()
    {
        RuleFor(x => x.Id)
            .Must(ModelPrimitives.IsValidModelId)
            .WithMessage("Use a short lowercase id like spider8 or oak_chair: letters, digits or _, starting with a letter.");
        RuleFor(x => x.Kind)
            .Must(k => ModelPrimitives.SaveContractKinds.Contains(k))
            .WithMessage("Kind must be free, worm, arachnid, quadruped, wheeled, or humanoid.");
        RuleFor(x => x.Category)
            .Must(c => ModelPrimitives.Categories.Contains(c))
            .WithMessage("Category must be auto, creature, or object.");
        RuleFor(x => x.Mjcf)
            .Must(xml => !string.IsNullOrWhiteSpace(xml) && xml.Length <= ModelPrimitives.MaxMjcfBytes)
            .WithMessage($"Provide valid MJCF XML (up to {ModelPrimitives.MaxMjcfBytes} characters).");
        When(x => !string.IsNullOrWhiteSpace(x.Description), () =>
            RuleFor(x => x.Description)
                .MaximumLength(1500)
                .WithMessage("Description must be 1500 characters or fewer."));
    }
}
