using System.Runtime.CompilerServices;
using Cinder.Core.Custody;

namespace Cinder.Core.Tests;

/// <summary>Points the default examiner key at a temporary folder, so no test can touch a real one.</summary>
internal static class TestProfile
{
    [ModuleInitializer]
    internal static void Isolate() =>
        CustodySigner.ProfileDirectoryForTests = Directory.CreateTempSubdirectory("cinder-test-profile").FullName;
}
