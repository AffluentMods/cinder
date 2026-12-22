using System.Text;
using System.Xml;
using Cinder.Core.Evidence;

namespace Cinder.App.Services;

/// <summary>
/// Reads Windows event logs for the Event log tool and the timeline, and turns a record into
/// text an examiner can use.
///
/// <para>The parser library can label events with its community map files, but Cinder does not
/// ship those. So every event is shown with the data stored in it, unabridged, and the events
/// an examination most often turns on carry a short built-in description of what the event ID
/// means.</para>
/// </summary>
internal static class EventLogText
{
    private const int FileHeaderBytes = 4096;
    private const int ChunkBytes = 65536;

    /// <summary>
    /// The records of one log file, in file order. A damaged record or chunk does not end the
    /// read; it is counted in <paramref name="coverage"/>. A file that is not an event log throws.
    /// </summary>
    public static IEnumerable<evtx.EventRecord> Read(string path, ScanCompleteness coverage, CancellationToken ct)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        AddDamagedChunks(fs, path, coverage, ct);
        fs.Position = 0;
        var log = new evtx.EventLog(fs);
        using var records = log.GetEventRecords().GetEnumerator();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            evtx.EventRecord record;
            try
            {
                if (!records.MoveNext())
                {
                    break;
                }
                record = records.Current;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // What was read stands; what follows this point was not reached.
                coverage.Add(ScanGapKind.Damaged, path, $"reading stopped part-way, so later events are missing: {ex.Message}");
                break;
            }
            yield return record;
        }
        if (log.ErrorRecords.Count > 0)
        {
            var (id, reason) = log.ErrorRecords.First();
            coverage.Add(ScanGapKind.Damaged, path, $"event records that could not be read, the first being record {id}: {reason}", log.ErrorRecords.Count);
        }
    }

    /// <summary>
    /// Counts the 64 KB chunks that hold data but do not start as a chunk must, and a last chunk
    /// that is cut off. The library passes over both without a word.
    /// </summary>
    private static void AddDamagedChunks(FileStream fs, string path, ScanCompleteness coverage, CancellationToken ct)
    {
        Span<byte> head = stackalloc byte[512];
        var damaged = 0;
        for (long at = FileHeaderBytes; at < fs.Length; at += ChunkBytes)
        {
            ct.ThrowIfCancellationRequested();
            fs.Position = at;
            var read = fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            // Chunks that were never used are all zeros, and are not damage.
            var isChunk = head[..read].StartsWith("ElfChnk\0"u8);
            if ((!isChunk && head[..read].ContainsAnyExcept((byte)0)) || (isChunk && fs.Length - at < ChunkBytes))
            {
                damaged++;
            }
        }
        if (damaged > 0)
        {
            coverage.Add(ScanGapKind.Damaged, path, "64 KB sections of the log that are damaged or cut off, with the events in them", damaged);
        }
    }

    /// <summary>The account an event names: the mapped user when there is one, else the recorded security identifier.</summary>
    public static string User(evtx.EventRecord record) =>
        !string.IsNullOrEmpty(record.UserName) ? record.UserName : record.UserId ?? "";

    /// <summary>
    /// The event's stored data as <c>Name=value; Name=value</c>, complete. Line breaks inside a
    /// value are written as <c>\n</c> so one event stays one row.
    /// </summary>
    public static string Data(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return "";
        }
        try
        {
            var text = new StringBuilder(payload.Length);
            using var reader = XmlReader.Create(new StringReader(payload), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                ConformanceLevel = ConformanceLevel.Fragment,
                CheckCharacters = false,   // an event may hold control characters; they are still evidence
            });
            // Name of each open element; a value is written with the nearest name.
            var names = new Stack<string>();
            while (reader.Read())
            {
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                        var name = reader.GetAttribute("Name") ?? reader.LocalName;
                        if (!reader.IsEmptyElement)
                        {
                            names.Push(name);
                        }
                        break;
                    case XmlNodeType.EndElement:
                        names.Pop();
                        break;
                    case XmlNodeType.Text or XmlNodeType.CDATA:
                        if (text.Length > 0)
                        {
                            text.Append("; ");
                        }
                        // Unnamed <Data> values have no label worth repeating.
                        if (names.TryPeek(out var label) && label is not "Data")
                        {
                            text.Append(label).Append('=');
                        }
                        text.Append(OneLine(reader.Value));
                        break;
                }
            }
            return text.ToString();
        }
        catch (XmlException)
        {
            return OneLine(payload);   // not the shape expected: show it as stored
        }
    }

    private static string OneLine(string s) =>
        s.Trim().Replace("\r\n", "\\n", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\n", StringComparison.Ordinal);

    /// <summary>What the event means: from a map when one was loaded, else from the built-in list, else nothing.</summary>
    public static string Description(evtx.EventRecord record) =>
        !string.IsNullOrEmpty(record.MapDescription) ? record.MapDescription : Describe(record.Provider, record.EventId);

    /// <summary>The built-in description of an event, or an empty string. IDs only mean something together with their provider.</summary>
    internal static string Describe(string? provider, int eventId) =>
        provider is not null && Known.TryGetValue((provider, eventId), out var text) ? text : "";

    private const string Security = "Microsoft-Windows-Security-Auditing";
    private const string Services = "Service Control Manager";
    private const string PowerShell = "Microsoft-Windows-PowerShell";
    private const string Tasks = "Microsoft-Windows-TaskScheduler";
    private const string Sysmon = "Microsoft-Windows-Sysmon";
    private const string Sessions = "Microsoft-Windows-TerminalServices-LocalSessionManager";
    private const string Defender = "Microsoft-Windows-Windows Defender";

    private static readonly Dictionary<(string Provider, int Id), string> Known = new(ProviderAndId.Comparer)
    {
        [("Microsoft-Windows-Eventlog", 1102)] = "The Security log was cleared",
        [("Microsoft-Windows-Eventlog", 104)] = "An event log was cleared",
        [("EventLog", 6005)] = "The event log service started (the computer started)",
        [("EventLog", 6006)] = "The event log service stopped (the computer shut down)",
        [("EventLog", 6008)] = "The previous shutdown was unexpected",
        [("Microsoft-Windows-Kernel-General", 1)] = "The system time was changed",
        [("Microsoft-Windows-Kernel-General", 12)] = "Windows started",
        [("Microsoft-Windows-Kernel-General", 13)] = "Windows shut down",

        [(Security, 4616)] = "The system time was changed",
        [(Security, 4624)] = "An account signed in",
        [(Security, 4625)] = "A sign-in failed",
        [(Security, 4634)] = "An account signed out",
        [(Security, 4647)] = "A user started a sign-out",
        [(Security, 4648)] = "A sign-in was attempted with explicit credentials",
        [(Security, 4656)] = "A handle to an object was requested",
        [(Security, 4657)] = "A registry value was changed",
        [(Security, 4660)] = "An object was deleted",
        [(Security, 4663)] = "An object was accessed",
        [(Security, 4670)] = "Permissions on an object were changed",
        [(Security, 4672)] = "Special privileges were assigned to a new sign-in",
        [(Security, 4688)] = "A process was created",
        [(Security, 4689)] = "A process ended",
        [(Security, 4697)] = "A service was installed",
        [(Security, 4698)] = "A scheduled task was created",
        [(Security, 4699)] = "A scheduled task was deleted",
        [(Security, 4700)] = "A scheduled task was enabled",
        [(Security, 4701)] = "A scheduled task was disabled",
        [(Security, 4702)] = "A scheduled task was updated",
        [(Security, 4719)] = "The system audit policy was changed",
        [(Security, 4720)] = "A user account was created",
        [(Security, 4722)] = "A user account was enabled",
        [(Security, 4723)] = "A user tried to change an account's password",
        [(Security, 4724)] = "An account's password reset was attempted",
        [(Security, 4725)] = "A user account was disabled",
        [(Security, 4726)] = "A user account was deleted",
        [(Security, 4728)] = "A member was added to a global security group",
        [(Security, 4732)] = "A member was added to a local security group",
        [(Security, 4738)] = "A user account was changed",
        [(Security, 4740)] = "A user account was locked out",
        [(Security, 4756)] = "A member was added to a universal security group",
        [(Security, 4768)] = "A Kerberos ticket-granting ticket was requested",
        [(Security, 4769)] = "A Kerberos service ticket was requested",
        [(Security, 4771)] = "Kerberos pre-authentication failed",
        [(Security, 4776)] = "Credentials were validated (NTLM)",
        [(Security, 4778)] = "A Remote Desktop session was reconnected",
        [(Security, 4779)] = "A Remote Desktop session was disconnected",
        [(Security, 5140)] = "A network share was accessed",
        [(Security, 5145)] = "A file on a network share was checked for access",

        [(Services, 7034)] = "A service ended unexpectedly",
        [(Services, 7036)] = "A service changed state",
        [(Services, 7040)] = "A service's start type was changed",
        [(Services, 7045)] = "A service was installed",

        [(PowerShell, 4103)] = "PowerShell ran a command (module logging)",
        [(PowerShell, 4104)] = "PowerShell script text was recorded",

        [(Tasks, 106)] = "A scheduled task was registered",
        [(Tasks, 140)] = "A scheduled task was updated",
        [(Tasks, 141)] = "A scheduled task was deleted",
        [(Tasks, 200)] = "A scheduled task started an action",
        [(Tasks, 201)] = "A scheduled task finished an action",

        [(Sessions, 21)] = "A session signed in",
        [(Sessions, 23)] = "A session signed out",
        [(Sessions, 24)] = "A session was disconnected",
        [(Sessions, 25)] = "A session was reconnected",
        [("Microsoft-Windows-TerminalServices-RemoteConnectionManager", 1149)] = "A Remote Desktop connection was made (not proof of a sign-in)",

        [(Defender, 1116)] = "Defender detected malware or unwanted software",
        [(Defender, 1117)] = "Defender acted on malware or unwanted software",
        [(Defender, 5001)] = "Defender real-time protection was turned off",

        [(Sysmon, 1)] = "A process was created",
        [(Sysmon, 2)] = "A process changed a file's creation time",
        [(Sysmon, 3)] = "A network connection was made",
        [(Sysmon, 5)] = "A process ended",
        [(Sysmon, 6)] = "A driver was loaded",
        [(Sysmon, 7)] = "A module was loaded",
        [(Sysmon, 8)] = "A process created a thread in another process",
        [(Sysmon, 10)] = "A process opened another process",
        [(Sysmon, 11)] = "A file was created",
        [(Sysmon, 12)] = "A registry key or value was created or deleted",
        [(Sysmon, 13)] = "A registry value was set",
        [(Sysmon, 14)] = "A registry key or value was renamed",
        [(Sysmon, 15)] = "A file stream was created",
        [(Sysmon, 22)] = "A name was looked up (DNS)",
        [(Sysmon, 23)] = "A file was deleted",
    };

    private sealed class ProviderAndId : IEqualityComparer<(string Provider, int Id)>
    {
        public static readonly ProviderAndId Comparer = new();

        public bool Equals((string Provider, int Id) x, (string Provider, int Id) y) =>
            x.Id == y.Id && string.Equals(x.Provider, y.Provider, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Provider, int Id) key) =>
            HashCode.Combine(key.Id, StringComparer.OrdinalIgnoreCase.GetHashCode(key.Provider));
    }
}
