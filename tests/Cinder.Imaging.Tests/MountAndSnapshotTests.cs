using FluentAssertions;
using Xunit;

namespace Cinder.Imaging.Tests;

#pragma warning disable CA1416 // each class belongs to one system; its commands are faked here

/// <summary>
/// Mounting detaches only what it attached, and listing snapshots never confuses "none" with
/// "could not find out". The Windows scripts run in the real PowerShell with stand-ins for the
/// disk commands, so no image is ever attached to this computer.
/// </summary>
public sealed class MountAndSnapshotTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-mnt").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ---- Windows: the real scripts over fake commands ---------------------------------------------

    private const string FakeDisks = """
        function Get-DiskImage { param($ImagePath) [pscustomobject]@{ Attached = (Test-Path "$ImagePath.on"); StorageType = 3; Number = 7 } }
        function Mount-DiskImage { param($ImagePath, $Access) if ($Access -ne 'ReadOnly') { throw 'writable' }; Set-Content "$ImagePath.on" 'x'; 'noise' }
        function Dismount-DiskImage { param($ImagePath) Remove-Item "$ImagePath.on" }
        function Get-Disk { param($Number) [pscustomobject]@{ IsReadOnly = -not (Test-Path "$($env:CINDER_IMAGE_PATH).rw") } }
        function Get-Partition { [CmdletBinding()] param($DiskNumber) if ($DiskNumber -eq 7 -and -not (Test-Path "$($env:CINDER_IMAGE_PATH).empty")) { 1, 2, 3 } }
        function Get-Volume { [CmdletBinding()] param([Parameter(ValueFromPipeline)]$InputObject) process {
            if ($InputObject -eq 1) { [pscustomobject]@{ DriveLetter = [char]0; Path = '\\?\Volume{one}\' } }
            if ($InputObject -eq 2) { [pscustomobject]@{ DriveLetter = [char]'X'; Path = '\\?\Volume{two}\' } }
            if ($InputObject -eq 3) { [pscustomobject]@{ DriveLetter = [char]'Y'; Path = '\\?\Volume{three}\' } } } }
        function Start-Sleep { }

        """;

    private static WindowsImageMounter FakeWindows() =>
        new((script, path, ct) => WindowsImageMounter.RunPowerShellAsync(FakeDisks + script, path, ct));

    private string Image => Path.Combine(_dir, "it's a disk.vhdx");
    private bool Attached => File.Exists(Image + ".on");

    [Fact]
    public async Task Windows_mount_reports_every_volume_and_unmounts_again()
    {
        if (!OperatingSystem.IsWindows()) return;
        var mounter = FakeWindows();

        var mounted = await mounter.MountReadOnlyAsync(Image);
        mounted.MountPoint.Should().Be(@"X:\");
        mounted.MountPoints.Should().Equal(@"X:\", @"Y:\", @"\\?\Volume{one}\");
        Attached.Should().BeTrue();

        await mounter.UnmountAsync(mounted);
        Attached.Should().BeFalse();
        var again = () => mounter.UnmountAsync(mounted);
        await again.Should().ThrowAsync<InvalidOperationException>("it is not ours any more");
    }

    [Theory]
    [InlineData(".rw", "*read-only*")]
    [InlineData(".empty", "*no volume*")]
    public async Task A_windows_mount_that_fails_after_attaching_detaches(string state, string message)
    {
        if (!OperatingSystem.IsWindows()) return;
        File.WriteAllText(Image + state, "");

        var act = () => FakeWindows().MountReadOnlyAsync(Image);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(message);
        Attached.Should().BeFalse();
    }

    [Fact]
    public async Task An_image_somebody_else_attached_is_refused_and_left_attached()
    {
        if (!OperatingSystem.IsWindows()) return;
        File.WriteAllText(Image + ".on", "somebody else");

        var act = () => FakeWindows().MountReadOnlyAsync(Image);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already attached*");
        Attached.Should().BeTrue();

        var foreign = () => FakeWindows().UnmountAsync(new MountedImage(Image, @"X:\", "DiskImage:" + Image, DateTimeOffset.UtcNow));
        await foreign.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not mounted by this run*");
        Attached.Should().BeTrue();
    }

    [Fact]
    public async Task Stopping_a_windows_mount_never_leaves_the_image_attached()
    {
        using var cts = new CancellationTokenSource();
        var scripts = new List<string>();
        var mounter = new WindowsImageMounter((script, _, ct) =>
        {
            scripts.Add(script);
            if (script == WindowsImageMounter.AttachScript)
            {
                ct.CanBeCanceled.Should().BeFalse("half an attach cannot be undone reliably");
                cts.Cancel();
                return Task.FromResult("attached\r\n");
            }
            ct.ThrowIfCancellationRequested();
            return Task.FromResult("");
        });

        var act = () => mounter.MountReadOnlyAsync(@"C:\x.vhdx", cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        scripts.Should().Equal(WindowsImageMounter.AttachScript, WindowsImageMounter.DescribeScript, WindowsImageMounter.DetachScript);
    }

    [Fact]
    public async Task A_detach_that_fails_is_said_out_loud()
    {
        var mounter = new WindowsImageMounter((script, _, _) =>
            script == WindowsImageMounter.AttachScript ? Task.FromResult("attached")
            : throw new InvalidOperationException(script == WindowsImageMounter.DetachScript ? "in use" : "no answer"));
        var act = () => mounter.MountReadOnlyAsync(@"C:\x.vhdx");
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no answer*in use*STILL ATTACHED*");
    }

    // ---- Linux --------------------------------------------------------------------------------------

    private static LinuxLoopMounter.CommandResult Result(int exit, string output = "") => new(exit, output, exit == 0 ? "" : "failed");

    [Theory]
    [InlineData("/evidence/disk.dd", true)]
    [InlineData("/somebody/elses.dd", false)]
    public async Task A_loop_device_unmounted_by_hand_is_released_only_while_it_holds_our_image(string backing, bool released)
    {
        var calls = new List<string>();
        var mounter = new LinuxLoopMounter(Path.Combine(_dir, "mnt"), (file, args, _) =>
        {
            calls.Add(file + " " + string.Join(' ', args));
            return Task.FromResult((file, args[0]) switch
            {
                ("losetup", "--read-only") => Result(0, "/dev/loop4\n"),
                ("losetup", "-n") => Result(0, Path.GetFullPath(backing) + "\n"),
                ("umount", _) or ("findmnt", _) => Result(1),
                _ => Result(0),
            });
        });
        var mounted = await mounter.MountReadOnlyAsync("/evidence/disk.dd");
        await mounter.UnmountAsync(mounted);

        calls.Contains("losetup -d /dev/loop4").Should().Be(released);
        var again = () => mounter.UnmountAsync(mounted);
        await again.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_busy_mount_stays_ours()
    {
        var busy = true;
        var mounter = new LinuxLoopMounter(Path.Combine(_dir, "mnt"), (file, args, _) => Task.FromResult((file, args[0]) switch
        {
            ("losetup", "--read-only") => Result(0, "/dev/loop4\n"),
            ("umount", _) => Result(busy ? 32 : 0),
            _ => Result(0),
        }));
        var mounted = await mounter.MountReadOnlyAsync("/evidence/disk.dd");
        var act = () => mounter.UnmountAsync(mounted);
        await act.Should().ThrowAsync<InvalidOperationException>();
        busy = false;
        await act.Should().NotThrowAsync("it can be tried again");
    }

    // ---- shadow copies --------------------------------------------------------------------------------

    [Fact]
    public async Task Shadow_copies_are_read_from_what_the_script_prints()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string fake = """
            function Get-CimInstance { param($ClassName)
              if ($ClassName -eq 'Win32_Volume') { [pscustomobject]@{ DeviceID = '\\?\Volume{v1}\'; Name = 'C:\' } }
              else {
                [pscustomobject]@{ ID = '{B}'; VolumeName = '\\?\Volume{v1}\'; DeviceObject = '\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy2'; InstallDate = [datetime]::new(2024, 5, 2, 8, 0, 0, [DateTimeKind]::Utc).ToLocalTime(); OriginatingMachine = 'Büro' }
                [pscustomobject]@{ ID = '{A}'; VolumeName = '\\?\Volume{gone}\'; DeviceObject = '\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy1'; InstallDate = $null; OriginatingMachine = $null } } }

            """;
        var printed = await WindowsImageMounter.RunPowerShellAsync(fake + VssEnumerator.Script, "", CancellationToken.None);

        var found = new VssEnumerator(() => printed, () => true).Enumerate();
        found.Should().HaveCount(2);
        found[0].Should().Match<Cinder.Native.ShadowCopy>(s => s.Id == "{B}" && s.Origin == @"C:\"
            && s.CreatedUtc == new DateTimeOffset(2024, 5, 2, 8, 0, 0, TimeSpan.Zero) && s.DevicePath == @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy2");
        found[1].CreatedUtc.Should().BeNull("a time that is not known is not made up");
        found[1].Origin.Should().Be(@"\\?\Volume{gone}\");
        InProcessImager.IsDevicePath(found[0].DevicePath!).Should().BeTrue("the imager takes it as a source");
    }

    [Fact]
    public void No_rights_is_not_no_snapshots()
    {
        var empty = () => new VssEnumerator(() => "", () => false).Enumerate();
        empty.Should().Throw<UnauthorizedAccessException>();
        var refused = () => new VssEnumerator(() => throw new InvalidOperationException("Access denied"), () => false).Enumerate();
        refused.Should().Throw<UnauthorizedAccessException>();
        var broken = () => new VssEnumerator(() => throw new InvalidOperationException("WMI is broken"), () => true).Enumerate();
        broken.Should().Throw<InvalidOperationException>().WithMessage("WMI is broken");
        new VssEnumerator(() => "", () => true).Enumerate().Should().BeEmpty();
    }

    [Fact]
    public void Linux_snapshots_carry_the_time_their_own_system_recorded()
    {
        const string mounts =
            "30 1 0:27 /@ / rw shared:1 - btrfs /dev/sda2 rw\n" +
            "31 30 0:27 /@home /home rw shared:2 - btrfs /dev/sda2 rw\n" +
            "32 30 8:1 / /boot rw shared:3 - ext4 /dev/sda1 rw\n";
        const string lvs = """
            {"report":[{"lv":[
              {"vg_name":"vg","lv_name":"root","lv_path":"/dev/vg/root","origin":"","lv_attr":"owi-aos---","lv_time":"2024-01-01 00:00:00 +0000"},
              {"vg_name":"vg","lv_name":"daily","lv_path":"/dev/vg/daily","origin":"root","lv_attr":"swi-a-s---","lv_time":"2024-05-01 12:00:00 +0200"},
              {"vg_name":"vg","lv_name":"thin1","lv_path":"/dev/vg/thin1","origin":"thin","lv_attr":"Vwi---tz-k","lv_time":""},
              {"vg_name":"vg","lv_name":"thin","lv_path":"/dev/vg/thin","origin":"","lv_attr":"Vwi-aotz--","lv_time":""},
              {"vg_name":"vg","lv_name":"cached","lv_path":"/dev/vg/cached","origin":"[cached_corig]","lv_attr":"Cwi-aoC---","lv_time":""}]}]}
            """;
        var calls = new List<string>();
        var linux = new LinuxSnapshotEnumerator((file, args) =>
        {
            calls.Add(file + " " + string.Join(' ', args));
            return file switch
            {
                "btrfs" => (0, "ID 258 gen 12 cgen 12 top level 5 otime 2024-05-01 10:20:30 path snapshots/my daily\n", ""),
                "lvs" => (0, lvs, ""),
                _ => (0, "tank/data@monday\t1714550400\ntank/data@odd\t-\n", ""),
            };
        }, () => mounts);

        var found = linux.Enumerate();
        linux.Problems.Should().BeEmpty();
        found.Select(s => (s.Id, s.Origin)).Should().Equal(
            ("snapshots/my daily", "btrfs /"), ("vg/daily", "lvm vg/root"), ("vg/thin1", "lvm vg/thin"),
            ("tank/data@monday", "zfs tank/data"), ("tank/data@odd", "zfs tank/data"));
        found[0].CreatedUtc.Should().Be(new DateTimeOffset(new DateTime(2024, 5, 1, 10, 20, 30, DateTimeKind.Local)));
        found[1].CreatedUtc.Should().Be(new DateTimeOffset(2024, 5, 1, 10, 0, 0, TimeSpan.Zero));
        found[1].DevicePath.Should().Be("/dev/vg/daily");
        found[2].CreatedUtc.Should().BeNull();
        found[3].CreatedUtc.Should().Be(new DateTimeOffset(2024, 5, 1, 8, 0, 0, TimeSpan.Zero));
        found[4].CreatedUtc.Should().BeNull();
        calls.Count(c => c.StartsWith("btrfs", StringComparison.Ordinal)).Should().Be(1, "two mounts of one file system hold the same snapshots");
    }

    [Fact]
    public void A_linux_tool_that_fails_is_reported_and_one_that_is_missing_is_not()
    {
        var linux = new LinuxSnapshotEnumerator((file, _) => file == "lvs" ? (5, "", "  WARNING: Running as a non-root user.\nmore\n") : null, () => "");
        linux.Enumerate().Should().BeEmpty();
        linux.Problems.Should().ContainSingle().Which.Should().Be("lvs could not list snapshots: WARNING: Running as a non-root user.");
    }
}
