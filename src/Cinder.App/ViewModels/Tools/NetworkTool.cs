using System.Globalization;
using Cinder.Core.Evidence;
using PacketDotNet;
using SharpPcap;
using SharpPcap.LibPcap;

namespace Cinder.App.ViewModels.Tools;

// ============================================================ NETWORK (PCAP) ========

public sealed partial class NetworkTool
{
    private const int RowBudget = 50_000;

    protected override Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct) =>
        Task.Run(() => Parse(evidencePath, ct), ct);

    /// <summary>
    /// What to tell the examiner when the capture library is not on this computer. Reading a
    /// capture file goes through the same library that captures live traffic: Npcap on Windows,
    /// libpcap elsewhere. Without it the framework reports a DLL that could not be loaded.
    /// </summary>
    internal static string MissingLibraryMessage(bool onWindows) => onWindows
        ? "Npcap is not installed; Cinder needs it to read packet captures. Install Npcap from npcap.com, then open the capture again."
        : "libpcap is not installed; Cinder needs it to read packet captures. Install it with your package manager (the package is usually named libpcap), then open the capture again.";

    /// <summary>
    /// What to say when the file is not a capture. The library's own text is wrapped in its
    /// internal terms ("unable to open offline adapter: …"); only the part after the last
    /// colon, which names the actual problem, is kept.
    /// </summary>
    internal static string NotACaptureMessage(string fileName, string libraryMessage)
    {
        var detail = libraryMessage[(libraryMessage.LastIndexOf(':') + 1)..].Trim().TrimEnd('.');
        return $"{fileName} is not a packet capture Cinder can read" +
               (detail.Length > 0 ? $" ({detail})" : "") +
               ". Network reads .pcap and .pcapng files.";
    }

    /// <summary>True when the failure, at any depth, is a native library that could not be loaded.</summary>
    internal static bool IsMissingLibrary(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// How a read that stopped before the end of the file is reported: as a result that was cut
    /// short, with the number of packets read, never as a complete capture. Returns null when
    /// the capture simply ended.
    /// </summary>
    internal static string? DescribeBrokenEnd(bool endedNormally, int packetsRead, string status) => endedNormally
        ? null
        : packetsRead == 0
            ? $"No packets could be read: the first record is damaged or the file is not a complete capture ({status})."
            : $"Showing the {packetsRead:N0} packets read before a damaged record ({status}). The capture is cut short or corrupt at that point, " +
              "so later packets, if there are any, are not shown. Export and bookmarks cover only the packets shown.";

    private static ParseResult Parse(string path, CancellationToken ct)
    {
        var rows = new List<object>();
        string? brokenEnd = null;
        var truncated = false;
        var skips = new ScanCompleteness();
        try
        {
            using var reader = new CaptureFileReaderDevice(path);
            try
            {
                reader.Open(new DeviceConfiguration());
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !IsMissingLibrary(ex))
            {
                throw new InvalidOperationException(NotACaptureMessage(Path.GetFileName(path), ex.Message), ex);
            }
            int packetIndex = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var status = reader.GetNextPacket(out var capture);
                if (status != GetPacketStatus.PacketRead)
                {
                    // Anything that isn't a successful read ends the walk: an error status
                    // repeats indefinitely rather than advancing. But an error is not the end
                    // of the capture, and the result is marked as cut short when it happens.
                    brokenEnd = DescribeBrokenEnd(status == GetPacketStatus.NoRemainingPackets, packetIndex, status.ToString());
                    break;
                }
                if (rows.Count >= RowBudget)
                {
                    truncated = true;   // this packet is one more than fits, so there is more to see
                    break;
                }
                packetIndex++;

                var raw = capture.GetPacket();
                try
                {
                    var parsed = Packet.ParsePacket(raw.LinkLayerType, raw.Data);
                    var ip = parsed.Extract<IPPacket>();
                    var tcp = parsed.Extract<TcpPacket>();
                    var udp = parsed.Extract<UdpPacket>();
                    var icmp = parsed.Extract<IcmpV4Packet>();
                    var proto = tcp is not null ? "TCP"
                              : udp is not null ? "UDP"
                              : icmp is not null ? "ICMP"
                              : ip?.Protocol.ToString() ?? "?";
                    rows.Add(new
                    {
                        Packet = packetIndex,
                        Time = PacketTime(raw.Timeval.Date),
                        Protocol = proto,
                        Source = ip?.SourceAddress?.ToString() ?? "",
                        SourcePort = (int?)(tcp?.SourcePort ?? udp?.SourcePort),
                        Destination = ip?.DestinationAddress?.ToString() ?? "",
                        DestinationPort = (int?)(tcp?.DestinationPort ?? udp?.DestinationPort),
                        Bytes = raw.Data.Length,
                        TcpFlags = tcp is not null
                            ? $"{(tcp.Synchronize ? "S" : "")}{(tcp.Acknowledgment ? "A" : "")}{(tcp.Finished ? "F" : "")}{(tcp.Reset ? "R" : "")}{(tcp.Push ? "P" : "")}"
                            : "",
                    });
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // It was captured, so it is listed; what it says is not known.
                    skips.Add(ScanGapKind.Damaged, $"{Path.GetFileName(path)}, packet {packetIndex:N0}", ex.Message);
                    rows.Add(new
                    {
                        Packet = packetIndex,
                        Time = PacketTime(raw.Timeval.Date),
                        Protocol = "not decoded",
                        Source = "",
                        SourcePort = (int?)null,
                        Destination = "",
                        DestinationPort = (int?)null,
                        Bytes = raw.Data.Length,
                        TcpFlags = "",
                    });
                }
            }
            reader.Close();
        }
        catch (Exception ex) when (IsMissingLibrary(ex))
        {
            throw new InvalidOperationException(MissingLibraryMessage(OperatingSystem.IsWindows()), ex);
        }
        if (brokenEnd is not null)
        {
            if (rows.Count == 0)
            {
                throw new InvalidOperationException(brokenEnd);
            }
            skips.Add(ScanGapKind.Damaged, Path.GetFileName(path), $"the capture breaks off after packet {rows.Count:N0}");
            return new ParseResult(rows, Truncated: true, TruncationReason: brokenEnd, Completeness: skips);
        }
        return new ParseResult(rows, truncated, Completeness: skips);
    }

    /// <summary>UTC to the microsecond. Packets of one exchange are milliseconds apart, so whole seconds hide their order.</summary>
    private static string PacketTime(DateTime utc) => utc.ToString("yyyy-MM-dd HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
}

// ============================================================ LINUX ARTIFACTS =======

/// <summary>One login-accounting record from a Linux <c>wtmp</c> / <c>btmp</c> / <c>utmp</c> file.</summary>
internal readonly record struct UtmpRecord(string Type, int Pid, string Line, string User, string Host, DateTimeOffset TimeUtc);
