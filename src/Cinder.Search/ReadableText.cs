using System.Text;

namespace Cinder.Search;

/// <summary>
/// The readable text inside a file that is not a text file, as a stream, so a file of any size
/// can be indexed. Finds runs of a few characters or more in the three ways programs keep text:
/// ASCII, UTF-8 and UTF-16 (at even and odd positions). Windows keeps nearly all of its own
/// text as UTF-16, so an ASCII pass alone misses most names and paths in its files.
/// </summary>
public sealed class ReadableText : TextReader
{
    private const int MinNarrow = 5;     // shorter ones are nearly all chance: compressed data is full of them
    private const int MinWide = 4;
    private const int FlushAt = 4096;

    private readonly Stream _source;
    private readonly bool _leaveOpen;
    private readonly byte[] _block = new byte[1 << 16];
    private readonly StringBuilder _ready = new();
    private int _readyAt;
    private bool _ended;

    private readonly Run _narrow = new(MinNarrow);
    private readonly Run _wideEven = new(MinWide);
    private readonly Run _wideOdd = new(MinWide);
    private long _index;
    private byte _previous;
    private int _codePoint, _continuation;

    public ReadableText(Stream source, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
        _leaveOpen = leaveOpen;
    }

    private sealed class Run(int shortest)
    {
        public readonly int Shortest = shortest;
        public readonly StringBuilder Text = new();
        public bool Continues;      // its beginning has already been handed out
    }

    public override int Read(char[] buffer, int index, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        while (_readyAt >= _ready.Length)
        {
            if (_ended)
            {
                return 0;
            }
            _ready.Clear();
            _readyAt = 0;
            Fill();
        }
        var n = Math.Min(count, _ready.Length - _readyAt);
        _ready.CopyTo(_readyAt, buffer, index, n);
        _readyAt += n;
        return n;
    }

    public override int Read()
    {
        var one = new char[1];
        return Read(one, 0, 1) == 0 ? -1 : one[0];
    }

    private void Fill()
    {
        var n = _source.Read(_block, 0, _block.Length);
        if (n <= 0)
        {
            _ended = true;
            EndRun(_narrow);
            EndRun(_wideEven);
            EndRun(_wideOdd);
            return;
        }
        for (var i = 0; i < n; i++)
        {
            var b = _block[i];
            Narrow(b);
            if (_index > 0)
            {
                // The pair (previous, b) is a little-endian code unit that began one byte ago.
                Wide((_index & 1) == 1 ? _wideEven : _wideOdd, (char)(_previous | (b << 8)));
            }
            _previous = b;
            _index++;
        }
    }

    /// <summary>One byte of ASCII or UTF-8.</summary>
    private void Narrow(byte b)
    {
        if (_continuation > 0)
        {
            if ((b & 0xC0) == 0x80)
            {
                _codePoint = (_codePoint << 6) | (b & 0x3F);
                if (--_continuation == 0)
                {
                    // Not the over-long forms, nor what lies in the surrogate range or past the last character.
                    if (_codePoint is >= 0xA0 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF))
                    {
                        Add(_narrow, char.ConvertFromUtf32(_codePoint));
                    }
                    else
                    {
                        EndRun(_narrow);
                    }
                }
                return;
            }
            _continuation = 0;
            EndRun(_narrow);
        }
        if (b is (>= 0x20 and < 0x7F) or 0x09)
        {
            Add(_narrow, (char)b);
        }
        else if (b is >= 0xC2 and <= 0xF4)
        {
            _continuation = b >= 0xF0 ? 3 : b >= 0xE0 ? 2 : 1;
            _codePoint = b & (0x3F >> _continuation);
        }
        else
        {
            EndRun(_narrow);
        }
    }

    /// <summary>
    /// Latin, Greek, Cyrillic, Armenian, Hebrew and Arabic only. Any two random bytes are likely
    /// to be some Chinese character, so taking those here would fill the index with noise.
    /// </summary>
    private void Wide(Run run, char c)
    {
        if (c is (>= '\u0020' and < '\u007F') or '\t' or (>= '\u00A0' and < '\u0250') or (>= '\u0370' and < '\u0700'))
        {
            Add(run, c);
        }
        else
        {
            EndRun(run);
        }
    }

    private void Add(Run run, char c)
    {
        run.Text.Append(c);
        FlushLong(run);
    }

    private void Add(Run run, string s)
    {
        run.Text.Append(s);
        FlushLong(run);
    }

    private void FlushLong(Run run)
    {
        if (run.Text.Length >= FlushAt)
        {
            // A run is handed out in one go, up to its last separator, so runs of the different
            // kinds do not get mixed up in the middle of a word.
            var cut = run.Text.Length;
            while (cut > FlushAt / 2 && char.IsLetterOrDigit(run.Text[cut - 1]))
            {
                cut--;
            }
            cut = cut <= FlushAt / 2 ? run.Text.Length : cut;
            _ready.Append(run.Text, 0, cut).Append('\n');
            run.Text.Remove(0, cut);
            run.Continues = true;
        }
    }

    private void EndRun(Run run)
    {
        if (run.Text.Length >= run.Shortest || (run.Continues && run.Text.Length > 0))
        {
            _ready.Append(run.Text).Append('\n');
        }
        run.Text.Clear();
        run.Continues = false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_leaveOpen)
        {
            _source.Dispose();
        }
        base.Dispose(disposing);
    }
}
