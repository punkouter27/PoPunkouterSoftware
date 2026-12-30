using System.Text.Json.Serialization;

namespace PoPunkouterSoftware.Shared;

/// <summary>
/// Source-generated serializer context for the GLOBAL snapshot the crawler writes and the
/// API serves. Used by the host (reading <c>App_Data/global/*.json</c>) and by the WASM
/// client (reading <c>/api/global/*</c>), so neither side depends on runtime reflection —
/// the Release build is trimmed.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(GlobalFleetDto))]
[JsonSerializable(typeof(GlobalBrainsDto))]
[JsonSerializable(typeof(UniteBehaviourListDto))]
[JsonSerializable(typeof(UniteBehaviourDto))]
[JsonSerializable(typeof(UniteBehaviourEditRequest))]
[JsonSerializable(typeof(UniteBehaviourDetailDto))]
[JsonSerializable(typeof(GeneratedSkillSummaryDto))]
[JsonSerializable(typeof(GenerateSkillRequest))]
[JsonSerializable(typeof(UpdateSkillCodeRequest))]
[JsonSerializable(typeof(GenerateSkillResponse))]
[JsonSerializable(typeof(BehaviourTrainRequest))]
[JsonSerializable(typeof(BehaviourCandidateDto))]
[JsonSerializable(typeof(BehaviourVersionDto))]
[JsonSerializable(typeof(BehaviourCompleteRequest))]
[JsonSerializable(typeof(BehaviourExportRequest))]
[JsonSerializable(typeof(BehaviourProgressDto))]
[JsonSerializable(typeof(BehaviourImproveRequest))]
[JsonSerializable(typeof(BehaviourResultsDto))]
[JsonSerializable(typeof(TrainingMetricDetailsDto))]
[JsonSerializable(typeof(TrainingRewardTermDto))]
[JsonSerializable(typeof(BrainExportRequest))]
[JsonSerializable(typeof(ModelPackExportRequest))]
[JsonSerializable(typeof(ModelPackExportJobDto))]
[JsonSerializable(typeof(BrainAcceptanceDto))]
[JsonSerializable(typeof(GlobalUniteDto))]
[JsonSerializable(typeof(UniteInventoryDto))]
[JsonSerializable(typeof(UniteHistoryDto))]
[JsonSerializable(typeof(UniteRunReportListDto))]
[JsonSerializable(typeof(UniteRunReportItemDto))]
[JsonSerializable(typeof(GlobalSpeedDto))]
[JsonSerializable(typeof(FactoryStatusDto))]
[JsonSerializable(typeof(CloudCreditsDto))]
[JsonSerializable(typeof(CloudCreditItemDto))]
[JsonSerializable(typeof(FactoryPrioritiesRequest))]
[JsonSerializable(typeof(FactoryBatchRequest))]
[JsonSerializable(typeof(FactoryRestartRequest))]
[JsonSerializable(typeof(FactoryPauseRequest))]
[JsonSerializable(typeof(FactoryAnswerRequest))]
[JsonSerializable(typeof(FactoryAddRequestDto))]
[JsonSerializable(typeof(FactoryDevicesRequest))]
[JsonSerializable(typeof(ComputeBackendStatusDto))]
[JsonSerializable(typeof(ModelImportStatusDto))]
[JsonSerializable(typeof(ModelImportJobDto))]
[JsonSerializable(typeof(UniteMeshOverlayRecord))]
[JsonSerializable(typeof(MeshSyncResultDto))]
[JsonSerializable(typeof(ModelPrimitiveRequest))]
[JsonSerializable(typeof(ModelGenerateRequest))]
[JsonSerializable(typeof(ModelPreviewMjcfRequest))]
[JsonSerializable(typeof(ModelPreviewPresetRequest))]
[JsonSerializable(typeof(ModelCustomCreateRequest))]
[JsonSerializable(typeof(ModelGeneratePreviewDto))]
[JsonSerializable(typeof(WipeAllRequest))]
[JsonSerializable(typeof(TrainingDeleteResultDto))]
[JsonSerializable(typeof(GlobalHostCapabilitiesDto))]
[JsonSerializable(typeof(GlobalUniteGalleryDto))]
[JsonSerializable(typeof(GlobalRlDto))]
[JsonSerializable(typeof(TrainActionResponse))]
[JsonSerializable(typeof(PlaygroundManifestDto))]
[JsonSerializable(typeof(PlaygroundSyncResponseDto))]
public sealed partial class GlobalJsonContext : JsonSerializerContext;
