using System.Diagnostics;
using System.Globalization;
using Cinder.Imaging;

namespace Cinder.Cli;

/// <summary>
/// <c>cinder-cli image</c>: make, check and convert disk images, and list the drives to make them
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

    private static readonly string[] CommonOptions = ["--to", "--format", "--examiner", "--compression", "--segment-mib"];
    private static readonly string[] CommonFlags = ["--overwrite", "--quiet"];

    public static IReadOnlyList<CliCommand> Commands { get; } =
    [
        new("image", "<source> --to <file> [options]", """
            image a disk, partition or file
                <source> is a device (\\.\PhysicalDrive1, /dev/sdb) or a file. An E01, AFF4, VHD, VHDX or
                split raw image is read as the disk it holds. To image a file called "list", write ./list.
                --format raw|e01|aff4|vhd|vhdx   default: from the extension of --to, otherwise raw
                --examiner <name>                default: the name of the user
                --compression <0-9>              E01 and AFF4: 0 stores, 1 is the default
                --segment-mib <n>                E01: size of each segment file
                --case, --evidence, --description, --notes <text>
                --retries <n>                    how often a failed read is tried again (default 2)
                --stop-after <MiB>               give up after this many unreadable MiB in a row
                                                 (default 64; 0 never gives up)
                --no-verify                      do not read the finished image back
                --keep-partial                   keep the unfinished image when stopped
                --resume                         continue an unfinished raw image
                --overwrite, --quiet             replace an existing image; no progress
                exit 0 = done, nothing to report, 1 = done, with warnings or a failed check, 2 = not done
            """, ImageAsync)
        {
            Positionals = 1,
            Options = [.. CommonOptions, "--case", "--evidence", "--description", "--notes", "--retries", "--stop-after"],
            Flags = [.. CommonFlags, "--no-verify", "--keep-partial", "--resume"],
            Required = ["--to"],
        },
        new("image convert", "<image> --to <file> [--format, --examiner, --compression, --segment-mib, --overwrite, --quiet]",
            "change the format of an image. Options and exit codes as for image", ConvertAsync)
            { Positionals = 1, Options = CommonOptions, Flags = CommonFlags, Required = ["--to"] },
        new("image verify", "<image> [--quiet]", "compare an image with its recorded hash. Exit codes as for image", VerifyAsync)
            { Positionals = 1, Flags = ["--quiet"] },
        new("image list", "", "list the drives of this computer", (_, c) => Task.FromResult(List(c.Out, c.ListDrives))),
    ];

    private const string HowToReplace = "add --overwrite";
    private const string HowToContinue = "Run the same command with --resume to read what is missing.";

    private static async Task<int> ImageAsync(CliArguments o, CliContext context)
    {
        var (_, output, error, ct) = context;
        var target = o.Value("--to")!;
        var job = new ImageJob(o[0], target, FormatOf(o, target),
            CompressionLevel: Number(o, "--compression", 1, 0, 9),
            SegmentSizeMiB: Number(o, "--segment-mib", 2048, 1, int.MaxValue),
            CaseNumber: o.Value("--case"),
            EvidenceNumber: o.Value("--evidence"),
            ExaminerName: o.Value("--examiner") ?? Environment.UserName,
            Description: o.Value("--description"),
            Notes: o.Value("--notes"),
            ReadErrorRetries: Number(o, "--retries", 2, 0, 100),
            Overwrite: o.Has("--overwrite"),
            AbortAfterUnreadableMiB: o.Value("--stop-after") is null ? null : Number(o, "--stop-after", 0, 0, int.MaxValue),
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

    private static async Task<int> ConvertAsync(CliArguments o, CliContext context)
    {
        var (_, output, error, ct) = context;
        var target = o.Value("--to")!;
        var format = FormatOf(o, target);
        try
        {
            var r = await ImageConverter.ConvertAsync(o[0], target, format, o.Value("--examiner") ?? Environment.UserName,
                Number(o, "--compression", 1, 0, 9), Number(o, "--segment-mib", 2048, 1, int.MaxValue),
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

    private static async Task<int> VerifyAsync(CliArguments o, CliContext context)
    {
        var (_, output, error, ct) = context;
        try
        {
            var v = await EvidenceVerifier.VerifyAsync(o[0], ProgressTo(error, o), ct).ConfigureAwait(false);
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
            error.WriteLine($"cinder: could not verify {o[0]}: {ex.Message}");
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
    private static ImageFormat FormatOf(CliArguments o, string target)
    {
        ImageFormat? named = Path.GetExtension(target).ToLowerInvariant() switch
        {
            ".e01" => ImageFormat.Ewf,
            ".aff4" or ".af4" => ImageFormat.Aff4,
            ".vhd" => ImageFormat.Vhd,
            ".vhdx" => ImageFormat.Vhdx,
            _ => null,
        };
        if (o.Value("--format") is not { } asked)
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
            _ => throw new CliUsageException($"\"{asked}\" is not an image format"),
        };
        return named is null || named == format ? format
            : throw new CliUsageException($"--format {asked} does not fit the name {Path.GetFileName(target)}");
    }

    private static LineProgress? ProgressTo(TextWriter error, CliArguments o) => o.Has("--quiet") ? null : new LineProgress(error);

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

    private static int Number(CliArguments a, string name, int fallback, int min, int max)
    {
        if (a.Value(name) is not { } text)
        {
            return fallback;
        }
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max
            ? n
            : throw new CliUsageException($"{name} takes a whole number {(max == int.MaxValue ? $"of {min} or more" : $"from {min} to {max}")}, not \"{text}\"");
    }
}
