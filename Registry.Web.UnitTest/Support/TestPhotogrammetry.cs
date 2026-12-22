using System.Collections.Generic;
using System.IO;
using Registry.Web.Services.HeavyTasks.Photogrammetry;

namespace Registry.Web.Test.Support;

/// <summary>What the tests of the photogrammetry tool share.</summary>
internal static class TestPhotogrammetry
{
    /// <summary>The source resolver over the NodeODX rules.</summary>
    public static PhotogrammetrySourceResolver Sources { get; } =
        new(TestPaths.Policy, new NodeOdxPhotogrammetryEngine(), new Registry.Adapters.FileSystem());

    /// <summary>The files a mocked dataset says it has, on disk: a run refuses one that is missing.</summary>
    public static void WriteFiles(string folder, IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            var file = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "x");
        }
    }
}
