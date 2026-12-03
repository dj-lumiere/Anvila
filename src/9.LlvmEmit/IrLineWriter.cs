using System.Text;

namespace Builder.LlvmEmit;

/// <summary>
/// Builds IR text as its lines: the text is the lines joined by <c>'\n'</c>. The text passes over the finished module
/// read one list of lines and write the next with this writer. A line written as one whole string keeps that string,
/// so a pass that changes a few lines of a large module copies only those lines, not the module.
/// </summary>
internal sealed class IrLineWriter
{
    private readonly List<string> _lines;

    // The line being written: a single piece is kept as it is, more pieces are joined in the builder.
    private string? _single;
    private readonly StringBuilder _parts = new();
    private bool _joining;

    public IrLineWriter(int capacity)
    {
        _lines = new List<string>(capacity: capacity);
    }

    public IrLineWriter Append(string? value)
    {
        if (string.IsNullOrEmpty(value: value))
        {
            return this;
        }

        int start = 0;
        while (true)
        {
            int newline = value.IndexOf(value: '\n', startIndex: start);
            if (newline < 0)
            {
                AddPiece(piece: start == 0 ? value : value[start..]);
                return this;
            }

            AddPiece(piece: value.Substring(startIndex: start, length: newline - start));
            EndLine();
            start = newline + 1;
        }
    }

    public IrLineWriter Append(char value)
    {
        if (value == '\n')
        {
            EndLine();
        }
        else
        {
            AddPiece(piece: value.ToString());
        }

        return this;
    }

    public IrLineWriter Append(int value)
    {
        return Append(value: value.ToString());
    }

    public IrLineWriter Append(StringBuilder value)
    {
        return Append(value: value.ToString());
    }

    /// <summary>The lines written. The last one is what follows the last <c>'\n'</c>, empty when the text ends
    /// with one.</summary>
    public List<string> Finish()
    {
        EndLine();
        return _lines;
    }

    private void AddPiece(string piece)
    {
        if (piece.Length == 0)
        {
            return;
        }

        if (_joining)
        {
            _parts.Append(value: piece);
        }
        else if (_single == null)
        {
            _single = piece;
        }
        else
        {
            _parts.Clear().Append(value: _single).Append(value: piece);
            _single = null;
            _joining = true;
        }
    }

    private void EndLine()
    {
        _lines.Add(item: _joining ? _parts.ToString() : _single ?? "");
        _single = null;
        _joining = false;
    }

    /// <summary>The lines of <paramref name="text"/>, as <c>Split('\n')</c> gives them.</summary>
    public static List<string> Lines(string text)
    {
        var lines = new List<string>(capacity: text.Length / 32);
        int start = 0;
        while (true)
        {
            int newline = text.IndexOf(value: '\n', startIndex: start);
            if (newline < 0)
            {
                lines.Add(item: start == 0 ? text : text[start..]);
                return lines;
            }

            lines.Add(item: text.Substring(startIndex: start, length: newline - start));
            start = newline + 1;
        }
    }

    /// <summary>Whether any line contains <paramref name="value"/>, which holds no <c>'\n'</c>.</summary>
    public static bool AnyContains(List<string> lines, string value)
    {
        foreach (string line in lines)
        {
            if (line.Contains(value: value, comparisonType: StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
