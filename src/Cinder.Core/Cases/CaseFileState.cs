namespace Cinder.Core.Cases;

/// <summary>What a file offered as a case turns out to be.</summary>
public enum CaseFileState
{
    /// <summary>No file, or one with no tables in it. A new case can be created here.</summary>
    Empty,

    /// <summary>A case this build reads and writes as it is.</summary>
    Current,

    /// <summary>A case from an older Cinder. Opening it to work in adds the missing tables.</summary>
    NeedsUpgrade,

    /// <summary>A case from a newer Cinder, holding things this build does not know about.</summary>
    Newer,

    /// <summary>Some other file. It must never be written to.</summary>
    NotACase,
}

/// <summary>A file that was offered as a case and cannot be used as one. The message is written for the examiner.</summary>
public sealed class CaseFileException(CaseFileState state, string message) : Exception(message)
{
    public CaseFileState State { get; } = state;
}
