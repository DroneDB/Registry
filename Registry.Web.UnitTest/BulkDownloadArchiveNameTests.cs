using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Tools;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The name of a ZIP archive download: the client's name, made a safe file name ending in .zip; the dataset's slug
/// when the client gives none or nothing of it is usable; a name with a path separator is refused.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~BulkDownloadArchiveNameTests"
/// </summary>
[TestFixture]
public sealed class BulkDownloadArchiveNameTests
{
    private static readonly IHeavyToolValidationContext Context = TestJobs.ExecutionContext(Mock.Of<IDDB>());

    private static HeavyToolRequest Request(string? archiveName) =>
        new("bulk-download", "1", "admin", "images", null,
            JsonDocument.Parse(JsonSerializer.Serialize(new { paths = (string[]?)null, archiveName })).RootElement);

    private static string NameOf(string? archiveName) =>
        new BulkDownloadTool(Mock.Of<IZipArchiveBuilder>()).Plan(Request(archiveName), Context).DefaultFileName!;

    [TestCase(null, "images.zip")]
    [TestCase("", "images.zip")]
    [TestCase("   ", "images.zip")]
    [TestCase("GDFF", "GDFF.zip")]
    [TestCase("GDFF.zip", "GDFF.zip")]
    [TestCase("  GDFF  ", "GDFF.zip")]
    [TestCase("images - 3 files", "images - 3 files.zip")]
    [TestCase("Flight #2 (morning)", "Flight #2 (morning).zip")]
    [TestCase("a:b*c?d\"e<f>g|h", "a_b_c_d_e_f_g_h.zip")]
    [TestCase("line\r\nbreak\0", "line__break_.zip")]
    [TestCase("CON", "_CON.zip")]
    [TestCase(".zip", "images.zip")]
    public void TheArchiveName_IsASafeFileName_EndingInZip(string? given, string expected) =>
        NameOf(given).ShouldBe(expected);

    [Test]
    public void ALongName_IsCapped_AndKeepsItsExtension()
    {
        var name = NameOf(new string('n', 400));

        name.Length.ShouldBe(255);
        name.ShouldEndWith(".zip");
    }

    [TestCase("a/b")]
    [TestCase("..\\b")]
    public async Task ANameWithAPathSeparator_IsRefused(string given)
    {
        var tool = new BulkDownloadTool(Mock.Of<IZipArchiveBuilder>());

        await Should.ThrowAsync<ArgumentException>(() => tool.ValidateAsync(Request(given), Context, CancellationToken.None));
    }
}
