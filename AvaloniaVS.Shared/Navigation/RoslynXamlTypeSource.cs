using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia.Ide.CompletionEngine.Navigation;
using Microsoft.CodeAnalysis;

namespace AvaloniaVS.Navigation
{
    /// <summary>
    /// Resolves XAML types and events from the live compilation, so features work before a build
    /// and in XAML files that aren't open.
    /// </summary>
    internal sealed class RoslynXamlTypeSource : IXamlTypeSource
    {
        private static readonly ConditionalWeakTable<Compilation, Dictionary<string, List<string>>> s_xmlnsDefinitions = new();
        private readonly XamlRoslynContext _context;

        public RoslynXamlTypeSource(XamlRoslynContext context) => _context = context;

        public string ResolveType(string xmlns, string localName)
        {
            if (xmlns == "http://schemas.microsoft.com/winfx/2006/xaml")
            {
                return _context.GetType("System." + localName) is null ? null : "System." + localName;
            }

            var definitions = s_xmlnsDefinitions.GetValue(_context.Compilation, ReadXmlnsDefinitions);
            return definitions.TryGetValue(xmlns, out var namespaces)
                ? namespaces.Select(n => n + "." + localName).FirstOrDefault(n => _context.GetType(n) != null)
                : null;
        }

        public string FindEventOwner(string typeName, string eventName, bool attached)
        {
            if (_context.GetType(typeName) is not { } type)
            {
                return null;
            }

            var owner = attached
                ? XamlRoslynContext.FindMembers(type, eventName + "Event").FirstOrDefault(m => m is IFieldSymbol)
                : XamlRoslynContext.FindMembers(type, eventName).FirstOrDefault(m => m is IEventSymbol);
            return owner is null ? null : XamlRoslynContext.GetMetadataName(owner.ContainingType);
        }

        private static Dictionary<string, List<string>> ReadXmlnsDefinitions(Compilation compilation)
        {
            var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var assemblies = compilation.References
                .Select(compilation.GetAssemblyOrModuleSymbol)
                .OfType<IAssemblySymbol>()
                .Concat(new[] { compilation.Assembly });

            foreach (var attribute in assemblies.SelectMany(a => a.GetAttributes()).Where(a => a.AttributeClass?.Name == "XmlnsDefinitionAttribute"))
            {
                if (attribute.ConstructorArguments.Length == 2 &&
                    attribute.ConstructorArguments[0].Value is string xmlns &&
                    attribute.ConstructorArguments[1].Value is string clrNamespace)
                {
                    if (!result.TryGetValue(xmlns, out var namespaces))
                    {
                        result.Add(xmlns, namespaces = new List<string>());
                    }

                    namespaces.Add(clrNamespace);
                }
            }

            return result;
        }
    }
}
