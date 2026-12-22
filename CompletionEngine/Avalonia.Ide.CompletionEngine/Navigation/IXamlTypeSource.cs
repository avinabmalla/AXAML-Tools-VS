#nullable enable
namespace Avalonia.Ide.CompletionEngine.Navigation;

/// <summary>
/// Resolves XAML types and events from something other than completion metadata, such as the
/// host's live compilation. That also covers types added since the last build.
/// </summary>
public interface IXamlTypeSource
{
    /// <summary>The CLR full name of <paramref name="localName"/> in an xmlns value, or null.</summary>
    string? ResolveType(string xmlns, string localName);

    /// <summary>The full name of the type that declares an event usable on <paramref name="typeName"/>, or null.</summary>
    string? FindEventOwner(string typeName, string eventName, bool attached);
}
