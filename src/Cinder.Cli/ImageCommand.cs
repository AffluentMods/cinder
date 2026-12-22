using System.Diagnostics;
using System.Globalization;
using Cinder.Imaging;

namespace Cinder.Cli;

/// <summary>
/// <c>cinder image</c>: make, check and convert disk images, and list the drives to make them
/// from. The same code as the Acquire screens of the app, with the same refusals and warnings.
///
/// <para>The exit code is for scripts. <see cref="ExitOk"/>: done, and nothing to add.
/// <see cref="ExitReservations"/>: there is a result, but not a clean one: unreadable sectors,
/// a damaged source, a check that failed or was stopped, a hash that does not match.
/// <see cref="ExitFailed"/>: no complete image, or nothing that could be verified.</para>
/// </summary>
public static class ImageCommand
{
    public const int ExitOk = 0;
    public const int ExitReservations = 1;
    public const int ExitFailed = 2;

    public const string Usage = """
        usage:
          cinder image <source> --to <file> [options]        image a disk, partition or file
          cinder image convert <image> --to <file> [options] change the format of an image
          cinder image verify <image>                        compare an image with its recorded hash
          cinder image list                                  list the drives of this computer

        <source> is a device (\\.\PhysicalDrive1, /dev/sdb) or a file. An E01, AFF4, VHD, VHDX or split
        raw image is read as the disk it holds. To image a file called "list", write ./list.

        options for both:
          --format raw|e01|aff4|vhd|vhdx   default: from the extension of --to, otherwise raw
          --examiner <name>                default: the name of the user
          --compression <0-9>              E01 and AFF4: 0 stores, 1 is the default
          --segment-mib <n>                E01: size of each segment file
          --overwrite                      replace an existing image
          --quiet                          no progress
        options for imaging:
          --case <text>  --evidence <text>  --description <text>  --notes <text>
          --retries <n>                    how often a failed read is tried again (default 2)
          --stop-after <MiB>               give up after this many unreadable MiB in a row
                                           (default 64; 0 never gives up)
          --no-verify                      do not read the finished image back
          --keep-partial                   keep the unfinished image when stopped
          --resume                         continue an unfinished raw image

        exit codes:
          0  done, nothing to report    1  done, with warnings or a failed check    2  not done
        """;

    private const string HowToReplace = "add --overwrite";
    private const string HowToContinue = "Run the same command with --resume to read what is missing.";

    /// <param name="args">What follows <c>image</c> on the command line.</param>
    /// <param name="output">Results.</param>
    /// <param name="error">Progress, refusals and failures.</param>
    /// <param name="ct">Stops the job in an orderly way.</param>
    /// <param name="listDrives">Asks the system for its drives; replaced in tests.</param>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct = default,
        Func<IReadOnlyList<BlockDevice>>? listDrives = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        try
        {
            switch (args.FirstOrDefault())
            {
                case null:
                    error.WriteLine(Usage);
                    return ExitFailed;
                case "-h" or "--help":
                    output.WriteLine(Usage);
                    return ExitOk;
                case "list":
                    Options.Parse(args[1..], [], [], paths: 0);
                    return List(output, listDrives ?? BlockDevices.List);
                case "verify":
                    return await VerifyAsync(Options.Parse(args[1..], [], ["--quiet"], paths: 1), output, error, ct).ConfigureAwait(false);
                case "convert":
                    return await ConvertAsync(Options.Parse(args[1..], CommonValues, CommonFlags, paths: 1), output, error, ct).ConfigureAwait(false);
                default:
                    return await ImageAsync(
                        Options.Parse(args, [.. CommonValues, "--case", "--evidence", "--description", "--notes", "--retries", "--stop-after"],
                            [.. CommonFlags, "--no-verify", "--keep-partial", "--resume"], paths: 1),
                        output, error, ct).ConfigureAwait(false);
            }
        }
        catch (UsageException ex)
        {
            error.WriteLine($"cinder: {ex.Message} Run \"cinder image --help\".");
            return ExitFailed;
        }
    }

    private static readonly string[] CommonValues = ["--to", "--format", "--examiner", "--compression", "--segment-mib"];
    private static readonly string[] CommonFlags = ["--overwrite", "--quiet"];

    private static async Task<int> ImageAsync(Options o, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var target = o.Required("--to");
        var job = new ImageJob(o.Path, target, FormatOf(o, target),
            CompressionLevel: o.Number("--compression", 1, 0, 9),
            SegmentSizeMiB: o.Number("--segment-mib", 2048, 1, int.MaxValue),
            CaseNumber: o["--case"],
            EvidenceNumber: o["--evidence"],
            ExaminerName: o["--examiner"] ?? Environment.UserName,
            Description: o["--description"],
            Notes: o["--notes"],
            ReadErrorRetries: o.Number("--retries", 2, 0, 100),
            Overwrite: o.Has("--overwrite"),
            AbortAfterUnreadableMiB: o["--stop-after"] is null ? null : o.Number("--stop-after", 0, 0, int.MaxValue),
            VerifyAfter: !o.Has("--no-verify"),
            KeepPartialOnStop: o.Has("--keep-partial"),
            Resume: o.Has("--resume"));
        try
        {
            var r = await new InProcessImager().ImageAsync(job, ProgressTo(error, o), ct).ConfigureAwait(false);
            output.WriteLine($"Image complete: {r.BytesWritten:N0} bytes written to {target}");
            WriteHashes(output, r);
            if (ImagingText.Check(r.OutputCheck) is { } check)
            {
                output.WriteLine(check);
            }
            foreach (var note in ImagingText.Notes(r, job.Format))
            {
                output.WriteLine(note);
            }
            var clean = r is { BadSectors: 0, SourceDamagedChunks: 0, SourceLength: not null, OutputPlaceNote: null }
                && r.SourceUnreadableRanges is null or { Count: 0 }
                && r.OutputCheck?.Status is null or OutputCheckStatus.NotRequested or OutputCheckStatus.Matched;
            return clean ? ExitOk : ExitReservations;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error.WriteLine(ImagingText.Stopped(target, HowToContinue));
            return ExitFailed;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            error.WriteLine(ImagingText.Failure(ex, target, HowToReplace, HowToContinue));
            return ExitFailed;
        }
    }

    private static async Task<int> ConvertAsync(Options o, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var target = o.Required("--to");
        var format = FormatOf(o, target);
        try
        {
            var r = await ImageConverter.ConvertAsync(o.Path, target, format, o["--examiner"] ?? Environment.UserName,
                o.Number("--compression", 1, 0, 9), o.Number("--segment-mib", 2048, 1, int.MaxValue),
                progress: ProgressTo(error, o), ct: ct, overwrite: o.Has("--overwrite")).ConfigureAwait(false);
            output.WriteLine($"Converted: {r.Image.BytesWritten:N0} bytes written to {target}");
            WriteHashes(output, r.Image);
            foreach (var line in ImagingText.Conversion(r, format))
            {
                output.WriteLine(line);
            }
            var clean = r.MatchesRecorded == true && r.SourceMatchesRecorded != false && r.SourceWarnings is null or { Count: 0 }
                && r.Image.BadSectors == 0 && r.Image.SourceUnreadableRanges is null or { Count: 0 };
            return clean ? ExitOk : ExitReservations;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error.WriteLine("Stopped. The unfinished output was deleted.");
            return ExitFailed;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            error.WriteLine(ImagingText.Failure(ex, target, HowToReplace, ""));
            return ExitFailed;
        }
    }

    private static async Task<int> VerifyAsync(Options o, TextWriter output, TextWriter error, CancellationToken ct)
    {
        try
        {
            var v = await EvidenceVerifier.VerifyAsync(o.Path, ProgressTo(error, o), ct).ConfigureAwait(false);
            foreach (var line in ImagingText.Verdict(v))
            {
                output.WriteLine(line);
            }
            output.WriteLine();
            output.WriteLine(ImagingText.Details(v));
            return v.Verdict switch
            {
                // A warning is about something the hash does not show, so it is not a clean pass.
                ImageVerdict.Verified => v.Warnings.Count == 0 ? ExitOk : ExitReservations,
                ImageVerdict.Failed => ExitReservations,
                _ => ExitFailed,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error.WriteLine("Stopped before the whole image was read. Nothing was verified.");
            return ExitFailed;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            error.WriteLine($"cinder: could not verify {o.Path}: {ex.Message}");
            return ExitFailed;
        }
    }

    private static int List(TextWriter output, Func<IReadOnlyList<BlockDevice>> drives)
    {
        var found = drives();
        foreach (var d in found)
        {
            output.WriteLine(string.Join("  ", new[]
            {
                d.Path,
                d.SizeBytes is { } size ? $"{size:N0} bytes" : "no size",
                d.Model ?? "unknown model",
                "serial " + (d.Serial ?? "not reported"),
                d.Bus,
                d.ReadOnly == true ? "read-only" : null,
                d.IsSystemDisk ? "SYSTEM DISK" : null,
            }.Where(s => s is not null)));
        }
        if (found.Count == 0)
        {
            output.WriteLine("No drives were found.");
        }
        return ExitOk;
    }

    private static void WriteHashes(TextWriter output, ImageJobResult r)
    {
        output.WriteLine($"md5       {r.Md5}");
        output.WriteLine($"sha1      {r.Sha1}");
        output.WriteLine($"sha256    {r.Sha256}");
    }

    /// <summary>
    /// The format asked for, or the one the output name stands for. The two must not disagree:
    /// a raw image called .E01 is refused by whatever opens it next.
    /// </summary>
    private static ImageFormat FormatOf(Options o, string target)
    {
        ImageFormat? named = Path.GetExtension(target).ToLowerInvariant() switch
        {
            ".e01" => ImageFormat.Ewf,
            ".aff4" or ".af4" => ImageFormat.Aff4,
            ".vhd" => ImageFormat.Vhd,
            ".vhdx" => ImageFormat.Vhdx,
            _ => null,
        };
        if (o["--format"] is not { } asked)
        {
            return named ?? ImageFormat.Raw;
        }
        var format = asked.ToLowerInvariant() switch
        {
            "raw" or "dd" => ImageFormat.Raw,
            "e01" or "ewf" => ImageFormat.Ewf,
            "aff4" => ImageFormat.Aff4,
            "vhd" => ImageFormat.Vhd,
            "vhdx" => ImageFormat.Vhdx,
            _ => throw new UsageException($"\"{asked}\" is not an image format."),
        };
        return named is null || named == format ? format
            : throw new UsageException($"--format {asked} does not fit the name {Path.GetFileName(target)}.");
    }

    private static LineProgress? ProgressTo(TextWriter error, Options o) => o.Has("--quiet") ? null : new LineProgress(error);

    /// <summary>One line every few seconds. Written where it happens, so nothing arrives after the result.</summary>
    private sealed class LineProgress(TextWriter error) : IProgress<ImageJobProgress>
    {
        private readonly Stopwatch _since = Stopwatch.StartNew();

        public void Report(ImageJobProgress value)
        {
            if (_since.Elapsed >= TimeSpan.FromSeconds(5) && value.Phase != "done")
            {
                _since.Restart();
                error.WriteLine(ImagingText.Progress(value));
            }
        }
    }

    private sealed class UsageException(string message) : Exception(message);

    /// <summary>
    /// The arguments of one command. An option that is not known is an error: a misspelt
    /// <c>--no-verfy</c> must not be ignored in a job that runs for hours.
    /// </summary>
    private sealed class Options
    {
        private readonly Dictionary<string, string?> _given = new(StringComparer.Ordinal);

        public string Path { get; private init; } = "";
        public string? this[string name] => _given.GetValueOrDefault(name);
        public bool Has(string name) => _given.ContainsKey(name);
        public string Required(string name) => this[name] ?? throw new UsageException($"{name} is missing.");

        public int Number(string name, int fallback, int min, int max)
        {
            if (this[name] is not { } text)
            {
                return fallback;
            }
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max
                ? n
                : throw new UsageException($"{name} takes a whole number {(max == int.MaxValue ? $"of {min} or more" : $"from {min} to {max}")}, not \"{text}\".");
        }

        public static Options Parse(string[] args, string[] values, string[] flags, int paths)
        {
            var given = new Dictionary<string, string?>(StringComparer.Ordinal);
            var rest = new List<string>();
            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i];
                if (!a.StartsWith("--", StringComparison.Ordinal))
                {
                    rest.Add(a);
                    continue;
                }
                string? value = null;
                if (values.Contains(a))
                {
                    value = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                        ? args[++i]
                        : throw new UsageException($"{a} needs a value.");
                }
                else if (!flags.Contains(a))
                {
                    throw new UsageException($"{a} is not an option here.");
                }
                if (!given.TryAdd(a, value))
                {
                    throw new UsageException($"{a} is given twice.");
                }
            }
            if (rest.Count != paths || rest.Exists(string.IsNullOrWhiteSpace))
            {
                throw new UsageException(rest.Count > paths ? $"\"{rest[paths]}\" is one argument too many. Put names with spaces in quotes." : "Say which disk or file.");
            }
            var options = new Options { Path = rest.FirstOrDefault() ?? "" };
            foreach (var (k, v) in given)
            {
                options._given[k] = v;
            }
            return options;
        }
    }
}
