using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Ide.CompletionEngine.Navigation;
using Microsoft.CodeAnalysis;

namespace AvaloniaVS.Navigation
{
    /// <summary>
    /// A member a binding path can use. MVVM source generators create some of them:
    /// <see cref="Origin"/> is the hand-written field or method they come from.
    /// </summary>
    internal sealed class BindableMember
    {
        public BindableMember(string name, ITypeSymbol type, ISymbol symbol, ISymbol origin)
        {
            Name = name;
            Type = type;
            Symbol = symbol;
            Origin = origin;
        }

        public string Name { get; }

        /// <summary>The member's type, or null when it isn't known (methods, commands not generated yet).</summary>
        public ITypeSymbol Type { get; }

        /// <summary>The member itself, or null if the generator hasn't produced it yet.</summary>
        public ISymbol Symbol { get; }

        /// <summary>The field or method it's generated from, or null for a hand-written member.</summary>
        public ISymbol Origin { get; }

        public ISymbol Definition => Origin ?? Symbol;
    }

    /// <summary>
    /// Looks up binding path members in the live compilation, including those that
    /// CommunityToolkit.Mvvm and ReactiveUI generate from <c>[ObservableProperty]</c> and
    /// <c>[RelayCommand]</c>, even before their generators have run.
    /// </summary>
    internal static class BindableMembers
    {
        /// <summary>The public members of <paramref name="type"/> that a binding can use, by name.</summary>
        public static IReadOnlyList<BindableMember> GetAll(ITypeSymbol type)
        {
            var result = new Dictionary<string, BindableMember>(StringComparer.Ordinal);

            foreach (var current in XamlRoslynContext.EnumerateHierarchy(type))
            {
                if (current.SpecialType == SpecialType.System_Object)
                {
                    continue;
                }

                foreach (var member in current.GetMembers())
                {
                    if (member.DeclaredAccessibility == Accessibility.Public && !member.IsStatic && IsBindable(member) && !result.ContainsKey(member.Name))
                    {
                        result.Add(member.Name, new BindableMember(member.Name, GetMemberType(member), member, null));
                    }

                    if (GetGeneratedName(member) is { } name && !result.ContainsKey(name))
                    {
                        result.Add(name, new BindableMember(name, (member as IFieldSymbol)?.Type, null, member));
                    }
                }
            }

            return result.Values.OrderBy(m => m.Name, StringComparer.Ordinal).ToList();
        }

        /// <summary>Finds a member by name, whatever its accessibility.</summary>
        public static BindableMember Find(ITypeSymbol type, string name)
        {
            var symbol = XamlRoslynContext.FindMembers(type, name).FirstOrDefault(IsBindable);
            if (symbol != null && !XamlRoslynContext.IsGenerated(XamlRoslynContext.GetBestLocation(symbol)?.SourceTree?.FilePath))
            {
                return new BindableMember(name, GetMemberType(symbol), symbol, null);
            }

            var origin = XamlRoslynContext.EnumerateHierarchy(type)
                .SelectMany(t => t.GetMembers())
                .FirstOrDefault(m => GetGeneratedName(m) == name || (GetGeneratedName(m) is { } command && GetCancelCommandName(command) == name));

            return symbol is null && origin is null
                ? null
                : new BindableMember(name, GetMemberType(symbol) ?? (origin as IFieldSymbol)?.Type, symbol, origin);
        }

        /// <summary>
        /// The name of the property generated from an <c>[ObservableProperty]</c> field or a
        /// <c>[RelayCommand]</c> method (or ReactiveUI's equivalents); null for other members.
        /// </summary>
        public static string GetGeneratedName(ISymbol member)
        {
            switch (member)
            {
                case IFieldSymbol field when HasAttribute(field, "ObservableProperty", "Reactive", "ObservableAsProperty"):
                    {
                        var name = field.Name.StartsWith("m_", StringComparison.Ordinal) ? field.Name.Substring(2) : field.Name.TrimStart('_');
                        return name.Length == 0 ? null : char.ToUpperInvariant(name[0]) + name.Substring(1);
                    }

                case IMethodSymbol { MethodKind: MethodKind.Ordinary } method when HasAttribute(method, "RelayCommand", "ReactiveCommand"):
                    {
                        var name = method.Name;
                        if (name.Length > 2 && name.StartsWith("On", StringComparison.Ordinal) && char.IsUpper(name[2]) && HasAttribute(method, "RelayCommand"))
                        {
                            name = name.Substring(2);
                        }

                        if (name.Length > 5 && name.EndsWith("Async", StringComparison.Ordinal))
                        {
                            name = name.Substring(0, name.Length - 5);
                        }

                        return name + "Command";
                    }

                default:
                    return null;
            }
        }

        /// <summary><c>SaveCommand</c> → <c>SaveCancelCommand</c>, or null if it isn't a command.</summary>
        public static string GetCancelCommandName(string commandName) =>
            commandName.EndsWith("Command", StringComparison.Ordinal)
                ? commandName.Substring(0, commandName.Length - "Command".Length) + "CancelCommand"
                : null;

        /// <summary>
        /// The type after following <paramref name="segments"/> from <paramref name="type"/>, or
        /// null if a member is missing or its type isn't known.
        /// </summary>
        public static ITypeSymbol FollowPath(ITypeSymbol type, IEnumerable<XamlPathSegment> segments)
        {
            foreach (var segment in segments)
            {
                if (!IsKnown(type))
                {
                    return null;
                }

                type = Follow(Find(type, segment.Name)?.Type, segment.Suffix);
            }

            return IsKnown(type) ? type : null;
        }

        /// <summary>
        /// The type to look up the next member on: <paramref name="type"/> without <c>Nullable</c>,
        /// after any indexers and stream operators in <paramref name="suffix"/>.
        /// </summary>
        public static ITypeSymbol Follow(ITypeSymbol type, string suffix)
        {
            type = Unwrap(type);
            for (var i = 0; i < (suffix?.Length ?? 0) && type != null; i++)
            {
                if (suffix[i] == '[')
                {
                    type = Unwrap(type is IArrayTypeSymbol array
                        ? array.ElementType
                        : XamlRoslynContext.EnumerateHierarchy(type).Concat(type.AllInterfaces)
                            .SelectMany(t => t.GetMembers()).OfType<IPropertySymbol>().FirstOrDefault(p => p.IsIndexer)?.Type);

                    var close = suffix.IndexOf(']', i);
                    i = close < 0 ? suffix.Length : close;
                }
                else if (suffix[i] == '^')
                {
                    // Task<T> or IObservable<T>
                    type = Unwrap(new[] { type }.Concat(XamlRoslynContext.EnumerateHierarchy(type)).Concat(type.AllInterfaces)
                        .OfType<INamedTypeSymbol>()
                        .FirstOrDefault(t => t.TypeArguments.Length == 1 && t.Name is "Task" or "ValueTask" or "IObservable")?.TypeArguments.FirstOrDefault());
                }
            }

            return type;
        }

        /// <summary>
        /// Whether all of the type's members are visible to us, so a missing one is a mistake. Not
        /// for <c>object</c>, <c>dynamic</c>, type parameters, or types with unresolved bases.
        /// </summary>
        public static bool IsKnown(ITypeSymbol type) =>
            type != null &&
            type.SpecialType != SpecialType.System_Object &&
            type.TypeKind is not (TypeKind.Error or TypeKind.Dynamic or TypeKind.TypeParameter) &&
            XamlRoslynContext.EnumerateHierarchy(type).All(t => t.TypeKind != TypeKind.Error);

        private static bool IsBindable(ISymbol member) => member switch
        {
            IPropertySymbol property => !property.IsIndexer,
            IMethodSymbol method => method.MethodKind == MethodKind.Ordinary && method.Parameters.Length <= 1,
            _ => false,
        };

        private static ITypeSymbol GetMemberType(ISymbol member) => (member as IPropertySymbol)?.Type;

        private static ITypeSymbol Unwrap(ITypeSymbol type) =>
            type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable ? nullable.TypeArguments[0] : type;

        private static bool HasAttribute(ISymbol symbol, params string[] names) =>
            symbol.GetAttributes().Any(a => a.AttributeClass is { } type && names.Any(n => type.Name == n || type.Name == n + "Attribute"));
    }
}
