using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Trignis.Helpers;
using Xunit;

namespace Trignis.Tests;

public sealed class LogFileTests : System.IDisposable
{
    private readonly string _file = Path.GetTempFileName();

    private static string Line(int i) => $"2026-01-01 00:00:00.000 +00:00 [INF] entry {i}\n";

    [Fact]
    public async Task ReadTail_ReturnsNewestFirst_AndJoinsContinuationLines()
    {
        File.WriteAllText(_file, Line(1) + "  at é stack\n\n" + Line(2));

        var entries = await LogFile.ReadTailAsync(_file);

        Assert.Equal(["entry 2", "entry 1\n  at é stack"], entries.Select(e => e.Message));
        Assert.Equal("INF", entries[0].Level);
    }

    [Fact]
    public async Task ReadTail_ReadsAtMostTwoBlocks_AndStartsAtTheSamePlaceWhileTheFileGrows()
    {
        File.WriteAllText(_file, string.Concat(Enumerable.Range(0, 1000).Select(Line)));
        var before = await LogFile.ReadTailAsync(_file, blockSize: 4096);
        File.AppendAllText(_file, Line(1000));
        var after = await LogFile.ReadTailAsync(_file, blockSize: 4096);

        Assert.InRange(before.Count, 1, 2 * 4096 / Line(1).Length);
        Assert.Equal("entry 1000", after[0].Message);
        Assert.Equal(before, after.Skip(1));
    }

    [Fact]
    public async Task ReadTail_EmptyFile_ReturnsNothing() => Assert.Empty(await LogFile.ReadTailAsync(_file));

    public void Dispose() => File.Delete(_file);
}
