using BookSplice.Core.Analysis;
using BookSplice.Core.Chapters;
using BookSplice.Core.Covers;
using BookSplice.Core.Discovery;
using BookSplice.Core.Metadata;
using BookSplice.Core.Naming;
using BookSplice.Core.Planning;
using BookSplice.Core.Settings;

namespace BookSplice.Core.Tests.Planning;

public sealed class StreamCopyPlannerTests
{
  private static readonly PacketTiming[] Timings = [new(100, 1024, 1024, 300), new(200, 1024, 1024, 500), new(150, 1024, 2112, 700)];

  [Theory]
  [InlineData(44_100)]
  [InlineData(22_050)]
  [InlineData(24_000)]
  public async Task Every_file_chapter_lands_where_its_first_real_sample_is_in_the_copy_and_the_last_ends_at_the_total(int rate)
  {
    var plan = await PlanAsync(rate, Timings);

    Assert.Equal(rate, plan.SampleRate);
    Assert.Equal([0L, 102_400, 308_288], plan.CopyJoin!.FileStartSamples);
    Assert.Equal(459_076, plan.CopyJoin.TotalSamples);
    Assert.Equal(1024, plan.CopyJoin.LeadingSkipSamples);
    Assert.Equal([100L, 200, 150], plan.CopyJoin.PacketCounts);
    Assert.Equal(plan.CopyJoin.FileStartSamples.Select(start => Micro(start, rate)), plan.Chapters.Select(chapter => chapter.StartMicroseconds));
    Assert.Equal(Micro(459_076, rate), plan.Chapters[^1].EndMicroseconds);
    for (var index = 0; index + 1 < plan.Chapters.Count; index++) Assert.Equal(plan.Chapters[index + 1].StartMicroseconds, plan.Chapters[index].EndMicroseconds);
  }

  [Fact]
  public async Task A_mark_exactly_on_a_file_boundary_lands_on_that_files_start_and_a_mid_file_mark_moves_with_its_file()
  {
    var starts = AnalysisStarts(44_100, Timings);
    var marks = new ChapterMark[] { new(0, "A"), new(starts[1], "B"), new(starts[1] + 2_000_000, "C"), new(starts[2] + 2_000_000, "D") };

    var plan = await PlanAsync(44_100, Timings, marks);

    Assert.Equal([0L, Micro(102_400, 44_100), Micro(102_400, 44_100) + 2_000_000, Micro(308_288, 44_100) + 2_000_000], plan.Chapters.Select(chapter => chapter.StartMicroseconds));
    Assert.Equal(Micro(459_076, 44_100), plan.Chapters[^1].EndMicroseconds);
  }

  [Fact]
  public async Task A_mark_that_merges_files_keeps_the_later_file_start()
  {
    var starts = AnalysisStarts(44_100, Timings);

    var plan = await PlanAsync(44_100, Timings, [new(0, "A"), new(starts[2], "B")]);

    Assert.Equal([0L, Micro(308_288, 44_100)], plan.Chapters.Select(chapter => chapter.StartMicroseconds));
    Assert.Equal(plan.Chapters[1].StartMicroseconds, plan.Chapters[0].EndMicroseconds);
  }

  [Fact]
  public async Task Disabled_chapters_still_carry_the_copy_join_facts()
  {
    var plan = await PlanAsync(44_100, Timings, chapters: false);

    Assert.Empty(plan.Chapters);
    Assert.Equal(459_076, plan.CopyJoin!.TotalSamples);
  }

  [Fact]
  public async Task One_file_copy_has_no_copy_join_and_a_join_needs_twice_the_temporary_space()
  {
    var single = await PlanAsync(44_100, Timings[..1]);
    var joined = await PlanAsync(44_100, Timings);

    Assert.Null(single.CopyJoin);
    Assert.Equal(single.Space.FinalBytes, single.Space.TemporaryBytes);
    Assert.Equal(joined.Space.FinalBytes * 2, joined.Space.TemporaryBytes);
  }

  [Fact]
  public async Task Sources_without_packet_evidence_fall_back_to_a_transcode()
  {
    var result = await Planner().CreateAsync(Analysis(44_100, Timings, hasTiming: false), Options(), CancellationToken.None);

    Assert.Equal(AudioStrategy.FilterConcatTranscode, result.Plan!.Strategy);
    Assert.Contains("stream-copy.packet-timing.missing", result.Plan.StrategyReasonCodes);
    Assert.Null(result.Plan.CopyJoin);
  }

  private static async Task<ConversionPlan> PlanAsync(int rate, PacketTiming[] timings, IReadOnlyList<ChapterMark>? marks = null, bool chapters = true)
  {
    var result = await Planner().CreateAsync(Analysis(rate, timings, chapters: chapters), Options(marks), CancellationToken.None);
    Assert.Equal(AudioStrategy.AacStreamCopy, result.Strategy);
    return result.Plan!;
  }

  private static long Micro(long samples, int rate) => (samples * 1_000_000L + rate / 2) / rate;

  private static long[] AnalysisStarts(int rate, PacketTiming[] timings)
  {
    var starts = new long[timings.Length];
    long samples = 0;
    for (var index = 0; index < timings.Length; index++)
    {
      starts[index] = Micro(samples, rate);
      samples += timings[index].Packets * 1024 - timings[index].SkipSamples - timings[index].DiscardPadding;
    }
    return starts;
  }

  private static BookAnalysis Analysis(int rate, PacketTiming[] timings, bool chapters = true, bool hasTiming = true)
  {
    var files = timings.Select((timing, index) =>
    {
      var duration = (decimal)(timing.Packets * 1024 - timing.SkipSamples - timing.DiscardPadding) / rate;
      var track = new AudioTrack(0, "aac", "audio", 1, rate, duration, new Rational(1, rate), new Dictionary<string, string>(), "LC", "mono", 0m, "mp4a", "hash", 64000, hasTiming ? timing : null);
      return new SourceFile($"{index:D2}.m4a", $"{index:D2}.m4a", new MediaProbeResult([track], [], [], new TagCollection([]), new Dictionary<string, string>(), [], duration, "mov,mp4,m4a,3gp,3g2,mj2", 100_000));
    }).ToArray();
    var starts = AnalysisStarts(rate, timings);
    var total = Micro(timings.Sum(timing => timing.Packets * 1024 - timing.SkipSamples - timing.DiscardPadding), rate);
    var plan = chapters
      ? ChapterPlan.Valid(files.Select((file, index) => new ChapterEntry(starts[index], index + 1 < starts.Length ? starts[index + 1] : total, $"Chapter {index + 1}", $"Chapter {index + 1}", file.RelativePath)), total)
      : ChapterPlan.Valid([], 0);
    var fields = new Dictionary<SemanticField, AggregatedValue> { [SemanticField.BookTitle] = new(SemanticField.BookTitle, AggregationState.Consistent, "Title", []) };
    return new BookAnalysis(BookAnalysisStatus.Ready, "book", files, null, new BookMetadata(fields, new Dictionary<string, string>(), new Dictionary<SemanticField, IReadOnlyList<string>>()), new CoverDiscoveryResult([], [], null), plan, []);
  }

  private static ConversionPlanner Planner() => new(new OutputNamePlanner(), new Storage());
  private static ConversionOptions Options(IReadOnlyList<ChapterMark>? marks = null) => new(AppSettings.Defaults with { OutputDirectory = Path.GetTempPath() }, QualityProfileCatalog.Version1[0], chapterMarks: marks);
  private sealed class Storage : IStorageSpaceProvider { public long? GetAvailableBytes(string destinationDirectory) => long.MaxValue; }
}
