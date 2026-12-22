using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Xml.Linq;
using Avalonia.Ide.CompletionEngine.Navigation;
using AvaloniaVS.Models;
using AvaloniaVS.Navigation;
using Microsoft.CodeAnalysis;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Language.StandardClassification;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Utilities;
using Serilog;

namespace AvaloniaVS.IntelliSense
{
    [Export(typeof(IAsyncQuickInfoSourceProvider))]
    [Name("Avalonia XAML Quick Info")]
    [ContentType("xml")]
    internal sealed class XamlQuickInfoSourceProvider : IAsyncQuickInfoSourceProvider
    {
        public IAsyncQuickInfoSource TryCreateQuickInfoSource(ITextBuffer textBuffer) =>
            textBuffer.Properties.ContainsProperty(typeof(XamlBufferMetadata))
                ? new XamlQuickInfoSource(textBuffer)
                : null;
    }

    /// <summary>
    /// Hover info in XAML: the C# signature and documentation of types, properties, handlers and
    /// binding members, the definition of resources, and a swatch for colours.
    /// </summary>
    internal sealed class XamlQuickInfoSource : IAsyncQuickInfoSource
    {
        private const int MaxResourceLines = 8;
        private static readonly Regex s_colorAttribute = new(@"(Color|Brush|Background|Foreground|Fill|Stroke)$");
        private readonly ITextBuffer _buffer;

        public XamlQuickInfoSource(ITextBuffer buffer) => _buffer = buffer;

        public async Task<QuickInfoItem> GetQuickInfoItemAsync(IAsyncQuickInfoSession session, CancellationToken cancellationToken)
        {
            try
            {
                if (session.GetTriggerPoint(_buffer.CurrentSnapshot) is not { } point)
                {
                    return null;
                }

                var target = XamlNavigationService.Classify(session.TextView, point);
                if (target is null)
                {
                    return await GetColorInfoAsync(point, cancellationToken);
                }

                var content = target.Kind == XamlNavigationKind.ResourceKey
                    ? await GetResourceContentAsync(session, target, cancellationToken)
                    : await GetSymbolContentAsync(target, cancellationToken);
                return content is null
                    ? null
                    : new QuickInfoItem(Track(point.Snapshot, target.Start, target.Length), content);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Logger.Debug(ex, "XAML Quick Info failed");
                return null;
            }
        }

        public void Dispose()
        {
        }

        private async Task<object> GetSymbolContentAsync(XamlNavigationTarget target, CancellationToken cancellationToken)
        {
            var context = await XamlRoslynContext.CreateAsync(XamlRoslynContext.GetFilePath(_buffer), cancellationToken).ConfigureAwait(false);
            if (context is null)
            {
                return null;
            }

            var member = target.Kind == XamlNavigationKind.BindingPath ? XamlNavigationService.ResolveBindingMember(context, target) : null;

            // The generated property has the type you bind to; the field has the documentation.
            var symbol = member?.Symbol ?? member?.Origin ?? XamlLocationService.ResolveSymbol(context, target);
            if (symbol is null)
            {
                return null;
            }

            var lines = new List<object>
            {
                new ClassifiedTextElement(symbol.ToDisplayParts(GetFormat(symbol)).Select(ToRun)),
            };

            if (member?.Origin is { } origin)
            {
                lines.Add(Text($"Generated from {(origin is IFieldSymbol ? "field" : "method")} '{origin.Name}'"));
            }

            if ((GetSummary(symbol, cancellationToken) ?? (member?.Origin is { } source ? GetSummary(source, cancellationToken) : null)) is { } summary)
            {
                lines.Add(Text(summary));
            }

            return new ContainerElement(ContainerElementStyle.Stacked, lines);
        }

        private static async Task<object> GetResourceContentAsync(IAsyncQuickInfoSession session, XamlNavigationTarget target, CancellationToken cancellationToken)
        {
            var definition = (await XamlLocationService.GetDefinitionsAsync(session.TextView, target, cancellationToken)).FirstOrDefault();
            if (definition is null)
            {
                return null;
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var isThisFile = string.Equals(definition.Path, XamlRoslynContext.GetFilePath(session.TextView.TextBuffer), StringComparison.OrdinalIgnoreCase);
            var text = isThisFile ? session.TextView.TextSnapshot.GetText() : File.ReadAllText(definition.Path);
            var element = XamlScanner.FindStartTagAt(XamlScanner.Scan(text), definition.Start);
            if (element is null)
            {
                return null;
            }

            var lines = new List<object>();
            var inner = element.IsSelfClosing || element.End <= element.StartTagEnd
                ? ""
                : text.Substring(element.StartTagEnd, element.End - element.StartTagEnd).Split(new[] { "</" }, StringSplitOptions.None)[0].Trim();
            var color = element.LocalName == "Color" ? inner : element.GetAttribute("Color")?.Value ?? (element.LocalName.EndsWith("Brush", StringComparison.Ordinal) ? inner : null);
            if (CreateSwatch(color) is { } swatch)
            {
                lines.Add(swatch);
            }

            lines.Add(new ClassifiedTextElement(new ClassifiedTextRun(PredefinedClassificationTypeNames.String, GetSnippet(text, element))));
            lines.Add(Text($"{Path.GetFileName(definition.Path)}, line {definition.Line + 1}"));
            return new ContainerElement(ContainerElementStyle.Stacked, lines);
        }

        /// <summary>For a literal colour such as <c>Background="#3366FF"</c>.</summary>
        private static async Task<QuickInfoItem> GetColorInfoAsync(SnapshotPoint point, CancellationToken cancellationToken)
        {
            var element = XamlScanner.FindStartTagAt(XamlDocumentCache.Get(point.Snapshot).Elements, point.Position);
            var attribute = element is null ? null : XamlScanner.FindAttributeAt(element, point.Position);
            if (attribute is null || point.Position < attribute.ValueStart ||
                !(attribute.Value.StartsWith("#", StringComparison.Ordinal) || s_colorAttribute.IsMatch(attribute.Name)))
            {
                return null;
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            return CreateSwatch(attribute.Value) is { } swatch
                ? new QuickInfoItem(Track(point.Snapshot, attribute.ValueStart, attribute.Value.Length), swatch)
                : null;
        }

        private static object CreateSwatch(string value)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            Color color;
            try
            {
                // Avalonia uses the same #AARRGGBB and named colours as WPF.
                if (string.IsNullOrWhiteSpace(value) || ColorConverter.ConvertFromString(value.Trim()) is not Color parsed)
                {
                    return null;
                }

                color = parsed;
            }
            catch (Exception ex) when (ex is FormatException or NotSupportedException)
            {
                return null;
            }

            var swatch = new System.Windows.Controls.Border
            {
                Width = 32,
                Height = 16,
                Margin = new System.Windows.Thickness(0, 2, 6, 2),
                Background = new SolidColorBrush(color),
                BorderBrush = Brushes.Gray,
                BorderThickness = new System.Windows.Thickness(1),
            };
            return new ContainerElement(ContainerElementStyle.Wrapped, swatch, Text($"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}"));
        }

        private static string GetSnippet(string text, XamlElement element)
        {
            var lineStart = element.Start == 0 ? 0 : text.LastIndexOf('\n', element.Start - 1) + 1;
            var indent = element.Start - lineStart;
            var lines = text.Substring(element.Start, element.End - element.Start).Replace("\r", "").Split('\n')
                .Select((l, i) => i > 0 && l.Length >= indent && string.IsNullOrWhiteSpace(l.Substring(0, indent)) ? l.Substring(indent) : l)
                .ToList();
            return string.Join("\n", lines.Take(MaxResourceLines)) + (lines.Count > MaxResourceLines ? "\n…" : "");
        }

        private static string GetSummary(ISymbol symbol, CancellationToken cancellationToken)
        {
            var xml = symbol.GetDocumentationCommentXml(expandIncludes: true, cancellationToken: cancellationToken);
            if (string.IsNullOrWhiteSpace(xml))
            {
                return null;
            }

            try
            {
                var root = XElement.Parse(xml.TrimStart().StartsWith("<member", StringComparison.Ordinal) || xml.TrimStart().StartsWith("<doc", StringComparison.Ordinal) ? xml : $"<doc>{xml}</doc>");
                var summary = root.DescendantsAndSelf("summary").FirstOrDefault();
                var text = summary is null ? "" : Regex.Replace(string.Concat(summary.DescendantNodes().Select(GetDocText)), @"\s+", " ").Trim();
                return text.Length == 0 ? null : text;
            }
            catch (System.Xml.XmlException)
            {
                return null;
            }
        }

        private static string GetDocText(XNode node)
        {
            if (node is XText text)
            {
                return text.Value;
            }

            // <see cref="T:Some.Type"/>, <paramref name="x"/>, <see langword="null"/>
            if (node is XElement { IsEmpty: true } element)
            {
                var value = ((string)element.Attribute("cref") ?? (string)element.Attribute("name") ?? (string)element.Attribute("langword") ?? " ").Split('(')[0];
                return value.Substring(value.LastIndexOfAny(new[] { '.', ':' }) + 1);
            }

            return "";
        }

        private static SymbolDisplayFormat GetFormat(ISymbol symbol) => symbol is ITypeSymbol
            ? SymbolDisplayFormat.CSharpErrorMessageFormat.WithKindOptions(SymbolDisplayKindOptions.IncludeTypeKeyword)
            : SymbolDisplayFormat.MinimallyQualifiedFormat.AddMemberOptions(SymbolDisplayMemberOptions.IncludeContainingType);

        private static ClassifiedTextRun ToRun(SymbolDisplayPart part)
        {
            var classification = part.Kind switch
            {
                SymbolDisplayPartKind.Keyword => PredefinedClassificationTypeNames.Keyword,
                SymbolDisplayPartKind.ClassName or SymbolDisplayPartKind.RecordClassName => "class name",
                SymbolDisplayPartKind.StructName or SymbolDisplayPartKind.RecordStructName => "struct name",
                SymbolDisplayPartKind.InterfaceName => "interface name",
                SymbolDisplayPartKind.EnumName => "enum name",
                SymbolDisplayPartKind.DelegateName => "delegate name",
                SymbolDisplayPartKind.MethodName => "method name",
                SymbolDisplayPartKind.ParameterName => "parameter name",
                SymbolDisplayPartKind.Punctuation => "punctuation",
                _ => PredefinedClassificationTypeNames.Identifier,
            };
            return new ClassifiedTextRun(classification, part.ToString());
        }

        private static ClassifiedTextElement Text(string text) =>
            new(new ClassifiedTextRun(PredefinedClassificationTypeNames.NaturalLanguage, text));

        private static ITrackingSpan Track(ITextSnapshot snapshot, int start, int length) =>
            snapshot.CreateTrackingSpan(start, length, SpanTrackingMode.EdgeInclusive);
    }
}
