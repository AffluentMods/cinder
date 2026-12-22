using System.Globalization;
using Cinder.Core.Diagnostics;
using Cinder.Core.Evidence;

namespace Cinder.App.ViewModels.Tools;

// ===================== Email (.msg, .eml, .mbox, .pst, .ost) =====================

public sealed partial class EmailTool
{
    private const int RowBudget = 50_000;

    protected override Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct) =>
        Task.Run(() => Parse(evidencePath, ct), ct);

    private static ParseResult Parse(string path, CancellationToken ct)
    {
        var rows = new List<object>();
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".msg":
                rows.Add(ParseMsg(path));
                return new ParseResult(rows);
            case ".eml":
                rows.Add(ParseEml(path));
                return new ParseResult(rows);
            case ".mbox":
                using (var reader = new StreamReader(path))
                {
                    var truncated = ReadMbox(reader, Path.GetFileName(path), rows, RowBudget, ct);
                    if (rows.Count == 0 && new FileInfo(path).Length > 0)
                    {
                        throw new InvalidOperationException(
                            $"{Path.GetFileName(path)} has no messages in it. An MBOX file starts each message with a line that begins \"From \".");
                    }
                    return new ParseResult(rows, truncated);
                }
            case ".pst":
            case ".ost":
                return ReadPst(ResolvePython(), path, RowBudget, ct);
            default:
                throw new InvalidOperationException(
                    $"Email reads .msg, .eml, .mbox, .pst and .ost files. {Path.GetFileName(path)} is none of these.");
        }
    }

    private static object ParseMsg(string path)
    {
        using var msg = new MsgReader.Outlook.Storage.Message(path);
        return Row(Path.GetFileName(path),
            msg.GetEmailSender(false, false) ?? "",
            msg.GetEmailRecipients(MsgReader.Outlook.RecipientType.To, false, false) ?? "",
            msg.GetEmailRecipients(MsgReader.Outlook.RecipientType.Cc, false, false) ?? "",
            msg.Subject ?? "",
            msg.SentOn?.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture) ?? "",
            msg.ReceivedOn?.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture) ?? "",
            new FileInfo(path).Length,
            msg.Attachments?.Count);
    }

    private static object ParseEml(string path)
    {
        using var fs = File.OpenRead(path);
        var msg = MsgReader.Mime.Message.Load(fs);
        // DateSent is DateTime.MinValue when the header is absent or unparseable.
        var sent = msg.Headers.DateSent == default
            ? ""
            : msg.Headers.DateSent.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture);
        return Row(Path.GetFileName(path),
            msg.Headers.From?.Address ?? "",
            string.Join(", ", (msg.Headers.To ?? []).Select(t => t.Address)),
            string.Join(", ", (msg.Headers.Cc ?? []).Select(t => t.Address)),
            msg.Headers.Subject ?? "",
            sent,
            "",
            new FileInfo(path).Length,
            null);
    }

    /// <summary>
    /// One row per message in an MBOX, from its headers. "Sent" is the Date header exactly as
    /// the message carries it, time zone included, so nothing is reinterpreted. Returns true
    /// when the mailbox holds more messages than <paramref name="budget"/>.
    /// </summary>
    internal static bool ReadMbox(TextReader reader, string source, List<object> rows, int budget, CancellationToken ct) =>
        RowBudgets.Take(MboxHeaderReader.ReadMessages(reader, ct), budget, rows, headers => Row(source,
            MboxHeaderReader.Get(headers, "From"),
            MboxHeaderReader.Get(headers, "To"),
            MboxHeaderReader.Get(headers, "Cc"),
            MboxHeaderReader.Get(headers, "Subject"),
            MboxHeaderReader.Get(headers, "Date"),
            "",
            null,
            null));

    // "sent" is when the sender's side says it was sent; "received" is when the mailbox took it
    // in, which only Outlook formats record.
    private static object Row(string source, string from, string to, string cc, string subject, string sent, string received,
                              long? sizeBytes, int? attachments) => new
                              {
                                  Source = source,
                                  From = from,
                                  To = to,
                                  Cc = cc,
                                  Subject = subject,
                                  Sent = sent,
                                  Received = received,
                                  SizeBytes = sizeBytes,
                                  Attachments = attachments,
                              };

    // Every folder and item is asked for on its own, so one that is damaged costs only itself,
    // and each one passed over is reported: "_unread" for a folder, "_damaged" for an item.
    private const string PstScript = """
import json, sys
try:
    import pypff
except ImportError:
    print(json.dumps({"_missing": True}), flush=True)
    sys.exit(0)

def emit(rec):
    print(json.dumps(rec), flush=True)

def when(t):
    return t.strftime("%Y-%m-%d %H:%M:%SZ") if t else ""

def walk(folder, path):
    where = path or "/"
    try:
        count = folder.number_of_sub_messages
    except Exception as ex:
        emit({"_unread": where, "why": str(ex)})
        count = 0
    for i in range(count):
        try:
            m = folder.get_sub_message(i)
            rec = {
                "folder": where,
                "subject": m.subject or "",
                "sender_name": m.sender_name or "",
                "sent": when(m.client_submit_time),
                "received": when(m.delivery_time),
            }
            try:
                rec["attachments"] = m.number_of_attachments
            except Exception:
                pass
        except Exception as ex:
            rec = {"_damaged": where, "why": str(ex)}
        emit(rec)
    try:
        count = folder.number_of_sub_folders
    except Exception as ex:
        emit({"_unread": where, "why": "its subfolders could not be listed: " + str(ex)})
        count = 0
    for i in range(count):
        name = "(folder %d)" % (i + 1)
        try:
            child = folder.get_sub_folder(i)
            name = child.name or "(unnamed)"
            walk(child, path + "/" + name)
        except Exception as ex:
            emit({"_unread": path + "/" + name, "why": str(ex)})

pff = pypff.file()
pff.open(sys.argv[1])
walk(pff.get_root_folder(), "")
pff.close()
""";

    /// <summary>
    /// PST / OST through the Python <c>libpff-python</c> binding: a short script walks every
    /// folder and prints one JSON object per item. Its exit code and stderr are checked, so a
    /// corrupt or unsupported file is an error with the reader's own message, not an empty grid.
    /// Folders and items the reader could not open are recorded as gaps.
    /// </summary>
    internal static ParseResult ReadPst(string python, string path, int budget, CancellationToken ct)
    {
        var rows = new List<object>();
        var skips = new ScanCompleteness();
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = python,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(python) ?? "",
        };
        // "-c" puts the current folder first on the import path, where a json.py planted in an
        // evidence folder would be run. Python 3.11 and later leave it out when this is set.
        psi.Environment["PYTHONSAFEPATH"] = "1";
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(PstScript);
        psi.ArgumentList.Add(Path.GetFullPath(path));

        using var p = System.Diagnostics.Process.Start(psi)
            ?? throw new InvalidOperationException("Could not start Python. Install Python 3.12 or later, then try again.");
        // Drained concurrently: a child that fills an unread stderr pipe blocks forever.
        var stderrTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
        bool truncated;
        // Stopping must work even while the script is silent (opening a large PST): killing the
        // process ends the stream, which unblocks ReadLine below.
        using var stop = ct.Register(() => KillQuietly(p));
        try
        {
            truncated = ReadPstLines(p.StandardOutput, Path.GetFileName(path), rows, skips, budget, ct);
            if (truncated)
            {
                KillQuietly(p);
            }
            p.WaitForExit();
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            KillQuietly(p);
            throw;
        }

        var stderr = stderrTask.GetAwaiter().GetResult();
        if (!truncated && p.ExitCode != 0)
        {
            var why = $"The PST reader stopped with exit code {p.ExitCode}. {LastLine(stderr)}".TrimEnd();
            if (rows.Count == 0)
            {
                throw new InvalidOperationException(why);
            }
            skips.Add(ScanGapKind.Damaged, Path.GetFileName(path), why);
            return new ParseResult(rows, Truncated: true, Completeness: skips,
                TruncationReason: $"{why} Showing the {rows.Count:N0} items read before that; later ones, if there are any, are not shown.");
        }
        return new ParseResult(rows, truncated, Completeness: skips);
    }

    /// <summary>
    /// Reads the script's output. Returns true when there were more items than
    /// <paramref name="budget"/>. PST rows never have recipients, because the reader does not
    /// offer them.
    /// </summary>
    internal static bool ReadPstLines(
        TextReader output, string file, List<object> rows, ScanCompleteness skips, int budget, CancellationToken ct)
    {
        while (output.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            System.Text.Json.JsonDocument doc;
            try
            {
                doc = System.Text.Json.JsonDocument.Parse(line);
            }
            catch (System.Text.Json.JsonException ex)
            {
                skips.Add(ScanGapKind.Damaged, file, $"the reader's output for one item could not be understood: {ex.Message}");
                continue;
            }
            using (doc)
            {
                var root = doc.RootElement;
                string Field(string name) => root.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";
                if (root.TryGetProperty("_missing", out _))
                {
                    throw new InvalidOperationException(
                        "Reading PST and OST files needs the optional libpff-python package. " +
                        "Install it with:  python -m pip install libpff-python  and then run this again.");
                }
                if (root.TryGetProperty("_unread", out _))
                {
                    skips.Add(ScanGapKind.UnreadFolder, $"{file}: {Field("_unread")}", Field("why"));
                    continue;
                }
                if (rows.Count >= budget)
                {
                    return true;
                }
                if (root.TryGetProperty("_damaged", out _))
                {
                    skips.Add(ScanGapKind.Damaged, $"{file}: {Field("_damaged")}", Field("why"));
                    rows.Add(Row(Field("_damaged"), "", "", "", $"(this item could not be read: {Field("why")})", "", "", null, null));
                    continue;
                }
                rows.Add(Row(Field("folder"), Field("sender_name"), "", "", Field("subject"), Field("sent"), Field("received"), null,
                    root.TryGetProperty("attachments", out var a) && a.TryGetInt32(out var n) ? n : null));
            }
        }
        ct.ThrowIfCancellationRequested();
        return false;
    }

    private static void KillQuietly(System.Diagnostics.Process p)
    {
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Already gone.
        }
    }

    /// <summary>The last non-empty line of a traceback: the part that names the actual error.</summary>
    internal static string LastLine(string? text) =>
        (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";

    private static string ResolvePython()
    {
        var venv = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cinder", "venv");
        var local = OperatingSystem.IsWindows()
            ? Path.Combine(venv, "Scripts", "python.exe")
            : Path.Combine(venv, "bin", "python");
        if (File.Exists(local)) return local;

        // Absolute path, not a bare name — see ExecutableResolver for why that matters here.
        return ExecutableResolver.ResolveRequired(
            OperatingSystem.IsWindows() ? "python.exe" : "python3",
            "Install Python 3.12+ and make sure it is on PATH.");
    }
}
