using BookSplice.Core.Analysis;
using BookSplice.Core.Chapters;
using BookSplice.Core.Metadata;
using BookSplice.Core.Naming;

namespace BookSplice.Core.Planning;

public interface IStorageSpaceProvider { long? GetAvailableBytes(string destinationDirectory); }
public interface IConversionPlanner { Task<ConversionPlanningResult> CreateAsync(BookAnalysis analysis, ConversionOptions options, CancellationToken cancellationToken); }

public sealed class ConversionPlanner : IConversionPlanner
{
  /// <summary>Encodes run at once inside one book when the setting is Automatic (null).</summary>
  public const int AutomaticConversionJobs = 6;

  public const int FilterConcatMaximumFiles = 32;
  public const decimal ContainerAndMetadataOverhead = 1.03m;
  public const decimal SafetyMargin = 1.10m;
  private readonly OutputNamePlanner _outputNames;
  private readonly IStorageSpaceProvider _storage;
  private readonly MetadataProfileCatalog _profiles;
  private readonly string? _temporaryDirectory;
  public ConversionPlanner(OutputNamePlanner outputNames, IStorageSpaceProvider storage, MetadataProfileCatalog? profiles = null, string? temporaryDirectory = null) => (_outputNames, _storage, _profiles, _temporaryDirectory) = (outputNames, storage, profiles ?? MetadataProfileCatalog.BuiltIn, string.IsNullOrWhiteSpace(temporaryDirectory) ? null : temporaryDirectory);

  public Task<ConversionPlanningResult> CreateAsync(BookAnalysis analysis, ConversionOptions options, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(analysis); ArgumentNullException.ThrowIfNull(options); cancellationToken.ThrowIfCancellationRequested();
    if (analysis.Status != BookAnalysisStatus.Ready) return Task.FromResult(new ConversionPlanningResult(analysis.Status, null, analysis.Diagnostics));
    var diagnostics = new List<AnalysisDiagnostic>();
    var metadata = ApplyEdits(analysis.BookMetadata, options.MetadataEdits);
    if (string.IsNullOrWhiteSpace(options.DestinationDirectory) || !Directory.Exists(options.DestinationDirectory)) return Task.FromResult(new ConversionPlanningResult(BookAnalysisStatus.Invalid, null, [new("planning.destination-unavailable", AnalysisDiagnosticSeverity.Error, "The destination directory is unavailable.")]));
    if (!OutputPathTemplate.TryParse(options.Settings.OutputTemplate, out var template, out var templateError)) return Task.FromResult(new ConversionPlanningResult(BookAnalysisStatus.Invalid, null, [new("planning.output-template-invalid", AnalysisDiagnosticSeverity.Error, templateError!)]));
    var outputPlan = _outputNames.Plan(options.DestinationDirectory, template!, OutputValues(analysis, metadata), analysis.SourceRootName, options.CollisionPolicy, queuedOutputPaths: options.QueuedOutputPaths);
    var output = outputPlan.Path;
    diagnostics.AddRange(outputPlan.Notes);
    var eligibility = StreamCopyEligibility.Evaluate(analysis.OrderedFiles, options.Settings.ChannelPolicy);
    var strategy = eligibility.IsEligible ? AudioStrategy.AacStreamCopy : analysis.OrderedFiles.Count == 1 ? AudioStrategy.DirectTranscode : analysis.OrderedFiles.Count <= FilterConcatMaximumFiles ? AudioStrategy.FilterConcatTranscode : AudioStrategy.SegmentedTranscode;
    var reasons = eligibility.IsEligible ? Array.Empty<string>() : eligibility.ReasonCodes.Concat(strategy == AudioStrategy.SegmentedTranscode ? ["strategy.filter-concat-file-limit"] : []).ToArray();
    SpaceEstimate space;
    try { space = Estimate(analysis, options.QualityProfile, strategy, options.DestinationDirectory); }
    catch (OverflowException) { return Task.FromResult(new ConversionPlanningResult(BookAnalysisStatus.Invalid, null, [new("space.overflow", AnalysisDiagnosticSeverity.Error, "Space requirements exceed the supported range.")])); }
    catch (SizeEvidenceException) { return Task.FromResult(new ConversionPlanningResult(BookAnalysisStatus.Invalid, null, [new("space.size-evidence-missing", AnalysisDiagnosticSeverity.Error, "Copy size evidence is unavailable or invalid.")])); }
    ConversionPlanningResult Refuse(string code, string message) => new(BookAnalysisStatus.Invalid, null, [new(code, AnalysisDiagnosticSeverity.Error, message)], space, strategy, reasons);
    var destinationRequired = space.DestinationRequiredBytes ?? space.TotalRequiredBytes;
    if (space.AvailableBytes is null) return Task.FromResult(Refuse("planning.destination-space-unavailable", "Destination free space could not be read."));
    if (space.AvailableBytes < destinationRequired) return Task.FromResult(Refuse("planning.insufficient-space", "The destination does not have enough available space."));
    if (space.TemporaryVolume is not null)
    {
      if (space.TemporaryAvailableBytes is null) return Task.FromResult(Refuse("planning.temporary-space-unavailable", "Free space for temporary files could not be read."));
      if (space.TemporaryAvailableBytes < space.TemporaryRequiredBytes) return Task.FromResult(Refuse("planning.insufficient-temporary-space", "The temporary file location does not have enough available space."));
    }
    var cover = string.IsNullOrWhiteSpace(options.SelectedCoverHash) ? analysis.Cover.Selected : analysis.Cover.Candidates.SingleOrDefault(c => string.Equals(c.ContentHash, options.SelectedCoverHash, StringComparison.OrdinalIgnoreCase));
    if (options.OmitCover) cover = null;
    var format = SelectAudioFormat(analysis, options.Settings.ChannelPolicy, strategy);
    IReadOnlyList<ChapterEntry> chapters;
    if (options.ChapterMarks is { } marks)
    {
      var validation = ChapterMarks.Validate(marks, analysis.Chapters.TotalDurationMicroseconds);
      if (!validation.IsValid || analysis.Chapters.Entries.Count == 0)
        return Task.FromResult(new ConversionPlanningResult(BookAnalysisStatus.Invalid, null, [new("planning.chapter-marks-invalid", AnalysisDiagnosticSeverity.Error, validation.IsValid ? "Chapter marks need chapters to be enabled." : $"The chapter edits are not valid: {validation.Problems[0].Message}.")], space, strategy, reasons));
      chapters = ChapterMarks.ToEntries(marks, analysis.Chapters);
    }
    else chapters = analysis.Chapters.Entries.Select(chapter => options.ChapterTitles.TryGetValue(chapter.SourceRelativePath, out var title)
      ? chapter with { Title = string.IsNullOrWhiteSpace(title) ? chapter.Title : title.Trim() } : chapter).ToArray();
    StreamCopyJoin? copyJoin = null;
    if (strategy == AudioStrategy.AacStreamCopy && analysis.OrderedFiles.Count > 1)
    {
      copyJoin = StreamCopyJoin.Create(analysis.OrderedFiles.Select(file => file.ProbeResult.AudioStreams[0].PacketTiming!).ToArray());
      if (analysis.Chapters.Entries.Count > 0) chapters = copyJoin.MapChapters(chapters, analysis.Chapters.Entries.Select(entry => entry.StartMicroseconds).ToArray(), format.SampleRate);
    }
    chapters = LongChapterSplitter.Split(chapters, format.SampleRate);
    var jobs = options.Settings.ConversionJobs ?? AutomaticConversionJobs;
    var metadataProfile = _profiles.Find(options.Settings.MetadataProfileId);
    if (metadataProfile is null) return Task.FromResult(new ConversionPlanningResult(BookAnalysisStatus.Invalid, null, [new("planning.metadata-profile-unknown", AnalysisDiagnosticSeverity.Error, "The selected metadata profile is unavailable.")]));
    var plan = new ConversionPlan(analysis.OrderedFiles.Select(file => file.FullPath).ToArray(), metadata, cover, chapters, options.QualityProfile, options.Settings.ValidationLevel, options.CollisionPolicy, output, strategy, reasons, space, jobs, options.Settings.ConversionJobs is null ? "benchmark-host-automatic-6" : "explicit-setting", metadataProfile, format.SampleRate, format.Channels, sourceDurationsMicroseconds: analysis.OrderedFiles.Select(SourceDurationEvidence.ReadMicroseconds).ToArray(), copyJoin: copyJoin);
    return Task.FromResult(new ConversionPlanningResult(BookAnalysisStatus.Ready, plan, diagnostics, space, strategy, reasons));
  }

  // The output path a book would get, or null when it cannot be planned. Reads no media, so a queue can ask it for every book.
  public static OutputPathPlan? PlanOutputPath(OutputNamePlanner outputNames, BookAnalysis analysis, ConversionOptions options)
  {
    ArgumentNullException.ThrowIfNull(outputNames); ArgumentNullException.ThrowIfNull(analysis); ArgumentNullException.ThrowIfNull(options);
    if (analysis.Status != BookAnalysisStatus.Ready || string.IsNullOrWhiteSpace(options.DestinationDirectory) || !Directory.Exists(options.DestinationDirectory)) return null;
    if (!OutputPathTemplate.TryParse(options.Settings.OutputTemplate, out var template, out _)) return null;
    var metadata = ApplyEdits(analysis.BookMetadata, options.MetadataEdits);
    return outputNames.Plan(options.DestinationDirectory, template!, OutputValues(analysis, metadata), analysis.SourceRootName, options.CollisionPolicy, queuedOutputPaths: options.QueuedOutputPaths);
  }

  private static OutputTemplateValues OutputValues(BookAnalysis analysis, BookMetadata metadata)
  {
    var title = metadata.Get(SemanticField.BookTitle).Value;
    if (string.IsNullOrWhiteSpace(title)) title = analysis.SourceRootName;
    return new OutputTemplateValues(title, FieldValue(metadata, SemanticField.Author), FieldValue(metadata, SemanticField.Series), FieldValue(metadata, SemanticField.SeriesPart), FieldValue(metadata, SemanticField.Narrator), FieldValue(metadata, SemanticField.Year));
  }

  private static string? FieldValue(BookMetadata metadata, SemanticField field) => metadata.Get(field).Value;

  private static BookMetadata ApplyEdits(BookMetadata source, IReadOnlyDictionary<SemanticField, MetadataEdit> edits)
  {
    var fields = source.Fields.ToDictionary(pair => pair.Key, pair => pair.Value);
    foreach (var (field, edit) in edits.Where(pair => pair.Value.IsSet)) fields[field] = edit.Value is null ? AggregatedValue.Missing(field) : new AggregatedValue(field, AggregationState.Consistent, edit.Value, []);
    return new BookMetadata(fields, new Dictionary<string, string>(source.PreservedTags, StringComparer.OrdinalIgnoreCase), source.InputKeys.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value.ToArray()));
  }
  private static (int SampleRate, int Channels) SelectAudioFormat(BookAnalysis analysis, ChannelPolicy channelPolicy, AudioStrategy strategy)
  {
    var tracks = analysis.OrderedFiles.Select(file => file.ProbeResult.AudioStreams.Count > 0 ? file.ProbeResult.AudioStreams[0] : null).ToArray();
    var rates = tracks.Select(track => track?.SampleRate).ToArray();
    var sampleRate = strategy == AudioStrategy.AacStreamCopy ? rates[0]!.Value : rates.Length > 0 && rates.All(rate => rate is 32_000 or 44_100 or 48_000) && rates.Distinct().Count() == 1 ? rates[0]!.Value : 44_100;
    var channels = tracks.Select(track => track?.Channels).ToArray();
    var channelCount = channelPolicy switch
    {
      ChannelPolicy.ForceMono => 1,
      ChannelPolicy.ForceStereo => 2,
      _ => channels.Length > 0 && channels.All(channel => channel is 1 or 2) && channels.Distinct().Count() == 1 ? channels[0]!.Value : 2,
    };
    return (sampleRate, channelCount);
  }
  private SpaceEstimate Estimate(BookAnalysis analysis, QualityProfile profile, AudioStrategy strategy, string destinationDirectory)
  {
    decimal final = strategy == AudioStrategy.AacStreamCopy
      ? analysis.OrderedFiles.Aggregate(0m, (sum, file) => checked(sum + CopyBytes(file)))
      : checked((decimal)analysis.Chapters.TotalDurationMicroseconds / 1_000_000m * profile.AudioBitrateKbps * 125m);
    var finalBytes = checked((long)decimal.Ceiling(final * ContainerAndMetadataOverhead));
    var temporary = strategy == AudioStrategy.SegmentedTranscode || strategy == AudioStrategy.AacStreamCopy && analysis.OrderedFiles.Count > 1 ? checked(finalBytes * 2) : finalBytes;
    var total = WithMargin(checked(finalBytes + temporary));
    var destinationVolume = Path.GetPathRoot(Path.GetFullPath(destinationDirectory));
    var temporaryVolume = _temporaryDirectory is null ? null : Path.GetPathRoot(Path.GetFullPath(_temporaryDirectory));
    var available = _storage.GetAvailableBytes(destinationDirectory);
    if (string.IsNullOrEmpty(temporaryVolume) || string.IsNullOrEmpty(destinationVolume) || string.Equals(destinationVolume, temporaryVolume, StringComparison.OrdinalIgnoreCase))
      return new SpaceEstimate(finalBytes, temporary, total, available, available is null ? null : checked(available.Value - total), destinationVolume, null, total, null, null);
    var destinationRequired = WithMargin(finalBytes);
    var temporaryRequired = WithMargin(temporary);
    var temporaryAvailable = _storage.GetAvailableBytes(_temporaryDirectory!);
    var margins = new long?[] { available is null ? null : checked(available.Value - destinationRequired), temporaryAvailable is null ? null : checked(temporaryAvailable.Value - temporaryRequired) };
    return new SpaceEstimate(finalBytes, temporary, total, available, margins.All(margin => margin is not null) ? margins.Min() : null, destinationVolume, temporaryVolume, destinationRequired, temporaryRequired, temporaryAvailable);
  }
  private static long WithMargin(long bytes) => checked((long)decimal.Ceiling(checked((decimal)bytes * SafetyMargin)));
  private static decimal CopyBytes(Discovery.SourceFile file)
  {
    if (file.ProbeResult.SourceByteSize is { } size) return size > 0 ? size : throw new SizeEvidenceException();
    var stream = file.ProbeResult.AudioStreams.SingleOrDefault();
    if (stream?.BitRate is not > 0 || stream.Duration is not > 0) throw new SizeEvidenceException();
    return checked(stream.BitRate.Value / 8m * stream.Duration.Value);
  }
  private sealed class SizeEvidenceException : Exception;
}
