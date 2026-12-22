using System.Globalization;
using Cinder.Core.Diagnostics;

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
                break;
            case ".eml":
                rows.Add(ParseEml(path));
                break;
            case ".mbox":
                using (var reader = new StreamReader(path))
                {
                    rows.AddRange(ReadMbox(reader, Path.GetFileName(path), RowBudget, ct));
                }
                break;
            case ".pst":
            case ".ost":
                ParsePstOst(path, rows, ct);
                break;
            default:
                throw new InvalidOperationException(
                    $"Email reads .msg, .eml, .mbox, .pst and .ost files. {Path.GetFileName(path)} is none of these.");
        }
        return ParseResult.WithBudget(rows, RowBudget);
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
            new FileInfo(path).Length,
            null);
    }

    /// <summary>
    /// One row per message in an MBOX, from its headers. "Sent" is the Date header exactly as
    /// the message carries it, time zone included, so nothing is reinterpreted.
    /// </summary>
    internal static List<object> ReadMbox(TextReader reader, string source, int budget, CancellationToken ct)
    {
        var rows = new List<object>();
        foreach (var headers in MboxHeaderReader.ReadMessages(reader, ct))
        {
            if (rows.Count >= budget) break;
            rows.Add(Row(source,
                MboxHeaderReader.Get(headers, "From"),
                MboxHeaderReader.Get(headers, "To"),
                MboxHeaderReader.Get(headers, "Cc"),
                MboxHeaderReader.Get(headers, "Subject"),
                MboxHeaderReader.Get(headers, "Date"),
                null,
                null));
        }
        return rows;
    }

    private static object Row(string source, string from, string to, string cc, string subject, string sent,
                              long? sizeBytes, int? attachments) => new
                              {
                                  Source = source,
                                  From = from,
                                  To = to,
                                  Cc = cc,
                                  Subject = subject,
                                  Sent = sent,
                                  SizeBytes = sizeBytes,
                                  Attachments = attachments,
                              };

    private const string PstScript = """
import json, sys
try:
    import pypff
except ImportError:
    print(json.dumps({"_missing": True}), flush=True)
    sys.exit(0)

def walk(folder, prefix=""):
    try:
        sub = folder.sub_folders
    except Exception:
        sub = []
    for child in sub:
        name = child.name or "(unnamed)"
        yield from walk(child, prefix + "/" + name)
    try:
        for m in folder.sub_messages:
            try:
                rec = {
                    "folder": prefix or "/",
                    "subject": (m.subject or "")[:200],
                    "sender_name": (m.sender_name or "")[:120],
                    "delivery_time": str(m.delivery_time or ""),
                    "attachments": m.number_of_attachments,
                }
            except Exception as ex:
                rec = {"folder": prefix or "/", "subject": f"<unreadable item: {ex}>", "delivery_time": "", "attachments": 0}
            print(json.dumps(rec), flush=True)
    except Exception:
        pass

pff = pypff.file()
pff.open(sys.argv[1])
root = pff.get_root_folder()
for f in walk(root, ""):
    pass
pff.close()
""";

    /// <summary>
    /// PST / OST through the Python <c>libpff-python</c> binding: a short script walks every
    /// folder and prints one JSON object per item. Its exit code and stderr are checked, so a
    /// corrupt or unsupported file is an error with the reader's own message, not an empty grid.
    /// </summary>
    private static void ParsePstOst(string path, List<object> rows, CancellationToken ct)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = ResolvePython(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(PstScript);
        psi.ArgumentList.Add(path);

        using var p = System.Diagnostics.Process.Start(psi)
            ?? throw new InvalidOperationException("Could not start Python. Install Python 3.12 or later, then try again.");
        // Drained concurrently: a child that fills an unread stderr pipe blocks forever.
        var stderrTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
        var reachedBudget = false;
        // Stopping must work even while the script is silent (opening a large PST): killing the
        // process ends the stream, which unblocks ReadLine below.
        using var stop = ct.Register(() => KillQuietly(p));
        try
        {
            string? line;
            while ((line = p.StandardOutput.ReadLine()) is not null)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line)) continue;
                System.Text.Json.JsonDocument doc;
                try
                {
                    doc = System.Text.Json.JsonDocument.Parse(line);
                }
                catch (System.Text.Json.JsonException)
                {
                    continue;
                }
                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.TryGetProperty("_missing", out _))
                    {
                        throw new InvalidOperationException(
                            "Reading PST and OST files needs the optional libpff-python package. " +
                            "Install it with:  python -m pip install libpff-python  — then run this again.");
                    }
                    rows.Add(Row(
                        root.TryGetProperty("folder", out var f) ? f.GetString() ?? "" : "",
                        root.TryGetProperty("sender_name", out var sn) ? sn.GetString() ?? "" : "",
                        "",
                        "",
                        root.TryGetProperty("subject", out var sj) ? sj.GetString() ?? "" : "",
                        root.TryGetProperty("delivery_time", out var dt) ? dt.GetString() ?? "" : "",
                        null,
                        root.TryGetProperty("attachments", out var a) && a.TryGetInt32(out var n) ? n : null));
                }
                if (rows.Count >= RowBudget)
                {
                    reachedBudget = true;
                    break;
                }
            }
            ct.ThrowIfCancellationRequested();
            if (reachedBudget)
            {
                KillQuietly(p);
            }
            p.WaitForExit();
        }
        catch
        {
            KillQuietly(p);
            throw;
        }

        var stderr = stderrTask.GetAwaiter().GetResult();
        if (!reachedBudget && p.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"The PST reader stopped with exit code {p.ExitCode}. {LastLine(stderr)}".TrimEnd());
        }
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
