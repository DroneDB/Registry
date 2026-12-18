using NUnit.Framework;
using Registry.Web.Hosting;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// Which mount holds <c>StoragePath</c>, read from <c>/proc/self/mountinfo</c>: the start warns when it is the root of a
/// container (an overlay filesystem), where the instance id, the upgrade-rescan record and the organization logos do
/// not outlive the container.
/// </summary>
[TestFixture]
public class StoragePathMountTests
{
    // A container whose storage folder (/data) has its subfolders mounted, not itself: hub.dronedb.app until 18 Dec 2026
    private const string SubfolderMounts = """
        1191 963 0:263 / / rw,relatime master:503 - overlay overlay rw,lowerdir=/var/lib/docker/overlay2/l/A,upperdir=/u,workdir=/w
        1192 1191 0:266 / /proc rw,nosuid,nodev,noexec,relatime - proc proc rw
        1214 1191 253:2 /Registry-Deploy/data/App_Data/datasets /data/datasets rw,relatime - ext4 /dev/mapper/vg0-data rw
        1215 1191 253:2 /Registry-Deploy/data/App_Data/cache /data/cache rw,relatime - ext4 /dev/mapper/vg0-data rw
        1216 1191 253:2 /Registry-Deploy/data/App_Data/branding /data/branding rw,relatime - ext4 /dev/mapper/vg0-data rw
        1217 1191 253:2 /Registry-Deploy/appsettings.json /data/appsettings.json rw,relatime - ext4 /dev/mapper/vg0-data rw
        """;

    private const string WholeFolderMount = """
        1191 963 0:263 / / rw,relatime - overlay overlay rw,lowerdir=/l
        1214 1191 253:2 /srv/registry/data /data rw,relatime - ext4 /dev/sda1 rw
        """;

    private const string StateFolderMount = SubfolderMounts + """

        1218 1191 253:2 /Registry-Deploy/data/App_Data/registry-state /data/data rw,relatime - ext4 /dev/mapper/vg0-data rw
        """;

    // An optional field (shared:1) before the separator, and a mount point with a space, written \040 by the kernel
    private const string OptionalFieldAndSpace = """
        25 1 8:1 / / rw,relatime shared:1 - ext4 /dev/sda1 rw
        40 25 8:17 / /srv/my\040data rw,relatime shared:9 - xfs /dev/sdb1 rw
        41 25 0:50 / /srv/tmp rw - overlay overlay rw
        """;

    [TestCase(SubfolderMounts, "/data/data", true, "/", TestName = "StateFolder_NextToMountedSubfolders_IsInTheContainerLayer")]
    [TestCase(SubfolderMounts, "/data/datasets/org", false, "/data/datasets", TestName = "AMountedSubfolder_IsNot")]
    [TestCase(SubfolderMounts, "/data/datasets2", true, "/", TestName = "AFolderWhoseNameStartsLikeAMount_IsNotUnderIt")]
    [TestCase(WholeFolderMount, "/data/data", false, "/data", TestName = "StateFolder_UnderAMountedStorageFolder_IsNot")]
    [TestCase(StateFolderMount, "/data/data", false, "/data/data", TestName = "StateFolder_MountedItself_IsNot")]
    [TestCase(OptionalFieldAndSpace, "/srv/registry/data", false, "/", TestName = "AHostWhoseRootIsNotOverlay_IsNot")]
    [TestCase(OptionalFieldAndSpace, "/srv/my data/state", false, "/srv/my data", TestName = "AnEscapedSpace_IsReadAsASpace")]
    [TestCase(OptionalFieldAndSpace, "/srv/tmp/state", false, "/srv/tmp", TestName = "AnOverlayMountedBelowTheRoot_IsNotTheContainerLayer")]
    public void StoragePath_HoldingMount(string mountInfo, string path, bool inContainerLayer, string mountPoint)
    {
        StoragePathMountCheck.IsInContainerLayer(path, mountInfo).ShouldBe(inContainerLayer);
        StoragePathMountCheck.MountOf(path, StoragePathMountCheck.Parse(mountInfo))!.Value.MountPoint.ShouldBe(mountPoint);
    }
}
