using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Ide.CompletionEngine.Navigation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Rename;
using Microsoft.VisualStudio.Commanding;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Editor.Commanding.Commands;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
using Serilog;

namespace AvaloniaVS.Navigation
{
    /// <summary>Everything a rename will change, worked out before asking for the new name.</summary>
    internal sealed class RenamePlan
    {
        /// <summary>The name as used in XAML, which is the one the user edits.</summary>
        public string OldName { get; set; }

        public VisualStudioWorkspace Workspace { get; set; }

        public Solution Solution { get; set; }

        /// <summary>The hand-written symbol Roslyn renames, and its new name for a given XAML name. Null for <c>x:Name</c>.</summary>
        public ISymbol Primary { get; set; }

        public Func<string, string> GetPrimaryName { get; set; } = n => n;

        /// <summary>
        /// Symbols whose C# uses are replaced directly because their declaration is generated from
        /// <see cref="Primary"/> or the XAML, so Roslyn can't rename them.
        /// </summary>
        public List<(ISymbol Symbol, Func<string, string> GetName)> Linked { get; } = new();

        /// <summary>The type whose members the new name must not clash with.</summary>
        public INamedTypeSymbol Container { get; set; }

        /// <summary>Offsets of the old name in each XAML file, with the text they refer to.</summary>
        public List<(string Path, string Text, IReadOnlyList<int> Positions)> Xaml { get; } = new();

        public bool IsCommand { get; set; }

        /// <summary>Anything the rename can't update, to tell the user before they go ahead.</summary>
        public string Warning { get; set; }
    }

    /// <summary>
    /// Renames view model members, event handlers and <c>x:Name</c>s in C# and XAML together.
    /// XAML uses are resolved to symbols, so a member with the same name on another type is left alone.
    /// </summary>
    internal static class XamlRenameService
    {
        public static bool CanRename(XamlNavigationTarget target) => target?.Kind is
            XamlNavigationKind.XName or XamlNavigationKind.BindingPath or XamlNavigationKind.EventHandler or
            XamlNavigationKind.StaticMember or XamlNavigationKind.Property;

        /// <summary>Renames what's at the caret in a XAML editor.</summary>
        public static async Task RenameFromXamlAsync(ITextView view, XamlNavigationTarget target)
        {
            try
            {
                await NavigationHelper.SetStatusAsync($"Finding uses of '{target.Text}'…");
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var path = XamlRoslynContext.GetFilePath(view.TextBuffer);
                var text = view.TextBuffer.CurrentSnapshot.GetText();
                var context = await XamlRoslynContext.CreateAsync(path, CancellationToken.None);
                if (context is null)
                {
                    await NavigationHelper.SetStatusAsync("Can't rename: this file isn't in a C# project.");
                    return;
                }

                RenamePlan plan;
                if (target.Kind == XamlNavigationKind.XName)
                {
                    plan = CreateElementNamePlan(context, path, text, target.MemberName, target.XClassName);
                }
                else
                {
                    var symbol = target.Kind == XamlNavigationKind.BindingPath
                        ? XamlNavigationService.ResolveBindingMember(context, target)?.Definition
                        : XamlLocationService.ResolveSymbol(context, target);
                    plan = await CreateMemberPlanAsync(
                        context.Workspace, context.Solution, symbol, await OpenXamlDocuments.GetTextsAsync(CancellationToken.None), CancellationToken.None);
                }

                if (plan is null)
                {
                    await NavigationHelper.SetStatusAsync($"'{target.Text}' can't be renamed here: only members declared in this solution can, and not Avalonia properties.");
                    return;
                }

                await ConfirmAndApplyAsync(plan);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await ReportFailureAsync(target.Text, ex);
            }
        }

        public static async Task ConfirmAndApplyAsync(RenamePlan plan)
        {
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var uses = plan.Xaml.Sum(x => x.Positions.Count);
                var newName = RenameDialog.Show(
                    plan.OldName,
                    $"Updates C# and {uses} place(s) in {plan.Xaml.Count} XAML file(s)." +
                        (plan.Primary != null && plan.Primary.Name != plan.OldName ? $" '{plan.OldName}' is generated from '{plan.Primary.Name}', which is renamed to match." : "") +
                        (plan.Warning is null ? "" : "\n\n" + plan.Warning),
                    n => Validate(plan, n));
                if (newName is null)
                {
                    await NavigationHelper.SetStatusAsync("Rename cancelled.");
                    return;
                }

                await NavigationHelper.SetStatusAsync(
                    await ApplyAsync(plan, newName) ?? $"Renamed '{plan.OldName}' to '{newName}' in C# and {uses} place(s) in XAML.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await ReportFailureAsync(plan.OldName, ex);
            }
        }

        /// <summary>A plan for an element's <c>x:Name</c>, or null if it isn't declared exactly once.</summary>
        public static RenamePlan CreateElementNamePlan(XamlRoslynContext context, string xamlPath, string text, string name, string className)
        {
            var document = XamlDocument.Parse(text);
            if (document.Elements.Count(e => e.ElementName == name) != 1)
            {
                return null; // Repeated in templates: each has its own scope, so we can't tell the uses apart.
            }

            var type = context.GetType(className);
            var plan = new RenamePlan { OldName = name, Workspace = context.Workspace, Solution = context.Solution, Container = type };
            plan.Xaml.Add((xamlPath, text, XamlRename.FindElementNameUsages(document, name)));

            if (type != null && XamlRoslynContext.FindMembers(type, name).FirstOrDefault(m => m is IFieldSymbol or IPropertySymbol) is { } field)
            {
                plan.Linked.Add((field, n => n));
            }

            var lookups = type?.DeclaringSyntaxReferences
                .Where(r => !XamlRoslynContext.IsGenerated(r.SyntaxTree.FilePath))
                .SelectMany(r => r.GetSyntax().DescendantNodes().OfType<LiteralExpressionSyntax>())
                .Count(l => l.Token.ValueText == name) ?? 0;
            if (lookups > 0)
            {
                plan.Warning = $"The code-behind also has the text \"{name}\" {lookups} time(s), for example in FindControl. Those aren't changed.";
            }

            return plan;
        }

        /// <summary>
        /// A plan for a property, field or method and its uses in XAML. Null if the symbol isn't
        /// hand-written in this solution, or is an Avalonia property (whose registration has the
        /// name in it too).
        /// </summary>
        public static async Task<RenamePlan> CreateMemberPlanAsync(
            VisualStudioWorkspace workspace, Solution solution, ISymbol symbol, IReadOnlyDictionary<string, string> openTexts, CancellationToken cancellationToken)
        {
            if (symbol is IMethodSymbol { AssociatedSymbol: { } associated })
            {
                symbol = associated;
            }

            if (symbol?.ContainingType is not { } type ||
                symbol is not (IFieldSymbol or IPropertySymbol { IsIndexer: false } or IMethodSymbol { MethodKind: MethodKind.Ordinary }) ||
                type.GetMembers(symbol.Name + "Property").Any(m => m.IsStatic))
            {
                return null;
            }

            var plan = new RenamePlan { OldName = symbol.Name, Workspace = workspace, Solution = solution, Primary = symbol, Container = type };

            // Generated from a field or method: rename that, and replace uses of what's generated.
            var generatedName = BindableMembers.GetGeneratedName(symbol) ?? (IsHandWritten(symbol) ? null : symbol.Name);
            if (generatedName != null)
            {
                var member = BindableMembers.Find(type, generatedName);
                if (member?.Origin is null || BindableMembers.GetGeneratedName(member.Origin) != generatedName)
                {
                    return null;
                }

                plan.OldName = generatedName;
                plan.Primary = member.Origin;
                plan.IsCommand = member.Origin is IMethodSymbol;
                plan.GetPrimaryName = n => GetOriginName(member.Origin, n);
                if (member.Symbol != null)
                {
                    plan.Linked.Add((member.Symbol, n => n));
                }

                if (plan.IsCommand)
                {
                    AddLinked(plan, type, BindableMembers.GetCancelCommandName(generatedName), BindableMembers.GetCancelCommandName);
                }
                else
                {
                    AddLinked(plan, type, $"On{generatedName}Changed", n => $"On{n}Changed");
                    AddLinked(plan, type, $"On{generatedName}Changing", n => $"On{n}Changing");
                }
            }

            if (!IsHandWritten(plan.Primary))
            {
                return null;
            }

            await FindXamlUsesAsync(plan, openTexts, cancellationToken);
            return plan;
        }

        /// <summary>The field or method name that generates <paramref name="newName"/>, in the original's style.</summary>
        internal static string GetOriginName(ISymbol origin, string newName)
        {
            if (origin is IFieldSymbol)
            {
                var prefix = origin.Name.StartsWith("m_", StringComparison.Ordinal) ? "m_" : origin.Name.Substring(0, origin.Name.Length - origin.Name.TrimStart('_').Length);
                return prefix + char.ToLowerInvariant(newName[0]) + newName.Substring(1);
            }

            var stem = newName.Substring(0, newName.Length - "Command".Length);
            var generated = BindableMembers.GetGeneratedName(origin);
            var oldStem = generated.Substring(0, generated.Length - "Command".Length);
            return origin.Name.StartsWith("On" + oldStem, StringComparison.Ordinal) && !oldStem.StartsWith("On", StringComparison.Ordinal)
                ? "On" + stem + origin.Name.Substring(2 + oldStem.Length)
                : stem + origin.Name.Substring(oldStem.Length);
        }

        internal static string Validate(RenamePlan plan, string name)
        {
            if (!SyntaxFacts.IsValidIdentifier(name) || SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None)
            {
                return "This isn't a valid C# name.";
            }

            if (plan.IsCommand && (!name.EndsWith("Command", StringComparison.Ordinal) || name.Length == "Command".Length))
            {
                return "The name must end with 'Command', because it's generated by [RelayCommand].";
            }

            if (plan.IsCommand is false && plan.Primary is IFieldSymbol && plan.Primary.Name != plan.OldName && !char.IsUpper(name[0]))
            {
                return "The name must start with a capital letter, because it's generated from a field.";
            }

            var names = new[] { name, plan.Primary is null ? name : plan.GetPrimaryName(name) };
            if (plan.Container != null && names.Any(n => XamlRoslynContext.FindMembers(plan.Container, n).Any()))
            {
                return $"{plan.Container.Name} already has a member with this name.";
            }

            return plan.Primary is null && plan.Xaml.Any(x => XamlScanner.Scan(x.Text).Any(e => e.ElementName == name))
                ? "Another element already has this name."
                : null;
        }

        private static async Task FindXamlUsesAsync(RenamePlan plan, IReadOnlyDictionary<string, string> openTexts, CancellationToken cancellationToken)
        {
            await TaskScheduler.Default;

            var files = GetCandidateFiles(plan, openTexts, cancellationToken);
            if (files.Count == 0)
            {
                return; // The usual case for C# renames: no need to look up references.
            }

            // Interface members, overrides and so on are renamed together.
            var symbols = new HashSet<string>(StringComparer.Ordinal) { GetKey(plan.Primary) };
            symbols.UnionWith(plan.Linked.Select(l => GetKey(l.Symbol)));
            foreach (var reference in await SymbolFinder.FindReferencesAsync(plan.Primary, plan.Solution, cancellationToken).ConfigureAwait(false))
            {
                symbols.Add(GetKey(reference.Definition));
            }

            var unresolved = 0;
            foreach (var (path, text) in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var context = await XamlRoslynContext.CreateAsync(plan.Workspace, plan.Solution, path, cancellationToken).ConfigureAwait(false);
                if (context is null)
                {
                    continue;
                }

                var document = XamlDocument.Parse(text);
                var typeSource = new RoslynXamlTypeSource(context);
                var positions = new List<int>();
                foreach (var position in XamlRename.FindOccurrences(text, plan.OldName))
                {
                    var target = XamlNavigationClassifier.Classify(document, position, typeSource: typeSource);
                    if (target is null || target.Start != position || target.Text != plan.OldName || target.Kind == XamlNavigationKind.XName)
                    {
                        continue;
                    }

                    if (target.Kind == XamlNavigationKind.BindingPath)
                    {
                        var member = XamlNavigationService.ResolveBindingMember(context, target);
                        if (member is null || target.IsDataTypeUncertain)
                        {
                            unresolved++;
                        }
                        else if (Matches(member.Symbol) || Matches(member.Origin))
                        {
                            positions.Add(position);
                        }
                    }
                    else if (Matches(XamlLocationService.ResolveSymbol(context, target)))
                    {
                        positions.Add(position);
                        if (XamlRename.FindInEndTag(document, position) is int endTag)
                        {
                            positions.Add(endTag);
                        }
                    }
                }

                if (positions.Count > 0)
                {
                    plan.Xaml.Add((path, text, positions));
                }
            }

            if (unresolved > 0)
            {
                plan.Warning = $"{unresolved} other binding(s) to '{plan.OldName}' have no certain data type (for example in an item template without x:DataType), so they aren't changed. Check them afterwards.";
            }

            bool Matches(ISymbol symbol) => symbol != null && symbols.Contains(GetKey(symbol));
        }

        /// <summary>XAML files that contain the name, in the projects that can see the symbol.</summary>
        private static List<(string Path, string Text)> GetCandidateFiles(RenamePlan plan, IReadOnlyDictionary<string, string> open, CancellationToken cancellationToken)
        {
            var declaring = plan.Solution.GetDocument(plan.Primary.Locations.First(l => l.IsInSource).SourceTree)?.Project.Id;
            if (declaring is null)
            {
                return new List<(string, string)>();
            }

            return plan.Solution.GetProjectDependencyGraph().GetProjectsThatTransitivelyDependOnThisProject(declaring)
                .Concat(new[] { declaring })
                .Select(id => Path.GetDirectoryName(plan.Solution.GetProject(id)?.FilePath))
                .Where(d => !string.IsNullOrEmpty(d))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .SelectMany(XamlNavigationService.EnumerateXamlFiles)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(path =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return (path, text: open.TryGetValue(path, out var current) ? current : File.ReadAllText(path));
                })
                .Where(f => XamlRename.FindOccurrences(f.text, plan.OldName).Any())
                .ToList();
        }

        /// <summary>Makes the changes. Returns what went wrong, or null.</summary>
        private static async Task<string> ApplyAsync(RenamePlan plan, string newName)
        {
            var renamed = await RenameInCodeAsync(plan, newName, CancellationToken.None);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

            // Check every XAML file first, so a problem with one doesn't leave the rename half done.
            var buffers = OpenXamlDocuments.GetBuffers();
            var writes = new List<Action>();
            foreach (var (path, text, positions) in plan.Xaml)
            {
                var edits = positions.Distinct().Select(p => new XamlTextEdit(p, plan.OldName.Length, newName)).ToList();
                if (buffers.TryGetValue(path, out var buffer))
                {
                    if (buffer.CurrentSnapshot.GetText() != text || buffer.IsReadOnly(new Span(0, buffer.CurrentSnapshot.Length)))
                    {
                        return $"Nothing was renamed: {Path.GetFileName(path)} is read-only or has changed.";
                    }

                    writes.Add(() =>
                    {
                        using var edit = buffer.CreateEdit();
                        foreach (var e in edits)
                        {
                            edit.Replace(e.Start, e.Length, e.NewText);
                        }

                        edit.Apply();
                    });
                }
                else
                {
                    if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0 || !OpenXamlDocuments.TryRead(path, out var current, out Encoding encoding) || current != text)
                    {
                        return $"Nothing was renamed: {Path.GetFileName(path)} is read-only, has changed or has an unknown encoding.";
                    }

                    writes.Add(() => File.WriteAllText(path, XamlRename.Apply(text, edits), encoding));
                }
            }

            if (renamed != plan.Solution && !plan.Workspace.TryApplyChanges(renamed))
            {
                return "Nothing was renamed: the C# files are read-only or have changed. Try again.";
            }

            foreach (var write in writes)
            {
                write();
            }

            return null;
        }

        internal static async Task<Solution> RenameInCodeAsync(RenamePlan plan, string newName, CancellationToken cancellationToken)
        {
            var solution = plan.Solution;
            var primary = plan.Primary;

            if (plan.Linked.Count > 0)
            {
                // Mark the hand-written declaration, to find it again after replacing the uses.
                var marker = new SyntaxAnnotation();
                DocumentId primaryDocument = null;
                SyntaxNode declaration = null;
                if (primary != null)
                {
                    declaration = await primary.DeclaringSyntaxReferences.First(r => !XamlRoslynContext.IsGenerated(r.SyntaxTree.FilePath)).GetSyntaxAsync(cancellationToken);
                    primaryDocument = solution.GetDocument(declaration.SyntaxTree).Id;
                }

                var replacements = new Dictionary<DocumentId, Dictionary<int, (string Old, string New)>>();
                foreach (var (symbol, getName) in plan.Linked)
                {
                    var references = await SymbolFinder.FindReferencesAsync(symbol, solution, cancellationToken);
                    var locations = references.SelectMany(r => r.Locations).Select(l => l.Location)
                        .Concat(references.SelectMany(r => r.Definition.Locations))
                        .Concat(symbol.Locations)
                        .Concat((symbol as IMethodSymbol)?.PartialImplementationPart?.Locations ?? Enumerable.Empty<Location>());
                    foreach (var location in locations.Where(l => l.IsInSource && !XamlRoslynContext.IsGenerated(l.SourceTree.FilePath)))
                    {
                        var id = solution.GetDocument(location.SourceTree)?.Id;
                        if (id != null)
                        {
                            if (!replacements.TryGetValue(id, out var inDocument))
                            {
                                replacements.Add(id, inDocument = new Dictionary<int, (string, string)>());
                            }

                            inDocument[location.SourceSpan.Start] = (symbol.Name, getName(newName));
                        }
                    }
                }

                foreach (var id in replacements.Keys.Concat(primaryDocument is null ? Array.Empty<DocumentId>() : new[] { primaryDocument }).Distinct().ToList())
                {
                    var root = await solution.GetDocument(id).GetSyntaxRootAsync(cancellationToken);
                    if (id == primaryDocument)
                    {
                        root = root.ReplaceNode(declaration, declaration.WithAdditionalAnnotations(marker));
                    }

                    if (replacements.TryGetValue(id, out var inDocument))
                    {
                        var tokens = inDocument
                            .Select(r => (Token: root.FindToken(r.Key, findInsideTrivia: true), r.Value.Old, r.Value.New))
                            .Where(t => t.Token.IsKind(SyntaxKind.IdentifierToken) && t.Token.ValueText == t.Old)
                            .GroupBy(t => t.Token)
                            .ToDictionary(g => g.Key, g => g.First().New);
                        root = root.ReplaceTokens(tokens.Keys, (old, _) => SyntaxFactory.Identifier(tokens[old]).WithTriviaFrom(old));
                    }

                    solution = solution.WithDocumentSyntaxRoot(id, root);
                }

                if (primary != null)
                {
                    var document = solution.GetDocument(primaryDocument);
                    var node = (await document.GetSyntaxRootAsync(cancellationToken)).GetAnnotatedNodes(marker).First();
                    primary = (await document.GetSemanticModelAsync(cancellationToken)).GetDeclaredSymbol(node, cancellationToken);
                }
            }

            return primary is null
                ? solution
                : await Renamer.RenameSymbolAsync(solution, primary, new SymbolRenameOptions(), plan.GetPrimaryName(newName), cancellationToken);
        }

        private static void AddLinked(RenamePlan plan, INamedTypeSymbol type, string name, Func<string, string> getName)
        {
            if (type.GetMembers(name).FirstOrDefault() is { } symbol)
            {
                plan.Linked.Add((symbol, getName));
            }
        }

        private static bool IsHandWritten(ISymbol symbol) =>
            symbol.Locations.Any(l => l.IsInSource && !XamlRoslynContext.IsGenerated(l.SourceTree.FilePath));

        /// <summary>Identifies a member across projects, whose compilations have their own symbols.</summary>
        private static string GetKey(ISymbol symbol) =>
            $"{symbol.Kind}|{symbol.ContainingAssembly?.Name}|{symbol.ContainingType?.OriginalDefinition.ToDisplayString()}|{symbol.Name}";

        private static async Task ReportFailureAsync(string name, Exception ex)
        {
            Log.Logger.Error(ex, "Failed to rename {Name}", name);
            await NavigationHelper.SetStatusAsync($"Couldn't rename '{name}': {ex.Message}");
        }
    }

    /// <summary>
    /// Rename in C#: takes over from Roslyn's inline rename only when XAML uses the symbol, because
    /// Roslyn would leave those uses broken.
    /// </summary>
    [Export(typeof(ICommandHandler))]
    [ContentType("CSharp")]
    [Name("Avalonia C# and XAML rename")]
    [Order(Before = "Rename Command Handler")]
    internal sealed class CSharpXamlRenameCommandHandler : ICommandHandler<RenameCommandArgs>
    {
        private static readonly TimeSpan s_maxWait = TimeSpan.FromSeconds(5);

        public string DisplayName => "Avalonia: rename in C# and XAML";

        public CommandState GetCommandState(RenameCommandArgs args) => CommandState.Unspecified;

        public bool ExecuteCommand(RenameCommandArgs args, CommandExecutionContext executionContext)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(executionContext.OperationContext.UserCancellationToken);
                timeout.CancelAfter(s_maxWait);
                var position = args.TextView.Caret.Position.BufferPosition.Position;
                var plan = ThreadHelper.JoinableTaskFactory.Run(() => CreatePlanAsync(args.SubjectBuffer, position, timeout.Token));
                if (plan is null || plan.Xaml.Count == 0)
                {
                    return false;
                }

                Services.BackgroundWork.Start(() => XamlRenameService.ConfirmAndApplyAsync(plan), "AvaloniaVS/CSharpXamlRename");
                return true;
            }
            catch (OperationCanceledException)
            {
                Log.Logger.Information("Looking for XAML uses took too long; using the normal C# rename");
                return false;
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Checking for XAML uses failed; using the normal C# rename");
                return false;
            }
        }

        private static async Task<RenamePlan> CreatePlanAsync(ITextBuffer buffer, int position, CancellationToken cancellationToken)
        {
            // Resolve the symbol against the text as it is now.
            var workspace = await XamlRoslynContext.GetWorkspaceAsync();
            var path = XamlRoslynContext.GetFilePath(buffer);
            var solution = workspace.CurrentSolution;
            var document = path is null ? null : solution.GetDocument(solution.GetDocumentIdsWithFilePath(path).FirstOrDefault());
            if (document is null)
            {
                return null;
            }

            var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            var symbol = await SymbolFinder.FindSymbolAtPositionAsync(model, position, workspace, cancellationToken).ConfigureAwait(false);
            if (XamlBackedSymbol.TryCreate(symbol) is { Kind: XamlBackedSymbol.SymbolKind.NamedElement } named)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                var text = OpenXamlDocuments.GetBuffers().TryGetValue(named.XamlPath, out var open) ? open.CurrentSnapshot.GetText() : named.XamlText;
                var context = await XamlRoslynContext.CreateAsync(workspace, solution, named.XamlPath, cancellationToken);
                return context is null
                    ? null
                    : XamlRenameService.CreateElementNamePlan(context, named.XamlPath, text, symbol.Name, XamlRoslynContext.GetMetadataName(symbol.ContainingType));
            }

            return await XamlRenameService.CreateMemberPlanAsync(
                workspace, solution, symbol, await OpenXamlDocuments.GetTextsAsync(cancellationToken), cancellationToken);
        }
    }
}
