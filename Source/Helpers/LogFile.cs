using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Trignis.Helpers;

/// <summary>Reads log files for the web UI.</summary>
public static partial class LogFile
{
    public readonly record struct Entry(string Timestamp, string Level, string Message);

    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2}) \[(\w{3})\] (.*)$")]
    private static partial Regex EntryStart();

    /// <summary>Entries from the last one to two blocks of the file, newest first. The start moves per whole block: paging offsets stay valid while the file grows.</summary>
    public static async Task<List<Entry>> ReadTailAsync(string path, int blockSize = 4 * 1024 * 1024, CancellationToken cancellationToken = default)
    {
        var entries = new List<Entry>();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Seek(Math.Max(0, (stream.Length / blockSize - 1) * blockSize), SeekOrigin.Begin);
        using var reader = new StreamReader(stream);

        string? timestamp = null, level = null;
        var message = new StringBuilder();
        void Add()
        {
            if (timestamp != null)
                entries.Add(new Entry(timestamp, level!, message.ToString().TrimEnd()));
        }

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            var match = EntryStart().Match(line);
            if (match.Success)
            {
                Add();
                timestamp = match.Groups[1].Value;
                level = match.Groups[2].Value.ToUpperInvariant();
                message.Clear().Append(match.Groups[3].Value);
            }
            else if (timestamp != null && !string.IsNullOrWhiteSpace(line))
            {
                message.Append('\n').Append(line.TrimEnd());
            }
        }
        Add();

        entries.Reverse();
        return entries;
    }
}
