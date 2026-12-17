using System;
using System.IO;
using NUnit.Framework;
using Registry.Adapters.DroneDB;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// On the real libddb: the thumbnail of a file with an image extension and other content. libddb reports a file its
/// readers cannot open as its generic failure, so the thumbnail endpoint answered 500 and logged an error with a stack
/// on every request. The index adapter now raises the port's refused-content error, which the API answers 400 with no
/// error log, without the local path in its message. A file the process cannot read at all stays a server fault.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~UnreadableThumbnailNativeTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Native)]
public class UnreadableThumbnailNativeTests
{
    private readonly NativeDdbWrapper _wrapper = new();
    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), "unreadablethumb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, true);

    private string Write(string name, string content)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, content);
        return path;
    }

    [TestCase("x.jpg", "this is not an image")]
    [TestCase("x.png", "")]
    [TestCase("x.tif", "not a tiff")]
    public void AFileItsReaderCannotOpen_IsRefusedContent_NamedWithoutItsLocalPath(string name, string content)
    {
        var path = Write(name, content);

        var refused = Should.Throw<DdbInvalidContentException>(() => _wrapper.GenerateThumbnail(path, 64));

        refused.Message.ShouldBe($"'{name}' cannot be read as its file type");
        refused.Message.ShouldNotContain(_folder);
        ApiExceptionClassifier.IsClientError(refused).ShouldBeTrue();
    }

    [Test]
    public void AFileTheProcessCannotRead_StaysAServerFault()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("file modes are Unix");
            return;
        }

        var path = Write("locked.jpg", "this is not an image");
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            Assume.That(() => File.OpenRead(path).Dispose(), Throws.InstanceOf<UnauthorizedAccessException>(),
                "the test runs as a user the file mode applies to");

            var failure = Should.Throw<DdbException>(() => _wrapper.GenerateThumbnail(path, 64));

            failure.ShouldNotBeOfType<DdbInvalidContentException>();
            ApiExceptionClassifier.IsClientError(failure).ShouldBeFalse();
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
