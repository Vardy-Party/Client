using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace VardyParty.Playback.Tests;

/// <summary>
/// The Android head cannot run under test, so its player source is read: no log statement passes a
/// playlist or referer address that has not been reduced to a host and a hash (Client#459).
/// </summary>
public class AndroidPlayerLogRedactionTests
{
    [Fact]
    public void ThePlayerNeverLogsAPlaylistOrRefererAddressAsItIs()
    {
        // Arrange
        var folder = Path.Combine(RepoRoot(), "VardyParty", "Platforms", "Android");
        var files = Directory.GetFiles(folder, "NativeVideoActivity*.cs");

        // Act
        var leaks = files.SelectMany(file => Leaks(File.ReadAllText(file))).ToList();

        // Assert
        Assert.NotEmpty(files);
        Assert.Empty(leaks);
    }

    private static IEnumerable<string> Leaks(string source)
    {
        foreach (Match statement in Regex.Matches(source, @"_logger\?\.Log\w+\([^;]*;"))
        {
            var arguments = Regex.Replace(statement.Value, "\"(?:\\\\.|[^\"\\\\])*\"", "\"\"");
            arguments = Regex.Replace(
                arguments,
                @"(AttachLogMessages\.(SourceOrUnknown|RowAttach)|LogRedaction\.RedactUrls)\((?>[^()]+|\((?<depth>)|\)(?<-depth>))*\)",
                string.Empty);
            if (Regex.IsMatch(arguments, @"\b(_m3u8Url|m3u8Url|url|_refererUrl|referer|Referer)\b"))
                yield return statement.Value;
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "VardyParty.slnx")))
            dir = dir.Parent;

        return dir?.FullName ?? throw new InvalidOperationException("VardyParty.slnx not found above the test output folder");
    }
}
