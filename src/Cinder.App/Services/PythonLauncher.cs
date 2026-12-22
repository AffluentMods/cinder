using System.Diagnostics;
using Cinder.Core.Diagnostics;

namespace Cinder.App.Services;

/// <summary>
/// How Cinder starts Python for the short scripts it carries itself (Volatility's entry point
/// and the PST reader).
///
/// <para><c>python -c</c> puts the current folder at the front of the module search path. Cinder's
/// own current folder is often the evidence folder, so a file called <c>json.py</c> planted there
/// would have run, as the examiner, in place of Python's own module. Python is therefore started
/// in its own folder, and told not to search the current folder at all.</para>
/// </summary>
internal static class PythonLauncher
{
    /// <summary>A ready start record: output captured, no window, and nothing imported from the current folder.</summary>
    public static ProcessStartInfo NewStartInfo() => NewStartInfo(ResolvePython());

    internal static ProcessStartInfo NewStartInfo(string python)
    {
        var psi = new ProcessStartInfo
        {
            FileName = python,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(python)) ?? "",
        };
        // Same as -P, but Python older than 3.11 ignores it where it would refuse -P. The working
        // directory above covers those. -I is not used: it also hides packages installed with
        // "pip install --user", which is how many people install Volatility.
        psi.Environment["PYTHONSAFEPATH"] = "1";
        return psi;
    }

    internal static string ResolvePython()
    {
        // A per-user virtual environment, if one exists, lives here; fall back to PATH otherwise.
        var venv = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cinder", "venv");
        var local = OperatingSystem.IsWindows()
            ? Path.Combine(venv, "Scripts", "python.exe")
            : Path.Combine(venv, "bin", "python");
        if (File.Exists(local)) return local;

        // Resolved to an absolute path rather than handed to Process.Start as a bare name:
        // Windows would otherwise search Cinder's own directory first, so a python.exe sitting
        // beside the portable executable would run in preference to the real interpreter.
        return ExecutableResolver.ResolveRequired(
            OperatingSystem.IsWindows() ? "python.exe" : "python3",
            "Install Python 3.12+ and make sure it is on PATH.");
    }
}
