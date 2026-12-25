using System;
using System.Collections.Generic;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Test.Support;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test.JobsConsole;

/// <summary><see cref="HostResourceReader"/> over the files of each kind of system, read twice 10 seconds apart.</summary>
[TestFixture]
public sealed class HostResourceReaderTests
{
    private const string Group = "/sys/fs/cgroup/";

    private static IEnumerable<TestCaseData> Systems()
    {
        var machine = new Dictionary<string, string>
        {
            ["/proc/meminfo"] = "MemTotal:       4000 kB\nMemFree:         100 kB\nMemAvailable:   1000 kB\n",
            ["/proc/loadavg"] = "1.50 1.00 0.50 2/300 1234\n",
            ["/proc/stat"] = "cpu  100 0 100 700 100 0 0 0 50 0\ncpu0 1 2 3 4\n"
        };

        // 100 more ticks, 25 of them busy
        yield return new TestCaseData(machine, new Dictionary<string, string>(machine)
        {
            ["/proc/stat"] = "cpu  115 0 110 765 110 0 0 0 50 0\n"
        }, new HostUsage(25, 3000 * 1024, 4000 * 1024, 1.5)).SetArgDisplayNames("a machine");

        // A container limited to half the machine and to 2 processors, which used 10 of its 20 processor seconds
        var limited = new Dictionary<string, string>(machine)
        {
            [Group + "memory.max"] = "2048000\n", [Group + "memory.current"] = "1500000\n",
            [Group + "memory.stat"] = "anon 1\ninactive_file 500000\n",
            [Group + "cpu.max"] = "200000 100000\n", [Group + "cpu.stat"] = "usage_usec 5000000\nuser_usec 1\n"
        };
        yield return new TestCaseData(limited, new Dictionary<string, string>(limited)
        {
            [Group + "cpu.stat"] = "usage_usec 15000000\n"
        }, new HostUsage(50, 1_000_000, 2_048_000, 1.5)).SetArgDisplayNames("a container, cgroup 2");

        var legacy = new Dictionary<string, string>(machine)
        {
            [Group + "memory/memory.limit_in_bytes"] = "2048000\n",
            [Group + "memory/memory.usage_in_bytes"] = "1500000\n",
            [Group + "memory/memory.stat"] = "total_inactive_file 500000\n",
            [Group + "cpu/cpu.cfs_quota_us"] = "100000\n", [Group + "cpu/cpu.cfs_period_us"] = "100000\n",
            [Group + "cpuacct/cpuacct.usage"] = "1000000000\n"
        };
        yield return new TestCaseData(legacy, new Dictionary<string, string>(legacy)
        {
            [Group + "cpuacct/cpuacct.usage"] = "3000000000\n"
        }, new HostUsage(20, 1_000_000, 2_048_000, 1.5)).SetArgDisplayNames("a container, cgroup 1");
    }

    private static HostResourceReader Reader(Func<Dictionary<string, string>> files, TimeProvider time)
    {
        var system = new Mock<IFileSystem>();
        system.Setup(s => s.Exists(It.IsAny<string>())).Returns((string path) => files().ContainsKey(path));
        system.Setup(s => s.ReadAllText(It.IsAny<string>())).Returns((string path) => files()[path]);
        return new HostResourceReader(system.Object, Budget, time);
    }

    private static readonly HostResourceBudget Budget = HostResourceBudget.Create(InstanceType.Default,
        new HostFacts(8, 16L << 30), new HostResourceOptions(), new DdbRuntimeOptions(), _ => null);

    [TestCaseSource(nameof(Systems))]
    public void TheUseIsReadWithinTheLimitsOfTheProcess(Dictionary<string, string> first,
        Dictionary<string, string> second, HostUsage expected)
    {
        var time = new FakeTime(DateTime.UtcNow);
        var files = first;
        var reader = Reader(() => files, time);

        reader.Read().ShouldBe(expected with { CpuPercent = null });
        files = second;
        time.Advance(TimeSpan.FromSeconds(10));

        reader.Read().ShouldBe(expected);
    }

    [Test]
    public void ASystemWithoutProc_HasOnlyTheMemory()
    {
        var reader = Reader(() => [], new FakeTime(DateTime.UtcNow));
        reader.Read();

        var usage = reader.Read();

        (usage.CpuPercent, usage.Load1, usage.MemoryTotalBytes)
            .ShouldBe((null, null, 16L << 30));
    }
}
