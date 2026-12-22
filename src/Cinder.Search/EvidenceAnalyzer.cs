using System.Globalization;
using Lucene.Net.Analysis;
using Lucene.Net.Analysis.TokenAttributes;

namespace Cinder.Search;

/// <summary>
/// Splits text into the parts an examiner might search for. A word is a run of letters and
/// digits, in lower case; everything else separates. <c>http://mail.evil.com/a_b?x=1</c> is
/// <c>http mail evil com a b x 1</c>, so the domain, the host name and each part of the address
/// can all be found, and a query such as <c>evil.com</c> is the two words next to each other.
///
/// <para>Nothing is thrown away: there is no list of "unimportant" words, because "the" or "it"
/// can be the word that matters. Chinese, Japanese and Thai do not put spaces between words, so
/// there every character is a word of its own and a query is matched as a sequence.</para>
/// </summary>
public sealed class EvidenceAnalyzer : Analyzer
{
    protected override TokenStreamComponents CreateComponents(string fieldName, TextReader reader) =>
        new(new WordTokenizer(reader));

    /// <summary>The words of a piece of text with where each starts and ends in it.</summary>
    public IReadOnlyList<(string Word, int Start, int End)> Words(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var words = new List<(string, int, int)>();
        using var stream = GetTokenStream("", new StringReader(text));
        var term = stream.AddAttribute<ICharTermAttribute>();
        var offset = stream.AddAttribute<IOffsetAttribute>();
        stream.Reset();
        while (stream.IncrementToken())
        {
            words.Add((term.ToString()!, offset.StartOffset, offset.EndOffset));
        }
        stream.End();
        return words;
    }

    private sealed class WordTokenizer : Tokenizer
    {
        /// <summary>A longer run (base64, a hex dump) is cut into words of this length.</summary>
        private const int MaxWordChars = 255;

        private readonly ICharTermAttribute _term;
        private readonly IOffsetAttribute _offset;
        private readonly char[] _buffer = new char[4096];
        private int _at, _filled, _position;

        public WordTokenizer(TextReader input) : base(input)
        {
            _term = AddAttribute<ICharTermAttribute>();
            _offset = AddAttribute<IOffsetAttribute>();
        }

        public override bool IncrementToken()
        {
            ClearAttributes();
            var start = -1;
            while (Peek(out var c))
            {
                var kind = KindOf(c);
                if (kind == Kind.Separator)
                {
                    if (start >= 0)
                    {
                        break;
                    }
                    Next();
                    continue;
                }
                if (kind == Kind.WholeWord && start >= 0)
                {
                    break;
                }
                start = start < 0 ? _position : start;
                _term.Append(char.ToLowerInvariant(c));
                Next();
                if (kind == Kind.WholeWord || _term.Length >= MaxWordChars)
                {
                    break;
                }
            }
            if (start < 0)
            {
                return false;
            }
            _offset.SetOffset(CorrectOffset(start), CorrectOffset(_position));
            return true;
        }

        public override void End()
        {
            base.End();
            _offset.SetOffset(CorrectOffset(_position), CorrectOffset(_position));
        }

        public override void Reset()
        {
            base.Reset();
            _at = _filled = _position = 0;
        }

        private bool Peek(out char c)
        {
            if (_at >= _filled)
            {
                _filled = m_input.Read(_buffer, 0, _buffer.Length);
                _at = 0;
                if (_filled <= 0)
                {
                    _filled = 0;
                    c = default;
                    return false;
                }
            }
            c = _buffer[_at];
            return true;
        }

        private void Next()
        {
            _at++;
            _position++;
        }

        private enum Kind { Separator, Letter, WholeWord }

        private static Kind KindOf(char c)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                return Kind.Letter;
            }
            if (c < 0x80)
            {
                return Kind.Separator;
            }
            if (c is (>= '\u3040' and <= '\u30FF')      // Hiragana, Katakana
                or (>= '\u3400' and <= '\u4DBF')        // Han
                or (>= '\u4E00' and <= '\u9FFF')
                or (>= '\uF900' and <= '\uFAFF')
                or (>= '\u0E00' and <= '\u0EFF'))       // Thai, Lao
            {
                return Kind.WholeWord;
            }
            return char.GetUnicodeCategory(c) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter
                or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
                or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber
                or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.Surrogate            // emoji and rare scripts: both halves stay together
                ? Kind.Letter
                : Kind.Separator;
        }
    }
}
