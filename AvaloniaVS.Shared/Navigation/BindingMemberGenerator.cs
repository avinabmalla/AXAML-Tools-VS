using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AvaloniaVS.IntelliSense;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Simplification;
using Microsoft.VisualStudio.Shell;
using Serilog;

namespace AvaloniaVS.Navigation
{
    /// <summary>
    /// Adds the property or command a binding refers to, in the style the view model already uses:
    /// CommunityToolkit.Mvvm attributes when it derives from <c>ObservableObject</c>, otherwise a
    /// plain property.
    /// </summary>
    internal static class BindingMemberGenerator
    {
        public static async Task GenerateAsync(string xamlPath, BindingPathProblem problem, CancellationToken cancellationToken)
        {
            try
            {
                var context = await XamlRoslynContext.CreateAsync(xamlPath, cancellationToken);
                var changed = context is null ? null : await AddMemberAsync(context, problem, cancellationToken);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                await NavigationHelper.SetStatusAsync(changed != null && context.Workspace.TryApplyChanges(changed)
                    ? $"Added '{problem.MemberName}' to {problem.OwnerTypeName.Split('.').Last()}."
                    : $"Couldn't add '{problem.MemberName}': its class wasn't found or can't be edited.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Logger.Error(ex, "Failed to create {Member}", problem.MemberName);
                await NavigationHelper.SetStatusAsync($"Couldn't create '{problem.MemberName}': {ex.Message}");
            }
        }

        /// <summary>The solution with the member added, or null if its class can't be edited.</summary>
        internal static async Task<Solution> AddMemberAsync(XamlRoslynContext context, BindingPathProblem problem, CancellationToken cancellationToken)
        {
            if (context.GetType(problem.OwnerTypeName) is not { } owner)
            {
                return null;
            }

            TypeDeclarationSyntax declaration = null;
            foreach (var reference in owner.DeclaringSyntaxReferences.Where(r => !XamlRoslynContext.IsGenerated(r.SyntaxTree.FilePath)))
            {
                declaration ??= await reference.GetSyntaxAsync(cancellationToken) as TypeDeclarationSyntax;
            }

            var document = declaration is null ? null : context.Solution.GetDocument(declaration.SyntaxTree);
            if (document is null)
            {
                return null;
            }

            var useToolkit = declaration.Modifiers.Any(SyntaxKind.PartialKeyword) &&
                XamlRoslynContext.EnumerateHierarchy(owner).Any(t => t.Name == "ObservableObject" && t.ContainingNamespace?.ToDisplayString() == "CommunityToolkit.Mvvm.ComponentModel");
            var member = Annotate(SyntaxFactory.ParseMemberDeclaration(
                CreateCode(context, problem.MemberName, GetBoundType(context, problem.ElementTypeName, problem.AttributeName), useToolkit)));

            // After the last field or property, so it lands with its kind rather than below the methods.
            var index = declaration.Members.LastIndexOf(m => m is FieldDeclarationSyntax or PropertyDeclarationSyntax) + 1;
            if (member is MethodDeclarationSyntax)
            {
                index = declaration.Members.Count;
            }

            var root = await document.GetSyntaxRootAsync(cancellationToken);
            var changed = document.WithSyntaxRoot(root.ReplaceNode(declaration, declaration.WithMembers(declaration.Members.Insert(index, member))));
            changed = await ImportAdder.AddImportsAsync(changed, Simplifier.AddImportsAnnotation, cancellationToken: cancellationToken);
            changed = await Simplifier.ReduceAsync(changed, Simplifier.Annotation, cancellationToken: cancellationToken);
            changed = await Formatter.FormatAsync(changed, Formatter.Annotation, cancellationToken: cancellationToken);
            return changed.Project.Solution;
        }

        private static string CreateCode(XamlRoslynContext context, string name, ITypeSymbol type, bool useToolkit)
        {
            if (type?.Name == "ICommand" && useToolkit && name.Length > "Command".Length && name.EndsWith("Command", StringComparison.Ordinal))
            {
                return $"\r\n[global::CommunityToolkit.Mvvm.Input.RelayCommand]\r\nprivate void {name.Substring(0, name.Length - "Command".Length)}()\r\n{{\r\n}}\r\n";
            }

            var typeName = type is null || type.SpecialType == SpecialType.System_Object
                ? "string"
                : type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (context.IsNullableEnabled && type?.IsValueType != true)
            {
                typeName += "?";
            }

            if (useToolkit && type?.Name != "ICommand")
            {
                var field = "_" + char.ToLowerInvariant(name[0]) + name.Substring(1);
                return $"\r\n[global::CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]\r\nprivate {typeName} {field};\r\n";
            }

            return $"\r\npublic {typeName} {name} {{ get; set; }}\r\n";
        }

        /// <summary>The type of the property the binding is set on, or null if it isn't known.</summary>
        private static ITypeSymbol GetBoundType(XamlRoslynContext context, string elementTypeName, string attributeName) =>
            context.GetType(elementTypeName) is { } element && attributeName.IndexOf('.') < 0
                ? XamlRoslynContext.FindMembers(element, attributeName).OfType<IPropertySymbol>().FirstOrDefault()?.Type
                : null;

        private static MemberDeclarationSyntax Annotate(MemberDeclarationSyntax member)
        {
            var names = member.DescendantNodes().OfType<QualifiedNameSyntax>().Where(n => n.Parent is not QualifiedNameSyntax);
            return member
                .ReplaceNodes(names, (_, n) => n.WithAdditionalAnnotations(Simplifier.Annotation, Simplifier.AddImportsAnnotation))
                .WithAdditionalAnnotations(Formatter.Annotation);
        }
    }
}
