#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;

namespace Avalonia.Ide.CompletionEngine.Navigation;

/// <summary>How the formatter lays out the attributes of a start tag.</summary>
public enum XamlAttributeLayout
{
    /// <summary>Keep the line breaks as written, and only align them.</summary>
    Preserve,

    /// <summary>Also put each attribute on its own line when the tag is longer than the line limit.</summary>
    WrapLongTags,

    /// <summary>Put each attribute on its own line whenever there are two or more.</summary>
    OnePerLine,
}

public sealed class XamlFormatOptions
{
    public int TabSize { get; init; } = 4;

    public int IndentSize { get; init; } = 4;

    public bool UseTabs { get; init; }

    public XamlAttributeLayout AttributeLayout { get; init; } = XamlAttributeLayout.WrapLongTags;

    public int MaxLineLength { get; init; } = 120;

    /// <summary>
    /// Move <c>x:Class</c>, namespaces, names and attached properties (in that order) to the front,
    /// and design-time attributes to the end. Everything else keeps its order, because the order
    /// properties are set in can matter.
    /// </summary>
    public bool SortAttributes { get; init; }
}

/// <summary>
/// Formats XAML by changing only indentation and the whitespace between attributes. It never adds
/// or removes line breaks between elements, and leaves text, comments and attribute values alone,
/// so the document's meaning can't change.
/// </summary>
public static class XamlFormatter
{
    /// <summary>
    /// The edits that format <paramref name="document"/>, or only the tags and lines that touch the
    /// given range. Returns null if the document isn't well-formed XML.
    /// </summary>
    public static IReadOnlyList<XamlTextEdit>? GetEdits(XamlDocument document, XamlFormatOptions options, int start = 0, int end = int.MaxValue)
    {
        if (!IsWellFormed(document.Text))
        {
            return null;
        }

        return new Writer(document, options, start, end).Run();
    }

    private static bool IsWellFormed(string text)
    {
        try
        {
            using var reader = new XmlTextReader(new StringReader(text)) { Namespaces = false, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            while (reader.Read())
            {
            }

            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static int GetRank(XamlAttribute attribute)
    {
        var name = attribute.Name;
        return name switch
        {
            "x:Class" => 0,
            "xmlns" => 1,
            _ when name.StartsWith("xmlns:", StringComparison.Ordinal) => 2,
            "x:Key" => 3,
            "x:Name" or "Name" => 4,
            _ when name.StartsWith("x:", StringComparison.Ordinal) => 5,
            _ when name.StartsWith("d:", StringComparison.Ordinal) || name.StartsWith("mc:", StringComparison.Ordinal) => 8,
            _ when name.Contains('.') => 6,
            _ => 7,
        };
    }

    private sealed class Writer
    {
        private readonly string _text;
        private readonly XamlFormatOptions _options;
        private readonly int _start;
        private readonly int _end;
        private readonly string _newLine;
        private readonly Dictionary<int, XamlElement> _elements;
        private readonly HashSet<XamlElement> _verbatim = new();
        private readonly StringBuilder _output = new();
        private readonly List<XamlTextEdit> _edits = new();

        public Writer(XamlDocument document, XamlFormatOptions options, int start, int end)
        {
            _text = document.Text;
            _options = options;
            _start = start;
            _end = end;
            _newLine = _text.Contains("\r\n") ? "\r\n" : "\n";
            _elements = document.Elements.ToDictionary(e => e.Start);
        }

        public IReadOnlyList<XamlTextEdit> Run()
        {
            FindVerbatimElements();

            // Open elements and the column their '<' ended up at.
            var open = new Stack<(XamlElement Element, int Column)>();
            foreach (var (start, end, kind) in Tokenize())
            {
                var parent = open.Count > 0 ? open.Peek().Element : null;
                var keep = parent != null && _verbatim.Contains(parent);

                switch (kind)
                {
                    case TokenKind.Text:
                        if (keep || end == _text.Length || !IsWhitespace(start, end) || _text.IndexOf('\n', start, end - start) < 0)
                        {
                            Copy(start, end);
                            break;
                        }

                        var closing = string.CompareOrdinal(_text, end, "</", 0, 2) == 0;
                        var column = open.Count == 0 ? 0 : open.Peek().Column + (closing ? 0 : _options.IndentSize);
                        var lineStart = _text.LastIndexOf('\n', end - 1) + 1;
                        var breaks = _text.Substring(start, lineStart - start).Count(c => c == '\n');
                        var indent = Indent(column);
                        Replace(start, end, Touches(lineStart, LineEnd(end))
                            ? string.Concat(Enumerable.Repeat(_newLine, breaks)) + indent
                            : _text.Substring(start, end - start));
                        break;

                    case TokenKind.StartTag:
                        var element = _elements[start];
                        var tagColumn = Column();
                        if (keep || !Touches(start, end))
                        {
                            Copy(start, end);
                        }
                        else
                        {
                            Replace(start, end, LayOutTag(element, tagColumn));
                        }

                        if (!element.IsSelfClosing)
                        {
                            if (keep)
                            {
                                _verbatim.Add(element);
                            }

                            open.Push((element, tagColumn));
                        }

                        break;

                    case TokenKind.EndTag:
                        Copy(start, end);
                        if (open.Count > 0)
                        {
                            open.Pop();
                        }

                        break;

                    default:
                        Copy(start, end);
                        break;
                }
            }

            return _edits;
        }

        private string LayOutTag(XamlElement element, int column)
        {
            var attributes = element.Attributes.ToList();
            var close = element.IsSelfClosing ? "/>" : ">";
            var closeStart = element.StartTagEnd - close.Length;
            var contentEnd = attributes.Count == 0 ? element.NameEnd : attributes[attributes.Count - 1].ValueEnd + 1;

            // Keep "/>" or " />" as written, but not on a line of its own.
            var beforeClose = _text.Substring(contentEnd, closeStart - contentEnd);
            var ending = (beforeClose.Length == 0 ? "" : close == ">" ? "" : " ") + close;
            if (attributes.Count == 0)
            {
                return "<" + element.Name + ending;
            }

            var breakBefore = attributes.Select((a, i) =>
            {
                var previousEnd = i == 0 ? element.NameEnd : attributes[i - 1].ValueEnd + 1;
                return _text.IndexOf('\n', previousEnd, a.NameStart - previousEnd) >= 0;
            }).ToArray();

            var parts = (_options.SortAttributes ? attributes.OrderBy(GetRank).ToList() : attributes)
                .Select(a => _text.Substring(a.NameStart, a.ValueEnd + 1 - a.NameStart))
                .ToList();

            var isOneLine = !breakBefore.Any(b => b);
            var oneLineLength = column + 1 + element.Name.Length + parts.Sum(p => p.Length + 1) + ending.Length;
            var split = attributes.Count > 1 &&
                (_options.AttributeLayout == XamlAttributeLayout.OnePerLine ||
                 (_options.AttributeLayout == XamlAttributeLayout.WrapLongTags && isOneLine && oneLineLength > _options.MaxLineLength));
            if (split)
            {
                breakBefore = parts.Select((_, i) => i > 0).ToArray();
            }

            // Same alignment as Enter gives: under the first attribute, or one level in.
            var attributeColumn = breakBefore[0] ? column + _options.IndentSize : column + element.Name.Length + 2;
            var result = new StringBuilder("<").Append(element.Name);
            for (var i = 0; i < parts.Count; i++)
            {
                result.Append(breakBefore[i] ? _newLine + Indent(attributeColumn) : " ").Append(parts[i]);
            }

            return result.Append(ending).ToString();
        }

        /// <summary>Elements that contain text directly: whitespace between their children is content.</summary>
        private void FindVerbatimElements()
        {
            var open = new Stack<XamlElement>();
            foreach (var (start, end, kind) in Tokenize())
            {
                if (kind == TokenKind.StartTag)
                {
                    var element = _elements[start];
                    if (element.Attributes.Any(a => a.Name == "xml:space" && a.Value.Trim() == "preserve"))
                    {
                        _verbatim.Add(element);
                    }

                    if (!element.IsSelfClosing)
                    {
                        open.Push(element);
                    }
                }
                else if (kind == TokenKind.EndTag && open.Count > 0)
                {
                    open.Pop();
                }
                else if (open.Count > 0 && (kind == TokenKind.CData || (kind == TokenKind.Text && !IsWhitespace(start, end))))
                {
                    _verbatim.Add(open.Peek());
                }
            }
        }

        private IEnumerable<(int Start, int End, TokenKind Kind)> Tokenize()
        {
            var i = 0;
            while (i < _text.Length)
            {
                var lt = _text.IndexOf('<', i);
                if (lt != i)
                {
                    var end = lt < 0 ? _text.Length : lt;
                    yield return (i, end, TokenKind.Text);
                    i = end;
                    continue;
                }

                if (_elements.TryGetValue(i, out var element))
                {
                    yield return (i, element.StartTagEnd, TokenKind.StartTag);
                    i = element.StartTagEnd;
                    continue;
                }

                var (terminator, kind) =
                    At(i, "</") ? (">", TokenKind.EndTag) :
                    At(i, "<!--") ? ("-->", TokenKind.Other) :
                    At(i, "<![CDATA[") ? ("]]>", TokenKind.CData) :
                    At(i, "<?") ? ("?>", TokenKind.Other) :
                    (">", TokenKind.Other);
                var close = _text.IndexOf(terminator, i + 2, StringComparison.Ordinal);
                var tokenEnd = close < 0 ? _text.Length : close + terminator.Length;
                yield return (i, tokenEnd, kind);
                i = tokenEnd;
            }
        }

        private bool At(int index, string value) => string.CompareOrdinal(_text, index, value, 0, value.Length) == 0;

        private bool Touches(int start, int end) => start <= _end && end >= _start;

        private int LineEnd(int position)
        {
            var newLine = _text.IndexOf('\n', position);
            return newLine < 0 ? _text.Length : newLine;
        }

        private bool IsWhitespace(int start, int end)
        {
            for (var i = start; i < end; i++)
            {
                if (!char.IsWhiteSpace(_text[i]))
                {
                    return false;
                }
            }

            return true;
        }

        private string Indent(int column) => XamlLayout.MakeIndent(column, _options.UseTabs, _options.TabSize);

        private void Copy(int start, int end) => _output.Append(_text, start, end - start);

        private void Replace(int start, int end, string newText)
        {
            _output.Append(newText);
            if (string.CompareOrdinal(_text, start, newText, 0, Math.Max(newText.Length, end - start)) != 0)
            {
                _edits.Add(new XamlTextEdit(start, end - start, newText));
            }
        }

        private int Column()
        {
            var lineStart = _output.Length;
            while (lineStart > 0 && _output[lineStart - 1] != '\n')
            {
                lineStart--;
            }

            var column = 0;
            for (var i = lineStart; i < _output.Length; i++)
            {
                column = _output[i] == '\t' && _options.TabSize > 0 ? (column / _options.TabSize + 1) * _options.TabSize : column + 1;
            }

            return column;
        }

        private enum TokenKind
        {
            Text,
            StartTag,
            EndTag,
            CData,
            Other,
        }
    }
}
