using Cinder.Mobile;
using Cinder.Network;
using Cinder.Sidecar;
using FluentAssertions;
using Xunit;

namespace Cinder.Libs.Tests;

/// <summary>
/// <c>PcapSidecar</c> and <c>MobileBackupSidecar</c> drive Python workers that are not shipped
/// (<c>parsers/network</c> and <c>parsers/mobile</c> do not exist). Starting Python on a missing
/// module dies on import, and the caller saw only "Sidecar process ended." They now say what is
/// actually wrong, before any process is started.
/// </summary>
public sealed class SidecarAvailabilityTests : IDisposable
{
    private readonly string _parsers = Directory.CreateTempSubdirectory("cinder-parsers").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_parsers, recursive: true); } catch { }
    }

    [Fact]
    public void Pcap_sidecar_reports_that_its_worker_is_not_available()
    {
        PcapSidecar.IsAvailable(_parsers).Should().BeFalse();

        var act = () => PcapSidecar.DefaultSidecar(_parsers);

        act.Should().Throw<SidecarException>()
            .WithMessage("*not available*").WithMessage("*network/pcap_worker.py*").WithMessage($"*{_parsers}*");
    }

    [Fact]
    public void Mobile_sidecar_reports_that_its_worker_is_not_available()
    {
        MobileBackupSidecar.IsAvailable(_parsers).Should().BeFalse();

        var act = () => MobileBackupSidecar.DefaultSidecar(_parsers);

        act.Should().Throw<SidecarException>()
            .WithMessage("*not available*").WithMessage("*mobile/mobile_worker.py*");
    }

    [Fact]
    public void A_worker_that_is_present_is_reported_available()
    {
        Directory.CreateDirectory(Path.Combine(_parsers, "network"));
        File.WriteAllText(Path.Combine(_parsers, "network", "pcap_worker.py"), "# placeholder");
        Directory.CreateDirectory(Path.Combine(_parsers, "mobile"));
        File.WriteAllText(Path.Combine(_parsers, "mobile", "mobile_worker.py"), "# placeholder");

        PcapSidecar.IsAvailable(_parsers).Should().BeTrue();
        MobileBackupSidecar.IsAvailable(_parsers).Should().BeTrue();
    }
}
