using BookSplice.Core.Analysis;

namespace BookSplice.Core.Planning;

public sealed record StreamCopyJoin(long LeadingSkipSamples, long TotalSamples, IReadOnlyList<long> PacketCounts, IReadOnlyList<long> FileStartSamples)
{
  public const int SamplesPerPacket = 1024;

  public static StreamCopyJoin Create(IReadOnlyList<PacketTiming> files)
  {
    ArgumentNullException.ThrowIfNull(files);
    if (files.Count == 0) throw new ArgumentException("At least one file is required.", nameof(files));
    var starts = new long[files.Count];
    long packets = 0;
    for (var index = 0; index < files.Count; index++)
    {
      if (files[index].SamplesPerPacket != SamplesPerPacket) throw new ArgumentException("Every file must have 1024-sample packets.", nameof(files));
      starts[index] = checked(packets * SamplesPerPacket + files[index].SkipSamples - files[0].SkipSamples);
      packets = checked(packets + files[index].Packets);
    }
    var total = checked(packets * SamplesPerPacket - files[0].SkipSamples - files[^1].DiscardPadding);
    if (total <= 0) throw new ArgumentException("The joined length is not positive.", nameof(files));
    return new StreamCopyJoin(files[0].SkipSamples, total, files.Select(file => file.Packets).ToArray(), starts);
  }

  public static long ToMicroseconds(long samples, int sampleRate) => checked((samples * 1_000_000L + sampleRate / 2) / sampleRate);

  // A position inside file k moves by the same offset as the file, which starts where its first real sample lands in the copy.
  public IReadOnlyList<Chapters.ChapterEntry> MapChapters(IReadOnlyList<Chapters.ChapterEntry> chapters, IReadOnlyList<long> fileStartsMicroseconds, int sampleRate)
  {
    ArgumentNullException.ThrowIfNull(chapters); ArgumentNullException.ThrowIfNull(fileStartsMicroseconds);
    if (fileStartsMicroseconds.Count != FileStartSamples.Count) return chapters;
    var end = ToMicroseconds(TotalSamples, sampleRate);
    long Map(long position)
    {
      var file = 0;
      for (var index = 0; index < fileStartsMicroseconds.Count; index++) if (fileStartsMicroseconds[index] <= position) file = index;
      return Math.Min(end, checked(ToMicroseconds(FileStartSamples[file], sampleRate) + position - fileStartsMicroseconds[file]));
    }
    return chapters.Select((chapter, index) => chapter with
    {
      StartMicroseconds = Map(chapter.StartMicroseconds),
      EndMicroseconds = index == chapters.Count - 1 ? end : Map(chapter.EndMicroseconds),
    }).ToArray();
  }
}
