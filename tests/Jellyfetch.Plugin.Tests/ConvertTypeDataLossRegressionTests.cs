using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Jellyfetch.Plugin.Api;

namespace Jellyfetch.Plugin.Tests;

/// <summary>
/// THE verification gate for the ConvertType data-loss bug, written to compile against BOTH the old
/// and the fixed TypeConversionLayout (it uses only the 4-argument LayOutAsSeries signature that
/// existed before the fix). Run it in a pristine worktree to watch the bug destroy a file, and in the
/// fixed tree to watch both files survive.
///
/// Payloads are real 256 KiB binary blobs and survival is asserted by SHA-256, not by File.Exists:
/// "still playable" is a property of the bytes, so byte-identity before/after is the proof.
/// </summary>
public sealed class ConvertTypeDataLossRegressionTests : IDisposable
{
    private readonly string _work;
    private readonly string _tv;

    public ConvertTypeDataLossRegressionTests()
    {
        _work = Path.Combine(Path.GetTempPath(), "jf-regress-" + Guid.NewGuid().ToString("N"));
        _tv = Path.Combine(_work, "tvshows");
        Directory.CreateDirectory(_tv);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_work))
            {
                Directory.Delete(_work, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private static string Sha(string path)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(fs));
    }

    private string MakeBlob(string name, int seed)
    {
        var dir = Path.Combine(_work, "src");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        var bytes = new byte[256 * 1024];
        new Random(seed).NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void TWO_CONVERTS_INTO_THE_SAME_SERIES_BOTH_FILES_SURVIVE()
    {
        var srcA = MakeBlob("001 - Wayside Pilot.mp4", 1);
        var srcB = MakeBlob("002 - Wayside Second.mp4", 2);
        var shaA = Sha(srcA);
        var shaB = Sha(srcB);
        Assert.NotEqual(shaA, shaB);

        // Convert #1 — exactly what ConvertType(Movie→Series) does for the first episode.
        var (moved1, dir1) = TypeConversionLayout.LayOutAsSeries(_tv, "Wayside", 2007, new List<string> { srcA });
        Console.WriteLine($"convert #1 -> {moved1[0]}");

        // Convert #2 — the second episode, same destination series.
        var (moved2, dir2) = TypeConversionLayout.LayOutAsSeries(_tv, "Wayside", 2007, new List<string> { srcB });
        Console.WriteLine($"convert #2 -> {moved2[0]}");

        Assert.Equal(dir1, dir2);

        var season = Path.Combine(dir1, "Season 01");
        var onDisk = Directory.GetFiles(season, "*.mp4");
        Console.WriteLine("season folder now contains: " + string.Join(", ", Array.ConvertAll(onDisk, Path.GetFileName)));

        // 1) two distinct episode files exist
        Assert.Equal(2, onDisk.Length);
        Assert.NotEqual(moved1[0], moved2[0]);

        // 2) BOTH still hold their ORIGINAL bytes (the bug destroyed episode 1 here)
        Assert.True(File.Exists(moved1[0]), "EPISODE 1 WAS DESTROYED BY THE SECOND CONVERT");
        Assert.True(File.Exists(moved2[0]));
        Assert.Equal(shaA, Sha(moved1[0]));
        Assert.Equal(shaB, Sha(moved2[0]));
    }
}
