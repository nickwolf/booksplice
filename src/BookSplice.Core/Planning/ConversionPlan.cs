using BookSplice.Core.Analysis;
using BookSplice.Core.Chapters;
using BookSplice.Core.Covers;
using BookSplice.Core.Metadata;
using BookSplice.Core.Naming;
using BookSplice.Core.Settings;

namespace BookSplice.Core.Planning;

public sealed record SpaceEstimate(long FinalBytes, long TemporaryBytes, long TotalRequiredBytes, long? AvailableBytes, long? MarginBytes, string? DestinationVolume = null, string? TemporaryVolume = null, long? DestinationRequiredBytes = null, long? TemporaryRequiredBytes = null, long? TemporaryAvailableBytes = null);
public sealed class ConversionPlan
{
  public ConversionPlan(IReadOnlyList<string> sourcePaths, BookMetadata metadata, CoverCandidate? cover, IReadOnlyList<ChapterEntry> chapters, QualityProfile qualityProfile, ValidationLevel validationLevel, CollisionPolicy collisionPolicy, string outputPath, AudioStrategy strategy, IEnumerable<string> strategyReasonCodes, SpaceEstimate space, int conversionJobs, string jobsReason, MetadataProfile metadataProfile, int sampleRate = 44100, int channels = 2, Guid? planId = null, IReadOnlyList<long?>? sourceDurationsMicroseconds = null, StreamCopyJoin? copyJoin = null)
  {
    CopyJoin = copyJoin;
    SourcePaths = Array.AsReadOnly(sourcePaths.ToArray()); Metadata = metadata; Cover = cover; Chapters = Array.AsReadOnly(chapters.ToArray()); QualityProfile = qualityProfile; ValidationLevel = validationLevel; CollisionPolicy = collisionPolicy; OutputPath = outputPath; Strategy = strategy; StrategyReasonCodes = Array.AsReadOnly(strategyReasonCodes.ToArray()); Space = space; ConversionJobs = conversionJobs; JobsReason = jobsReason; MetadataProfile = metadataProfile; SampleRate = sampleRate; Channels = channels; PlanId = planId ?? Guid.NewGuid();
    SourceDurationsMicroseconds = Array.AsReadOnly(sourceDurationsMicroseconds is not null && sourceDurationsMicroseconds.Count == SourcePaths.Count
      ? sourceDurationsMicroseconds.Select(duration => duration is > 0 ? duration : null).ToArray()
      : new long?[SourcePaths.Count]);
  }
  public IReadOnlyList<string> SourcePaths { get; }
  public IReadOnlyList<long?> SourceDurationsMicroseconds { get; }
  public StreamCopyJoin? CopyJoin { get; }
  public BookMetadata Metadata { get; }
  public CoverCandidate? Cover { get; }
  public IReadOnlyList<ChapterEntry> Chapters { get; }
  public QualityProfile QualityProfile { get; }
  public ValidationLevel ValidationLevel { get; }
  public CollisionPolicy CollisionPolicy { get; }
  public string OutputPath { get; }
  public AudioStrategy Strategy { get; }
  public IReadOnlyList<string> StrategyReasonCodes { get; }
  public SpaceEstimate Space { get; }
  public int ConversionJobs { get; }
  public string JobsReason { get; }
  public MetadataProfile MetadataProfile { get; }
  public string MetadataProfileId => MetadataProfile.Name;
  public Guid PlanId { get; }
  public int SampleRate { get; }
  public int Channels { get; }
  public string ChannelLayout => Channels == 1 ? "mono" : "stereo";
}

public sealed record ConversionPlanningResult(BookAnalysisStatus Status, ConversionPlan? Plan, IReadOnlyList<AnalysisDiagnostic> Diagnostics, SpaceEstimate? Space = null, AudioStrategy? Strategy = null, IReadOnlyList<string>? StrategyReasonCodes = null);
