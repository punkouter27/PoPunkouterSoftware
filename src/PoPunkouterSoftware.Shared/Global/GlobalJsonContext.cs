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
[JsonSerializable(typeof(GlobalSnapshotDto))]
[JsonSerializable(typeof(GlobalFleetDto))]
[JsonSerializable(typeof(GlobalRepoDto))]
[JsonSerializable(typeof(GlobalLessonsFileDto))]
[JsonSerializable(typeof(GlobalReadinessFileDto))]
[JsonSerializable(typeof(GlobalVaultGoldFileDto))]
[JsonSerializable(typeof(GlobalTrainJobsFileDto))]
[JsonSerializable(typeof(GlobalQueueDto))]
[JsonSerializable(typeof(GlobalBrainsDto))]
[JsonSerializable(typeof(UniteBehaviourListDto))]
[JsonSerializable(typeof(UniteBehaviourDto))]
[JsonSerializable(typeof(UniteBehaviourEditRequest))]
[JsonSerializable(typeof(UniteBehaviourDetailDto))]
[JsonSerializable(typeof(UniteSkillDto))]
[JsonSerializable(typeof(UniteSkillCommandDto))]
[JsonSerializable(typeof(GeneratedSkillSummaryDto))]
[JsonSerializable(typeof(GenerateSkillRequest))]
[JsonSerializable(typeof(GenerateSkillResponse))]
[JsonSerializable(typeof(BehaviourTrainRequest))]
[JsonSerializable(typeof(TrainingRunRegisterRequest))]
[JsonSerializable(typeof(TrainingRunAdoptResultDto))]
[JsonSerializable(typeof(BehaviourCandidateDto))]
[JsonSerializable(typeof(BehaviourVersionDto))]
[JsonSerializable(typeof(BehaviourCompleteRequest))]
[JsonSerializable(typeof(BehaviourExportRequest))]
[JsonSerializable(typeof(BehaviourProgressDto))]
[JsonSerializable(typeof(BehaviourImproveRequest))]
[JsonSerializable(typeof(BehaviourResultsDto))]
[JsonSerializable(typeof(BrainExportRequest))]
[JsonSerializable(typeof(GlobalAdoptionDto))]
[JsonSerializable(typeof(GlobalHomeDto))]
[JsonSerializable(typeof(GlobalBenchmarkRunDto))]
[JsonSerializable(typeof(GlobalStandardsDto))]
[JsonSerializable(typeof(LocalHelperRequest))]
[JsonSerializable(typeof(LocalHelperResult))]
[JsonSerializable(typeof(Dictionary<string, GlobalRlRepoFactDto>))]
[JsonSerializable(typeof(GlobalTimelineEntryDto))]
[JsonSerializable(typeof(GlobalRlTimelineEntryDto))]
[JsonSerializable(typeof(GlobalUniteDto))]
[JsonSerializable(typeof(GlobalSpeedDto))]
[JsonSerializable(typeof(ModelImportStatusDto))]
[JsonSerializable(typeof(ModelImportJobDto))]
[JsonSerializable(typeof(GlobalHostCapabilitiesDto))]
[JsonSerializable(typeof(GlobalUniteGalleryDto))]
[JsonSerializable(typeof(GlobalRunReportsDto))]
[JsonSerializable(typeof(GlobalSummaryDto))]
[JsonSerializable(typeof(GlobalVaultDto))]
[JsonSerializable(typeof(GlobalQueuePlanDto))]
[JsonSerializable(typeof(GlobalVaultGoldLocalDto))]
[JsonSerializable(typeof(GlobalReadinessDto))]
[JsonSerializable(typeof(GlobalBriefingDto))]
[JsonSerializable(typeof(GlobalLessonSourceDto))]
[JsonSerializable(typeof(GlobalBriefingBrainDto))]
[JsonSerializable(typeof(GlobalRlDto))]
[JsonSerializable(typeof(LocalTrainRequest))]
[JsonSerializable(typeof(CloudTrainRequest))]
[JsonSerializable(typeof(TrainActionResponse))]
[JsonSerializable(typeof(TrainingMonitorDto))]
[JsonSerializable(typeof(LocalTrainingStateDto))]
public sealed partial class GlobalJsonContext : JsonSerializerContext;
