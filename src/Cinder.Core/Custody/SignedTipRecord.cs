using System.Text;

namespace Cinder.Core.Custody;

/// <summary>
/// This computer's own list of the custody signatures it has made, one attestation per line.
/// It lives beside the signing key, outside every case file, so a signature that is later
/// deleted from a case, or a log cut back to before it, still shows.
/// </summary>
public sealed class SignedTipRecord
{
    private readonly string _path;

    public SignedTipRecord(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
    }

    public string FilePath => _path;

    public void Add(CustodyAttestation attestation)
    {
        ArgumentNullException.ThrowIfNull(attestation);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var line = CustodySigner.ExportAttestation(attestation, indented: false) + "\n";
        using var file = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
        file.Write(Encoding.UTF8.GetBytes(line));
        file.Flush(flushToDisk: true);
    }

    /// <summary>
    /// What was recorded for one case. Lines that cannot be read are counted, not skipped in
    /// silence: one of them may be the signature that is missing.
    /// </summary>
    public (IReadOnlyList<CustodyAttestation> Signatures, int UnreadableLines) ForCase(Guid caseId)
    {
        if (!File.Exists(_path))
        {
            return ([], 0);
        }
        var found = new List<CustodyAttestation>();
        var unreadable = 0;
        foreach (var line in File.ReadLines(_path))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }
            try
            {
                var a = CustodySigner.ParseAttestation(line);
                if (a.CaseId == caseId)
                {
                    found.Add(a);
                }
            }
            catch (InvalidDataException)
            {
                unreadable++;
            }
        }
        return (found, unreadable);
    }
}
