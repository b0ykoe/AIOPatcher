using AIOPatcher.Agent.Platforms.Apt;

namespace AIOPatcher.Tests;

/// <summary>Auswahl der zu entfernenden Kernelpakete: laufender und neuester bleiben, Fremdpakete brechen ab.</summary>
public class AptKernelCleanupTests
{
    /// <summary>Eine Zeile von <c>dpkg-query -W -f='${db:Status-Abbrev}\t${Package}\t${Installed-Size}\n'</c>.</summary>
    private static string Dpkg(params string[] lines) => string.Join('\n', lines);

    private static string Line(string package, long sizeKb, string status = "ii ") => $"{status}\t{package}\t{sizeKb}";

    /// <summary>Ubuntu: drei ABI-Versionen installiert, dazu die Metapakete, die nie angefasst werden dürfen.</summary>
    private static readonly string UbuntuDpkg = Dpkg(
        Line("linux-image-6.8.0-31-generic", 12000),
        Line("linux-modules-6.8.0-31-generic", 95000),
        Line("linux-modules-extra-6.8.0-31-generic", 110000),
        Line("linux-headers-6.8.0-31", 3000),
        Line("linux-headers-6.8.0-31-generic", 22000),
        Line("linux-image-6.8.0-45-generic", 12000),
        Line("linux-modules-6.8.0-45-generic", 95000),
        Line("linux-image-unsigned-6.8.0-52-generic", 12500),
        Line("linux-modules-6.8.0-52-generic", 96000),
        Line("linux-image-generic", 10),
        Line("linux-headers-generic", 10),
        Line("linux-firmware", 480000),
        Line("linux-base", 60));

    [Fact]
    public void Plan_KeepsRunningAndNewest()
    {
        var plan = AptKernelCleanup.Plan(AptKernelCleanup.ParseInstalled(UbuntuDpkg), "6.8.0-45-generic");

        Assert.Null(plan.Reason);
        Assert.Equal(["6.8.0-45", "6.8.0-52"], plan.KeptAbis);
        Assert.Equal(["6.8.0-31"], plan.RemovedAbis);
        Assert.Equal(
            ["linux-headers-6.8.0-31", "linux-headers-6.8.0-31-generic", "linux-image-6.8.0-31-generic", "linux-modules-6.8.0-31-generic", "linux-modules-extra-6.8.0-31-generic"],
            plan.Remove.Select(p => p.Name));
        Assert.Equal(12000 + 95000 + 110000 + 3000 + 22000, plan.FreedKb);
    }

    [Fact]
    public void Plan_RunningIsNewest_RemovesEverythingOlder()
    {
        var plan = AptKernelCleanup.Plan(AptKernelCleanup.ParseInstalled(UbuntuDpkg), "6.8.0-52-generic");

        Assert.Equal(["6.8.0-52"], plan.KeptAbis);
        Assert.Equal(["6.8.0-31", "6.8.0-45"], plan.RemovedAbis);
    }

    [Fact]
    public void Plan_NeverTouchesMetaPackages()
    {
        var plan = AptKernelCleanup.Plan(AptKernelCleanup.ParseInstalled(UbuntuDpkg), "6.8.0-52-generic");

        Assert.DoesNotContain(plan.Remove, p => p.Name is "linux-image-generic" or "linux-headers-generic" or "linux-firmware" or "linux-base");
        Assert.Null(AptKernelCleanup.AbiOfPackage("linux-image-generic"));
        Assert.Null(AptKernelCleanup.AbiOfPackage("linux-image-amd64"));
        Assert.Null(AptKernelCleanup.AbiOfPackage("proxmox-kernel-6.8"));
        Assert.Null(AptKernelCleanup.AbiOfPackage("linux-libc-dev"));
        Assert.Null(AptKernelCleanup.AbiOfPackage("linux-tools-common"));
    }

    [Fact]
    public void Plan_OnlyOneKernel_RemovesNothing()
    {
        var plan = AptKernelCleanup.Plan(AptKernelCleanup.ParseInstalled(Line("linux-image-6.8.0-45-generic", 12000)), "6.8.0-45-generic");

        Assert.Null(plan.Reason);
        Assert.Empty(plan.Remove);
    }

    [Fact]
    public void Plan_RunningKernelHasNoPackage_RemovesNothing()
    {
        // LXC-Container: uname meldet den Kernel des Hosts, die installierten Pakete sagen nichts darüber aus
        var plan = AptKernelCleanup.Plan(AptKernelCleanup.ParseInstalled(UbuntuDpkg), "6.8.12-5-pve");

        Assert.Empty(plan.Remove);
        Assert.Contains("6.8.12-5-pve", plan.Reason);
    }

    [Fact]
    public void Plan_UnknownRunningKernel_RemovesNothing()
    {
        var plan = AptKernelCleanup.Plan(AptKernelCleanup.ParseInstalled(UbuntuDpkg), null);

        Assert.Empty(plan.Remove);
        Assert.NotNull(plan.Reason);
    }

    [Fact]
    public void Plan_Proxmox_KeepsRunningAndNewest()
    {
        var dpkg = Dpkg(
            Line("proxmox-kernel-6.8.12-4-pve-signed", 380000),
            Line("proxmox-headers-6.8.12-4-pve", 65000),
            Line("proxmox-kernel-6.8.12-5-pve-signed", 380000),
            Line("proxmox-kernel-6.8.12-9-pve-signed", 385000),
            Line("proxmox-kernel-6.8", 5),
            Line("pve-kernel-5.15.158-2-pve", 300000));

        var plan = AptKernelCleanup.Plan(AptKernelCleanup.ParseInstalled(dpkg), "6.8.12-5-pve");

        Assert.Equal(["6.8.12-5", "6.8.12-9"], plan.KeptAbis);
        Assert.Equal(["5.15.158-2", "6.8.12-4"], plan.RemovedAbis);
        Assert.Equal(["proxmox-headers-6.8.12-4-pve", "proxmox-kernel-6.8.12-4-pve-signed", "pve-kernel-5.15.158-2-pve"], plan.Remove.Select(p => p.Name));
    }

    /// <summary>Höhere Nummern sind neuer, auch wenn sie als Text kleiner wären ("-9" vs. "-52").</summary>
    [Fact]
    public void Plan_ComparesVersionsNumerically()
    {
        var dpkg = Dpkg(Line("linux-image-6.8.0-9-generic", 12000), Line("linux-image-6.8.0-52-generic", 12000));

        var plan = AptKernelCleanup.Plan(AptKernelCleanup.ParseInstalled(dpkg), "6.8.0-9-generic");

        Assert.Equal(["6.8.0-9", "6.8.0-52"], plan.KeptAbis);
        Assert.Empty(plan.Remove);
    }

    [Fact]
    public void ParseInstalled_IgnoresNotInstalledPackages()
    {
        var dpkg = Dpkg(Line("linux-image-6.8.0-31-generic", 0, "rc "), Line("linux-image-6.8.0-45-generic", 12000));

        Assert.Equal(["linux-image-6.8.0-45-generic"], AptKernelCleanup.ParseInstalled(dpkg).Select(p => p.Name));
    }

    private static KernelCleanupPlan OldUbuntuPlan() =>
        AptKernelCleanup.Plan(AptKernelCleanup.ParseInstalled(UbuntuDpkg), "6.8.0-45-generic");

    [Fact]
    public void CheckSimulation_OnlyKernelPackages_IsAccepted()
    {
        var plan = OldUbuntuPlan();
        var simulation = string.Join('\n', plan.Remove.Select(p => $"Remv {p.Name} [6.8.0-31.31]"))
                         + "\nRemv linux-buildinfo-6.8.0-31-generic [6.8.0-31.31]"; // weiteres Paket derselben alten Version

        Assert.Null(AptKernelCleanup.CheckSimulation(plan, simulation));
    }

    [Fact]
    public void CheckSimulation_ForeignPackage_Aborts()
    {
        var plan = OldUbuntuPlan();
        var simulation = """
            Remv linux-image-6.8.0-31-generic [6.8.0-31.31]
            Remv linux-image-generic [6.8.0-45.45]
            Remv zfs-dkms [2.2.2-0ubuntu9]
            """;

        var reason = AptKernelCleanup.CheckSimulation(plan, simulation);

        Assert.NotNull(reason);
        Assert.Contains("linux-image-generic", reason);
        Assert.Contains("zfs-dkms", reason);
    }

    [Fact]
    public void CheckSimulation_NewerKernelWouldBeRemoved_Aborts()
    {
        var plan = OldUbuntuPlan();
        var simulation = "Remv linux-image-6.8.0-31-generic [6.8.0-31.31]\nRemv linux-image-unsigned-6.8.0-52-generic [6.8.0-52.52]";

        Assert.Contains("linux-image-unsigned-6.8.0-52-generic", AptKernelCleanup.CheckSimulation(plan, simulation));
    }

    [Fact]
    public void CheckSimulation_AptWouldInstallSomething_Aborts()
    {
        var plan = OldUbuntuPlan();
        var simulation = "Remv linux-image-6.8.0-31-generic [6.8.0-31.31]\nInst linux-image-generic (6.8.0-52.52 Ubuntu:24.04/noble-updates [amd64])";

        Assert.Contains("linux-image-generic", AptKernelCleanup.CheckSimulation(plan, simulation));
    }
}
