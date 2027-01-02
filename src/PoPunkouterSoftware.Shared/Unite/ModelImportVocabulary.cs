using System.Text.RegularExpressions;

namespace PoPunkouterSoftware.Shared;

/// <summary>Built-in non-skinned primitive presets and their limits (mirrors <c>unite_primitive.py</c>).</summary>
public static class ModelPrimitives
{
    public const string Humanoid = "humanoid";
    public const string Worm = "worm";
    public const string Spider = "spider";
    public const string Chair = "chair";
    public const string Cabinet = "cabinet";

    public const int MinSegments = 2;
    public const int MaxSegments = 7;
    public const int DefaultSegments = 3;

    public const int DefaultLegs = 8;
    public static readonly int[] SpiderLegCounts = [4, 6, 8];

    public const int DefaultDoors = 2;
    public static readonly int[] CabinetDoorCounts = [1, 2];

    public const int MaxMjcfBytes = 65536;

    public static readonly string[] Kinds = [Humanoid, Worm, Spider, Chair, Cabinet];
    public static readonly string[] ContractKinds = ["auto", "free", "worm", "arachnid", "quadruped", "wheeled", "humanoid"];
    public static readonly string[] SaveContractKinds = ["free", "worm", "arachnid", "quadruped", "wheeled", "humanoid"];
    public static readonly string[] Categories = ["auto", "creature", "object"];

    /// <summary>Each worm segment behind the head has a pitch and a yaw motor.</summary>
    public static int Motors(int segments) => 2 * (segments - 1);

    /// <summary>Each spider leg has coxa, femur and tibia motors.</summary>
    public static int SpiderMotors(int legs) => 3 * legs;

    /// <summary>A bipedal humanoid preset has 20 articulated torso, head, arm, leg, and 2-axis ankle motors.</summary>
    public const int HumanoidMotors = 20;

    /// <summary>A jointed chair has hip and knee pitch motors on each of its 4 legs.</summary>
    public const int ChairMotors = 8;

    /// <summary>Checks the UNITE model id rule (lowercase letters, digits or _, starting with a letter, 2–32 chars; matches the 3D live player and cloud store).</summary>
    public static bool IsValidModelId(string? id) =>
        BehaviourIds.IsValid(id) && id!.Length is >= 2 and <= 32 && !id.Contains('-');
}

/// <summary>The UNITE pipeline an uploaded mesh goes through, in order.</summary>
public static class ModelImportSteps
{
    public const string Upload = "upload";
    public const string Convert = "convert";
    public const string Physics = "physics";
    public const string Skin = "skin";
    public const string Checks = "checks";
    public const string Catalogue = "catalogue";

    public static readonly string[] All = [Upload, Convert, Physics, Skin, Checks, Catalogue];

    /// <summary>A creature or object made from code has nothing to upload, convert or skin.</summary>
    public static readonly string[] Primitive = [Physics, Checks, Catalogue];

    /// <summary>An AI/custom MuJoCo rig paired with a headless-Blender skinned mesh (<c>skin.glb</c>).</summary>
    public static readonly string[] CustomSkinned = [Physics, Skin, Checks, Catalogue];

    /// <summary>Progressive headless-Blender mesh detailing on an existing UNITE model.</summary>
    public static readonly string[] RefineMesh = [Skin, Checks, Catalogue];

    /// <summary>The label for a step of a job; a model made from code names its steps without a mesh.</summary>
    public static string Label(string step, bool primitive) => primitive
        ? step switch
        {
            Physics => "Build the bodies, joints and motors",
            Checks => "UNITE checks",
            _ => Label(step),
        }
        : Label(step);

    public static string Label(string step) => step switch
    {
        Upload => "Upload the mesh",
        Convert => "Read the rig (FBX → glTF)",
        Physics => "Work out bodies, joints, masses and roles",
        Skin => "Bind the mesh as the model's skin",
        Checks => "UNITE checks (model and skin)",
        Catalogue => "Add it to the model list",
        _ => step,
    };
}

public static class ModelImportStates
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";

    public static readonly string[] All = [Pending, Running, Done, Failed];
}

/// <summary>The form fields that come with the uploaded file (multipart).</summary>
public static class ModelImportFields
{
    public const string File = "file";
    public const string Id = "id";
    public const string HeightM = "heightM";
    public const string MassKg = "massKg";
    public const string Convention = "convention";
    public const string Forward = "forward";
    public const string Force = "force";
    public const string NeutralPose = "neutralPose";

    /// <summary>"true": the factory trains the new model to stand, then walk (PC only).</summary>
    public const string Train = "train";

    /// <summary>The factory request this mesh answers (PC only).</summary>
    public const string Request = "request";

    /// <summary>auto, mixamo, ue5 or generic (unite_import.py --convention).</summary>
    public static readonly string[] Conventions = ["auto", "mixamo", "ue5", "generic"];

    /// <summary>auto or explicit glTF facing axis (unite_import.py --forward).</summary>
    public static readonly string[] Forwards = ["auto", "+x", "-x", "+y", "-y", "+z", "-z"];

    public static readonly string[] Extensions = [".glb", ".fbx"];

    /// <summary>A mesh with its textures; unpacked on the PC only.</summary>
    public const string Zip = ".zip";
}

/// <summary>Names for an uploaded mesh.</summary>
public static partial class ModelImportNames
{
    [GeneratedRegex(@"\b(non)?rigged\b|\baccurig\b|\bunreal\b|\bblender\b|\bmixamo\b|\bue5\b|\bcc\d?\b|\d{2,3}\s*cm\b", RegexOptions.IgnoreCase)]
    private static partial Regex ToolWords();

    /// <summary>"RIGGED_ACCURIG_Grandma_163cm.fbx" → "grandma": no tool words or height, letters/digits/_ only, starting with a letter.</summary>
    public static string SuggestId(string fileName)
    {
        var stem = ToolWords().Replace(Path.GetFileNameWithoutExtension(fileName).Replace('_', ' '), " ").ToLowerInvariant();
        var chars = stem.Select(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) ? c : '_').ToArray();
        var id = new string(chars).Trim('_');
        while (id.Contains("__", StringComparison.Ordinal))
            id = id.Replace("__", "_", StringComparison.Ordinal);
        id = id.TrimStart('0', '1', '2', '3', '4', '5', '6', '7', '8', '9', '_');
        return id.Length > BehaviourIds.MaxLength ? id[..BehaviourIds.MaxLength] : id;
    }
}
