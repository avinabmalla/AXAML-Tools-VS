#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Avalonia.Ide.CompletionEngine.Navigation;

/// <summary>Replace <paramref name="Length"/> characters at <paramref name="Start"/> with <paramref name="NewText"/>.</summary>
public readonly record struct XamlTextEdit(int Start, int Length, string NewText);

/// <summary>Finds the places in a XAML document that a rename has to change.</summary>
public static class XamlRename
{
    /// <summary>Offsets where <paramref name="name"/> occurs as a whole identifier.</summary>
    public static IEnumerable<int> FindOccurrences(string text, string name)
    {
        if (name.Length == 0)
        {
            yield break;
        }

        for (var i = text.IndexOf(name, StringComparison.Ordinal); i >= 0; i = text.IndexOf(name, i + name.Length, StringComparison.Ordinal))
        {
            var end = i + name.Length;
            if ((i == 0 || !IsIdentifierChar(text[i - 1])) && (end == text.Length || !IsIdentifierChar(text[end])))
            {
                yield return i;
            }
        }
    }

    /// <summary>
    /// Where <paramref name="name"/> is declared as an element's <c>x:Name</c> or <c>Name</c> and
    /// used: <c>#name</c>, <c>ElementName=</c>, <c>x:Reference</c> and style selectors.
    /// </summary>
    public static IReadOnlyList<int> FindElementNameUsages(XamlDocument document, string name)
    {
        var result = new List<int>();
        foreach (var position in FindOccurrences(document.Text, name))
        {
            var target = XamlNavigationClassifier.Classify(document, position);
            if (target?.Kind == XamlNavigationKind.XName && target.Start == position && target.Text == name)
            {
                result.Add(position);
            }
        }

        var selector = new Regex("#" + Regex.Escape(name) + @"(?![\w-])");
        foreach (var attribute in document.Elements.SelectMany(e => e.Attributes).Where(a => a.HasValue && a.Name == "Selector"))
        {
            foreach (Match match in selector.Matches(attribute.Value))
            {
                result.Add(attribute.ValueStart + match.Index + 1);
            }
        }

        return result.Distinct().OrderBy(p => p).ToList();
    }

    /// <summary>
    /// For a position in a start tag's name, the matching position in its end tag, or null when
    /// there is none.
    /// </summary>
    public static int? FindInEndTag(XamlDocument document, int position)
    {
        var element = document.Elements.FirstOrDefault(e => position >= e.NameStart && position < e.NameEnd);
        if (element is null || element.IsSelfClosing || element.End <= element.StartTagEnd)
        {
            return null;
        }

        var endTag = document.Text.LastIndexOf("</", element.End - 1, StringComparison.Ordinal);
        return endTag >= element.StartTagEnd && string.CompareOrdinal(document.Text, endTag + 2, element.Name, 0, element.Name.Length) == 0
            ? endTag + 2 + (position - element.NameStart)
            : null;
    }

    /// <summary>Applies non-overlapping edits to <paramref name="text"/>.</summary>
    public static string Apply(string text, IEnumerable<XamlTextEdit> edits)
    {
        foreach (var edit in edits.OrderByDescending(e => e.Start))
        {
            text = text.Substring(0, edit.Start) + edit.NewText + text.Substring(edit.Start + edit.Length);
        }

        return text;
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';
}
