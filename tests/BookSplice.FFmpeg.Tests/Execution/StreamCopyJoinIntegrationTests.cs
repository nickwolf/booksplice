using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using BookSplice.Core.Analysis;
using BookSplice.Core.Chapters;
using BookSplice.Core.Covers;
using BookSplice.Core.Discovery;
using BookSplice.Core.Metadata;
using BookSplice.Core.Naming;
using BookSplice.Core.Ordering;
using BookSplice.Core.Planning;
using BookSplice.Core.Settings;
using BookSplice.FFmpeg.Commands;
using BookSplice.FFmpeg.Covers;
using BookSplice.FFmpeg.Execution;
using BookSplice.FFmpeg.Probing;
using BookSplice.FFmpeg.Tools;
using BookSplice.FFmpeg.Validation;

namespace BookSplice.FFmpeg.Tests.Execution;

public sealed class StreamCopyJoinIntegrationTests
{
  private static readonly double[] Seconds = [3.17, 2.53, 4.41];

  [PinnedMediaFact]
  public Task JoinedFilesKeepEveryPacketWholeAndEachChapterStartsWhereItsAudioStarts() => RunAsync(44_100, firstFileHasEditList: true, primedFile: null);

  [PinnedMediaFact]
  public Task AFirstFileWithoutAnEditListJoinsExactly() => RunAsync(44_100, firstFileHasEditList: false, primedFile: null);

  [PinnedMediaFact]
  public Task AMiddleFileWithAnEditListThatSkipsTwoAndAHalfFramesJoinsExactly() => RunAsync(44_100, firstFileHasEditList: true, primedFile: 1);

  [PinnedMediaFact]
  public Task ALeadingFileWithAnEditListThatSkipsTwoAndAHalfFramesJoinsExactly() => RunAsync(44_100, firstFileHasEditList: true, primedFile: 0);

  [PinnedMediaFact]
  public Task TwentyTwoKilohertzSourcesKeepTheirRateAndJoinExactly() => RunAsync(22_050, firstFileHasEditList: true, primedFile: null);

  private static async Task RunAsync(int rate, bool firstFileHasEditList, int? primedFile)
  {
    var tools = ResolveTools();
    var root = Directory.CreateTempSubdirectory("booksplice-copy-join-").FullName;
    try
    {
      var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
      var output = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
      var paths = Enumerable.Range(0, Seconds.Length).Select(index => Path.Combine(source, $"{index:D2}.m4a")).ToArray();
      for (var index = 0; index < paths.Length; index++) await GenerateAsync(tools, paths[index], index + 1, rate, Seconds[index], index > 0 || firstFileHasEditList);

      var runner = new ProcessRunner();
      var probe = new FFprobeMediaProbe(runner, tools);
      if (primedFile is { } primed)
      {
        var original = (await probe.ProbeAsync(paths[primed])).AudioStreams[0].PacketTiming!;
        Mp4MetadataBoxes.PatchSingleEditList(paths[primed], 2112, original.Packets * 1024 - 2112 - original.DiscardPadding, rate);
      }
      var timings = new List<PacketTiming>();
      foreach (var path in paths) timings.Add((await probe.ProbeAsync(path)).AudioStreams[0].PacketTiming!);
      Assert.All(timings, timing => Assert.NotEqual(0, (timing.Packets * 1024 - timing.SkipSamples - timing.DiscardPadding) % 1024));
      Assert.Equal(firstFileHasEditList ? primedFile == 0 ? 2112 : 1024 : 0, timings[0].SkipSamples);
      if (primedFile is { } checkedFile) Assert.Equal(2112, timings[checkedFile].SkipSamples);
      var skip0 = timings[0].SkipSamples;
      var total = timings.Sum(timing => timing.Packets) * 1024 - skip0 - timings[^1].DiscardPadding;
      var packets = timings.Sum(timing => timing.Packets);
      var starts = new long[timings.Count];
      var firstPacket = new long[timings.Count];
      for (var index = 1; index < timings.Count; index++)
      {
        firstPacket[index] = firstPacket[index - 1] + timings[index - 1].Packets;
        starts[index] = firstPacket[index] * 1024 + timings[index].SkipSamples - skip0;
      }

      var analyzer = new BookAnalyzer(new SourceDiscoverer(probe, 4), new OrderResolver(), new MetadataAggregator(), new CoverDiscoverer(new MediaCoverPayloadOpener(tools)), new ChapterPlanner());
      var service = new ConversionService(analyzer, new ConversionPlanner(new OutputNamePlanner(), new FixedSpace()),
        new FFmpegConversionExecutor(runner, new FFmpegCommandFactory(tools), new Mp4MetadataWriter(), Path.Combine(root, "jobs")),
        new FFmpegOutputValidator(probe, runner, tools, new CoverPayloadValidator()), new AtomicPublisher(),
        new TemporaryArtifactCleaner(Path.Combine(root, "jobs")), new JsonJobLogWriter(Path.Combine(root, "logs")));
      var settings = AppSettings.Defaults with { OutputDirectory = output, ValidationLevel = ValidationLevel.Full };
      var result = await service.ConvertAsync(new ConversionRequest(source, true, new ConversionOptions(settings, QualityProfileCatalog.Version1[2], omitCover: true)), CancellationToken.None);

      Assert.Equal(ConversionTerminalStatus.Succeeded, result.Status);
      var plan = result.Planning!.Plan!;
      Assert.Equal(AudioStrategy.AacStreamCopy, plan.Strategy);
      Assert.Equal(rate, plan.SampleRate);
      Assert.Equal(total, plan.CopyJoin!.TotalSamples);
      Assert.True(result.Validation!.IsValid, string.Join(Environment.NewLine, result.Validation.Checks.Where(check => !check.Passed).Select(check => $"{check.Code}: {check.Message}")));
      var published = result.PublishedPath!;

      var decoded = ReadFloats(await DecodeAsync(tools, root, published, "output"));
      Assert.Equal(total, decoded.Length);

      var info = await ProbePacketsAsync(tools, published);
      Assert.Equal($"1/{rate}", info.TimeBase);
      Assert.Equal(packets, info.Packets.Count);
      Assert.All(info.Packets, packet => Assert.Equal(1024, packet.Duration));
      for (var index = 0; index < timings.Count; index++) Assert.Equal(firstPacket[index] * 1024 - skip0, info.Packets[(int)firstPacket[index]].Pts);

      Assert.Equal(packets * 1024, ReadAudioMediaDuration(published, rate));

      var chapters = await ProbeChapterStartsAsync(tools, published, rate);
      Assert.Equal(starts, chapters);

      for (var index = 0; index < timings.Count; index++)
      {
        var truth = ReadFloats(await DecodeAsync(tools, root, paths[index], $"source-{index}"));
        Assert.Equal(timings[index].Packets * 1024 - timings[index].SkipSamples - timings[index].DiscardPadding, truth.Length);
        var (lag, correlation) = BestLag(decoded, truth, starts[index], 4096, 1500);
        Assert.True(lag == 0 && correlation > 0.99, $"the output at chapter {index} is off by {lag} samples (correlation {correlation:F3})");
      }
    }
    finally { Directory.Delete(root, true); }
  }

  // The noise differs per file and is not periodic, so a shifted copy correlates near zero.
  private static async Task GenerateAsync(MediaToolSet tools, string path, int seed, int rate, double seconds, bool editList)
  {
    var directory = Environment.GetEnvironmentVariable("BOOKSPLICE_FIXTURE_FFMPEG_DIR");
    var generator = string.IsNullOrWhiteSpace(directory) ? tools.FFmpegPath : new MediaToolLocator(directory).Resolve().FFmpegPath;
    var result = await Run(generator, ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", $"anoisesrc=color=white:seed={seed}:sample_rate={rate}:amplitude=0.3:duration={seconds.ToString("F4", CultureInfo.InvariantCulture)}", "-ac", "1", "-c:a", "aac", "-aac_pns", "0", "-b:a", "96k", "-use_editlist", editList ? "1" : "0", path]);
    Assert.Equal(0, result.ExitCode);
  }

  private static async Task<string> DecodeAsync(MediaToolSet tools, string root, string input, string name)
  {
    var raw = Path.Combine(root, $"{name}.f32");
    var result = await Run(tools.FFmpegPath, ["-hide_banner", "-loglevel", "error", "-y", "-i", input, "-map", "0:a:0", "-ac", "1", "-f", "f32le", raw]);
    Assert.Equal(0, result.ExitCode);
    return raw;
  }

  private static float[] ReadFloats(string path)
  {
    var bytes = File.ReadAllBytes(path);
    var values = new float[bytes.Length / 4];
    Buffer.BlockCopy(bytes, 0, values, 0, values.Length * 4);
    return values;
  }

  private static (int Lag, double Correlation) BestLag(float[] output, float[] reference, long start, int length, int maximumLag)
  {
    var best = (Lag: 0, Correlation: double.MinValue);
    for (var lag = -maximumLag; lag <= maximumLag; lag++)
    {
      if (start + lag < 0 || start + lag + length > output.Length) continue;
      double dot = 0, left = 0, right = 0;
      for (var index = 0; index < length; index++)
      {
        double a = output[start + lag + index], b = reference[index];
        dot += a * b; left += a * a; right += b * b;
      }
      var correlation = dot / Math.Sqrt(left * right);
      if (correlation > best.Correlation) best = (lag, correlation);
    }
    return best;
  }

  private static async Task<(string TimeBase, List<(long Pts, long Duration)> Packets)> ProbePacketsAsync(MediaToolSet tools, string path)
  {
    var result = await Run(tools.FFprobePath, ["-v", "error", "-select_streams", "a:0", "-show_entries", "stream=time_base:packet=pts,duration", "-of", "json", path]);
    Assert.Equal(0, result.ExitCode);
    using var document = JsonDocument.Parse(result.StandardOutput);
    var timeBase = document.RootElement.GetProperty("streams")[0].GetProperty("time_base").GetString()!;
    var packets = document.RootElement.GetProperty("packets").EnumerateArray().Select(packet => (packet.GetProperty("pts").GetInt64(), packet.GetProperty("duration").GetInt64())).ToList();
    return (timeBase, packets);
  }

  private static async Task<long[]> ProbeChapterStartsAsync(MediaToolSet tools, string path, int rate)
  {
    var result = await Run(tools.FFprobePath, ["-v", "error", "-show_chapters", "-of", "json", path]);
    Assert.Equal(0, result.ExitCode);
    using var document = JsonDocument.Parse(result.StandardOutput);
    return document.RootElement.GetProperty("chapters").EnumerateArray().Select(chapter =>
    {
      var timeBase = chapter.GetProperty("time_base").GetString()!.Split('/');
      var ticks = chapter.GetProperty("start").GetInt64() * long.Parse(timeBase[0], CultureInfo.InvariantCulture) * rate;
      var denominator = long.Parse(timeBase[1], CultureInfo.InvariantCulture);
      Assert.Equal(0, ticks % denominator);
      return ticks / denominator;
    }).ToArray();
  }

  // The duration in the audio track's mdhd, in samples (the track's timescale is the sample rate).
  private static long ReadAudioMediaDuration(string path, int rate)
  {
    var bytes = File.ReadAllBytes(path);
    foreach (var trak in Children(bytes, 0, bytes.Length).Where(box => box.Type == "moov").SelectMany(moov => Children(bytes, moov.Payload, moov.End)).Where(box => box.Type == "trak"))
    {
      var mdia = Children(bytes, trak.Payload, trak.End).Single(box => box.Type == "mdia");
      var parts = Children(bytes, mdia.Payload, mdia.End).ToArray();
      var handler = parts.Single(box => box.Type == "hdlr");
      if (Encoding.ASCII.GetString(bytes, handler.Payload + 8, 4) != "soun") continue;
      var mdhd = parts.Single(box => box.Type == "mdhd");
      var version = bytes[mdhd.Payload];
      var timescale = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(mdhd.Payload + (version == 1 ? 20 : 12)));
      Assert.Equal(rate, (int)timescale);
      return version == 1 ? (long)BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(mdhd.Payload + 24)) : BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(mdhd.Payload + 16));
    }
    throw new InvalidDataException("No audio track.");
  }

  private static IEnumerable<(string Type, int Payload, int End)> Children(byte[] bytes, int start, int end)
  {
    var offset = start;
    while (offset + 8 <= end)
    {
      var size = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset));
      if (size < 8) yield break;
      yield return (Encoding.ASCII.GetString(bytes, offset + 4, 4), offset + 8, offset + size);
      offset += size;
    }
  }

  private static Task<ProcessResult> Run(string executable, IEnumerable<string> arguments) => new ProcessRunner().RunAsync(new ProcessSpec(executable, arguments.ToArray()), null, CancellationToken.None);

  private static MediaToolSet ResolveTools()
  {
    var directory = Environment.GetEnvironmentVariable("BOOKSPLICE_FFMPEG_DIR");
    if (string.IsNullOrWhiteSpace(directory) || !File.Exists(Path.Combine(directory, "ffmpeg.exe"))) throw Xunit.Sdk.SkipException.ForSkip("Pinned FFmpeg tools are not available; set BOOKSPLICE_FFMPEG_DIR to run real-media integration tests.");
    return new MediaToolLocator(directory).Resolve();
  }

  private sealed class FixedSpace : IStorageSpaceProvider { public long? GetAvailableBytes(string destinationDirectory) => long.MaxValue; }
}
