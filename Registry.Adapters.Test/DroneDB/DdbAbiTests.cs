using NUnit.Framework;
using Registry.Adapters.DroneDB;
using Shouldly;

namespace Registry.Adapters.Test.DroneDB;

/// <summary>
/// The ABI rule of the startup handshake. DroneDB has one version and the ABI follows it, so
/// Registry runs on libddb 2.x from 2.22 (ABI major 2, minor at least 22: every export it calls since 2.4, the
/// DDBConfigure setting artefactCacheMb of 2.6, DDBRescanEx2 of 2.9, DDBFindCoverage of 2.10,
/// DDBBuildRasterStatistics of 2.11, DDBGetRasterValueInfoEx2 of 2.12, DDBCleanupCache of 2.13, DDBClipPointCloud
/// of 2.17, the warning codes of damaged and unreadable image metadata of 2.19, the three exports of the coordinate
/// system of a raster of 2.21, and the flight data of videos of 2.22) and refuses a 1.x, 2.0 or any 2.x
/// before 2.22 (2.4 to 2.21 included)
/// with a message that says which library it needs.
/// </summary>
[TestFixture]
public class DdbAbiTests
{
    private static uint Abi(int major, int minor) => (uint)((major << 16) | minor);

    [TestCase(2, 22)]
    [TestCase(2, 23)]
    public void RequireAbi_AcceptsLibddb2x_From222(int major, int minor)
    {
        DdbAbi.RequireAbi("2.22.0", Abi(major, minor)).ShouldBe((major, minor));
    }

    [TestCase("2.0.1", 0)]
    [TestCase("2.1.0", 1)]
    [TestCase("2.2.0", 2)]
    [TestCase("2.3.0", 3)]
    [TestCase("2.4.1", 4)]
    [TestCase("2.5.0", 5)]
    [TestCase("2.6.0", 6)]
    [TestCase("2.7.2", 7)]
    [TestCase("2.8.1", 8)]
    [TestCase("2.9.0", 9)]
    [TestCase("2.10.0", 10)]
    [TestCase("2.11.0", 11)]
    [TestCase("2.12.0", 12)]
    [TestCase("2.13.0", 13)]
    [TestCase("2.14.0", 14)]
    [TestCase("2.15.1", 15)]
    [TestCase("2.16.4", 16)]
    [TestCase("2.17.0", 17)]
    [TestCase("2.18.1", 18)]
    [TestCase("2.19.0", 19)]
    [TestCase("2.20.1", 20)]
    [TestCase("2.21.0", 21)]
    public void RequireAbi_RejectsAnOlderMinor_NamingTheMinorItNeeds(string version, int minor)
    {
        var ex = Should.Throw<DdbAbiMismatchException>(() => DdbAbi.RequireAbi(version, Abi(2, minor)));

        ex.Message.ShouldContain($"libddb {version} has ABI 2.{minor}");
        ex.Message.ShouldContain("(ABI 2.x with x >= 22)");
    }

    [TestCase(1, 0)]
    [TestCase(1, 1)]
    [TestCase(1, 5)]
    [TestCase(3, 0)]
    [TestCase(0, 10)]
    public void RequireAbi_RejectsAnotherMajor_NamingLibddb2x(int major, int minor)
    {
        var ex = Should.Throw<DdbAbiMismatchException>(() => DdbAbi.RequireAbi("1.12.2", Abi(major, minor)));

        ex.Message.ShouldContain($"libddb 1.12.2 has ABI {major}.{minor}");
        ex.Message.ShouldContain("libddb 2.x");
        ex.Message.ShouldContain("Registry needs libddb 2.x");
    }

    [Test]
    public void Decode_SplitsMajorAndMinor()
    {
        DdbAbi.Decode(Abi(2, 0)).ShouldBe((2, 0));
        DdbAbi.Decode(Abi(2, 22)).ShouldBe((2, 22));
        DdbAbi.Major.ShouldBe(2);
        DdbAbi.Minor.ShouldBe(22);
    }
}
