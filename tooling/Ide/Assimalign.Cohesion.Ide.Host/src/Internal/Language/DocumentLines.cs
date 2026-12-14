using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Ide.Host.Internal;

// LSP characters and .NET string indices both count UTF-16 code units.
internal sealed class DocumentLines
{
    private readonly string _text;
    private readonly List<int> _starts = [0];

    internal DocumentLines(string text)
    {
        _text = text;
        for (int index = 0; index < text.Length; index++)
        {
            if (text[index] is '\r' or '\n')
            {
                if (text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
                {
                    index++;
                }
                _starts.Add(index + 1);
            }
        }
    }

    internal int Offset(LspPosition position)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position.Line);
        ArgumentOutOfRangeException.ThrowIfNegative(position.Character);
        if (position.Line >= _starts.Count)
        {
            return _text.Length;
        }
        int start = _starts[position.Line];
        return start + Math.Min(position.Character, End(position.Line) - start);
    }

    internal LspRange Range(TextRange range) => new(Position(range.Start), Position(range.End));

    private LspPosition Position(int offset)
    {
        offset = Math.Clamp(offset, 0, _text.Length);
        int line = _starts.BinarySearch(offset);
        if (line < 0)
        {
            line = ~line - 1;
        }
        return new LspPosition(line, Math.Min(offset, End(line)) - _starts[line]);
    }

    private int End(int line)
    {
        if (line + 1 == _starts.Count)
        {
            return _text.Length;
        }
        int end = _starts[line + 1] - 1;
        return end > _starts[line] && _text[end - 1] == '\r' ? end - 1 : end;
    }
}
