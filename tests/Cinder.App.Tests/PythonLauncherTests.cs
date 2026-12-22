using System.Diagnostics;
using Cinder.App.Services;
using FluentAssertions;
using Xunit;

namespace Cinder.App.Tests;

/// <summary>
/// "python -c" searches the current folder first. Cinder's current folder can be the evidence
/// folder, so a json.py planted there ran as the examiner.
/// </summary>
[Collection(nameof(CurrentFolderCollection))]
public sealed class PythonLauncherTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-python").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static ProcessStartInfo? TryNew()
    {
        try
        {
            return PythonLauncher.NewStartInfo();
        }
        catch (FileNotFoundException)
        {
            return null; // no Python on this computer
        }
    }

    [Fact]
    public void Python_is_started_in_its_own_folder_with_the_current_folder_left_out()
    {
        var python = Path.Combine(_dir, "bin", "python");
        var psi = PythonLauncher.NewStartInfo(python);

        psi.WorkingDirectory.Should().Be(Path.Combine(_dir, "bin"));
        psi.Environment["PYTHONSAFEPATH"].Should().Be("1");
    }

    [Fact]
    public async Task A_module_planted_in_the_current_folder_is_not_imported_Async()
    {
        if (TryNew() is not { } psi)
        {
            return;
        }
        var marker = Path.Combine(_dir, "ran.txt");
        await File.WriteAllTextAsync(Path.Combine(_dir, "json.py"), $"open({System.Text.Json.JsonSerializer.Serialize(marker)}, 'w').close()\n");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("import sys, json; print(json.dumps(sys.version_info[:2]))");
        var before = Environment.CurrentDirectory;
        string output;
        try
        {
            Environment.CurrentDirectory = _dir;
            using var p = Process.Start(psi)!;
            output = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
        }
        finally
        {
            Environment.CurrentDirectory = before;
        }

        output.Trim().Should().StartWith("[3,");
        File.Exists(marker).Should().BeFalse("nothing in the current folder may run");
    }
}

/// <summary>Changes the process's current folder, so it never runs beside other tests.</summary>
[CollectionDefinition(nameof(CurrentFolderCollection), DisableParallelization = true)]
public sealed class CurrentFolderCollection;
