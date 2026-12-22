#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Avalonia.Ide.CompletionEngine.Navigation;

/// <summary>
/// One member of a binding path. <paramref name="Suffix"/> is what follows the name before the
/// next dot: indexers and the stream operator, e.g. <c>[0]</c> or <c>^</c>.
/// </summary>
public readonly record struct XamlPathSegment(string Name, int Start, string Suffix);

/// <summary>A binding path whose starting type is certain enough to check its members.</summary>
public sealed class XamlBindingPath
{
    internal XamlBindingPath(XamlElement element, XamlAttribute attribute, IReadOnlyList<XamlPathSegment> segments, string rootXamlType, string? rootTypeName)
    {
        Element = element;
        Attribute = attribute;
        Segments = segments;
        RootXamlType = rootXamlType;
        RootTypeName = rootTypeName;
    }

    public XamlElement Element { get; }

    public XamlAttribute Attribute { get; }

    /// <summary>The members, without a leading <c>#name</c> or <c>$parent[...]</c>.</summary>
    public IReadOnlyList<XamlPathSegment> Segments { get; }

    /// <summary>The type the path starts from, as written in the XAML.</summary>
    public string RootXamlType { get; }

    /// <summary>Its CLR full name, or null if it couldn't be resolved.</summary>
    public string? RootTypeName { get; }
}

/// <summary>What is being completed in a binding path.</summary>
public sealed class XamlBindingCompletion
{
    internal XamlBindingCompletion(XamlAttribute attribute, IReadOnlyList<XamlPathSegment> parents, int start, string? rootTypeName, bool isFirstSegment)
    {
        Attribute = attribute;
        Parents = parents;
        Start = start;
        RootTypeName = rootTypeName;
        IsFirstSegment = isFirstSegment;
    }

    public XamlAttribute Attribute { get; }

    /// <summary>The finished members before the one being typed.</summary>
    public IReadOnlyList<XamlPathSegment> Parents { get; }

    /// <summary>Where the member being typed starts.</summary>
    public int Start { get; }

    public string? RootTypeName { get; }

    /// <summary>True at the start of the path, where <c>$parent</c>, <c>#name</c> or <c>Path=</c> are also possible.</summary>
    public bool IsFirstSegment { get; }
}

/// <summary>Finds binding paths and the types they start from.</summary>
public static class XamlBindingPaths
{
    /// <summary>
    /// The compiled binding paths that can be checked against a known type. Paths whose type
    /// Avalonia infers in ways we don't model (item templates without a data type, elements that
    /// set <c>DataContext</c>, casts, other sources) are left out, so a check has no false alarms.
    /// </summary>
    public static IReadOnlyList<XamlBindingPath> FindCheckable(
        XamlDocument document, bool compiledByDefault, CompletionEngine.MetadataHelper? helper = null, IXamlTypeSource? typeSource = null)
    {
        var result = new List<XamlBindingPath>();
        var resolver = new XamlTypeNameResolver(document.Text, helper, typeSource);

        foreach (var element in document.Elements)
        {
            foreach (var attribute in element.Attributes)
            {
                if (!attribute.HasValue || attribute.Value.IndexOf('{') < 0 ||
                    attribute.Name.StartsWith("xmlns", StringComparison.Ordinal) ||
                    attribute.Name.StartsWith("d:", StringComparison.Ordinal))
                {
                    continue;
                }

                var offset = attribute.ValueStart + (attribute.Value.Length - attribute.Value.TrimStart().Length);
                if (MarkupExtensionSyntax.Parse(document.Text, offset, attribute.ValueEnd) is not { } markup)
                {
                    continue;
                }

                foreach (var binding in BindingDataTypeAnalyzer.EnumerateBindings(markup))
                {
                    if (binding.LocalName == "Binding" && !IsCompiled(element, compiledByDefault))
                    {
                        continue;
                    }

                    if (Create(document, element, attribute, binding, resolver) is { } path)
                    {
                        result.Add(path);
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The binding path member being typed at <paramref name="position"/>, or null when the caret
    /// isn't in a path whose start can be worked out.
    /// </summary>
    public static XamlBindingCompletion? GetCompletion(
        XamlDocument document, int position, CompletionEngine.MetadataHelper? helper = null, IXamlTypeSource? typeSource = null)
    {
        var element = XamlScanner.FindStartTagAt(document.Elements, position);
        var attribute = element is null ? null : XamlScanner.FindAttributeAt(element, position);
        if (element is null || attribute is null || !attribute.HasValue || position < attribute.ValueStart)
        {
            return null;
        }

        // Only the text before the caret: what follows may be unfinished.
        var offset = attribute.ValueStart + (attribute.Value.Length - attribute.Value.TrimStart().Length);
        var markup = MarkupExtensionSyntax.Parse(document.Text, offset, position)?.FindInnermost(position);
        if (markup is null || markup.NameEnd >= position || markup.LocalName is not ("Binding" or "CompiledBinding" or "ReflectionBinding"))
        {
            return null;
        }

        var path = "";
        var pathStart = position;
        if (markup.Arguments.Count > 0)
        {
            var last = markup.Arguments[markup.Arguments.Count - 1];
            var isPath = last.Key == "Path" || (last.Key is null && markup.Arguments.Count == 1);
            if (!isPath || last.Nested != null || last.ValueEnd != position)
            {
                return null;
            }

            path = last.Value;
            pathStart = last.ValueStart;
        }

        if (HasOtherSource(markup) || path.IndexOf('(') >= 0)
        {
            return null;
        }

        var lastDot = LastDotOutsideBrackets(path);
        var partialStart = lastDot + 1;
        while (partialStart < path.Length && (path[partialStart] == '!' || char.IsWhiteSpace(path[partialStart])))
        {
            partialStart++;
        }

        var partial = path.Substring(partialStart);
        if (partial.Any(c => !char.IsLetterOrDigit(c) && c != '_'))
        {
            return null; // "#na", "$par" or inside an indexer
        }

        var segments = SplitPath(path.Substring(0, Math.Max(0, lastDot)), pathStart);
        var root = GetRootXamlType(document, element, markup, segments, out var skip)
            ?? (skip == 0 ? XamlNavigationClassifier.FindDataTypeInScope(element) : null);

        return new XamlBindingCompletion(
            attribute,
            segments.Skip(skip).ToList(),
            pathStart + partialStart,
            new XamlTypeNameResolver(document.Text, helper, typeSource).Resolve(root),
            isFirstSegment: segments.Count == 0);
    }

    /// <summary>
    /// Splits a binding path into members, dropping negation (<c>!</c>) and parenthesised parts.
    /// </summary>
    public static List<XamlPathSegment> SplitPath(string path, int offset)
    {
        var result = new List<XamlPathSegment>();
        var i = 0;

        while (i < path.Length)
        {
            while (i < path.Length && (path[i] == '!' || char.IsWhiteSpace(path[i])))
            {
                i++;
            }

            // Skip a cast or attached-property segment in parentheses.
            if (i < path.Length && path[i] == '(')
            {
                var close = path.IndexOf(')', i);
                i = close < 0 ? path.Length : close + 1;
                continue;
            }

            var start = i;
            var depth = 0;
            while (i < path.Length && (depth > 0 || path[i] != '.'))
            {
                depth += path[i] == '[' ? 1 : path[i] == ']' ? -1 : 0;
                i++;
            }

            var raw = path.Substring(start, i - start);

            // Keep $parent[...] whole.
            var end = raw.StartsWith("$", StringComparison.Ordinal) ? -1 : raw.IndexOfAny(new[] { '[', '^' });
            var name = (end < 0 ? raw : raw.Substring(0, end)).Trim();
            if (name.Length > 0)
            {
                result.Add(new XamlPathSegment(name, offset + start, end < 0 ? "" : raw.Substring(end).Trim()));
            }

            i++; // past '.'
        }

        return result;
    }

    private static XamlBindingPath? Create(
        XamlDocument document, XamlElement element, XamlAttribute attribute, MarkupExtensionSyntax binding, XamlTypeNameResolver resolver)
    {
        var path = binding.Positional(0) ?? binding.Named("Path");
        if (path is null || path.Nested != null || path.Value.IndexOf('(') >= 0 || HasOtherSource(binding))
        {
            return null;
        }

        var segments = SplitPath(path.Value, path.ValueStart);
        if (segments.Count == 0)
        {
            return null;
        }

        var root = GetRootXamlType(document, element, binding, segments, out var skip)
            ?? (skip == 0 ? FindCertainDataType(element, attribute) : null);
        if (root is null || segments.Count == skip)
        {
            return null;
        }

        return new XamlBindingPath(element, attribute, segments.Skip(skip).ToList(), root, resolver.Resolve(root));
    }

    /// <summary>
    /// The type a path starts from when the binding itself says so (<c>#name</c>, <c>$parent[T]</c>,
    /// <c>$self</c>, <c>DataType=</c>). <paramref name="skip"/> is the number of segments that
    /// describe the start rather than members.
    /// </summary>
    private static string? GetRootXamlType(
        XamlDocument document, XamlElement element, MarkupExtensionSyntax binding, IReadOnlyList<XamlPathSegment> segments, out int skip)
    {
        skip = 0;
        var first = segments.Count > 0 ? segments[0].Name : "";

        if (first.StartsWith("#", StringComparison.Ordinal))
        {
            skip = 1;
            return document.Elements.FirstOrDefault(e => e.ElementName == first.Substring(1))?.Name;
        }

        if (first.StartsWith("$", StringComparison.Ordinal))
        {
            skip = 1;
            if (first == "$self")
            {
                return element.Name;
            }

            var open = first.IndexOf('[');
            var close = first.IndexOf(']');
            var type = open > 0 && close > open ? first.Substring(open + 1, close - open - 1).Split(',', ';')[0].Trim() : "";

            // $parent[2] counts levels: the type isn't known.
            return type.Length == 0 || char.IsDigit(type[0]) ? null : type;
        }

        return binding.Named("DataType") is { Nested: null } dataType ? dataType.Value : null;
    }

    /// <summary>
    /// Like <see cref="XamlNavigationClassifier.FindDataTypeInScope"/>, but null when Avalonia would
    /// infer a different type than the one declared further out.
    /// </summary>
    internal static string? FindCertainDataType(XamlElement element, XamlAttribute attribute)
    {
        // DataGrid columns, DisplayMemberBinding etc. bind to the item type.
        if (attribute.LocalName.EndsWith("Binding", StringComparison.Ordinal))
        {
            return null;
        }

        var isDataContext = attribute.Name == "DataContext";
        foreach (var e in element.SelfAndAncestors())
        {
            var isTemplate = e.LocalName.EndsWith("DataTemplate", StringComparison.Ordinal);
            var declares = e.GetXamlDirective("DataType") != null || (isTemplate && e.GetAttribute("DataType") != null);

            if (isDataContext && e == element)
            {
                // The element's own type describes the new context, not what this binds to.
                if (declares)
                {
                    return null;
                }

                continue;
            }

            if (declares)
            {
                return XamlNavigationClassifier.FindDataTypeInScope(e);
            }

            if (isTemplate || e.GetAttribute("DataContext") != null ||
                e.Children.Any(c => c.LocalName.EndsWith(".DataContext", StringComparison.Ordinal) && c.LocalName != "Design.DataContext"))
            {
                return null;
            }
        }

        return null;
    }

    private static bool IsCompiled(XamlElement element, bool compiledByDefault)
    {
        foreach (var e in element.SelfAndAncestors())
        {
            var value = e.GetXamlDirective("CompileBindings")?.Value;
            if (!string.IsNullOrWhiteSpace(value))
            {
                return string.Equals(value!.Trim(), "True", StringComparison.OrdinalIgnoreCase);
            }
        }

        return compiledByDefault;
    }

    private static bool HasOtherSource(MarkupExtensionSyntax binding) =>
        binding.Named("Source") != null || binding.Named("ElementName") != null || binding.Named("RelativeSource") != null;

    private static int LastDotOutsideBrackets(string path)
    {
        var depth = 0;
        for (var i = path.Length - 1; i >= 0; i--)
        {
            depth += path[i] == ']' ? 1 : path[i] == '[' ? -1 : 0;
            if (path[i] == '.' && depth == 0)
            {
                return i;
            }
        }

        return -1;
    }
}
