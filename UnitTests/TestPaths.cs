using System;
using System.IO;

namespace BTCPayServer.Plugins.Decred.UnitTests;

internal static class TestPaths
{
    public static string FindRepoRoot(params string[] relativeMarkerSegments)
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                var parts = new string[relativeMarkerSegments.Length + 1];
                parts[0] = dir.FullName;
                Array.Copy(relativeMarkerSegments, 0, parts, 1, relativeMarkerSegments.Length);
                if (File.Exists(Path.Combine(parts)))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }

        throw new InvalidOperationException(
            $"Could not locate repository root containing {Path.Combine(relativeMarkerSegments)}");
    }
}
