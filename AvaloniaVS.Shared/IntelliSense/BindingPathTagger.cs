using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Ide.CompletionEngine.Navigation;
using AvaloniaVS.Models;
using AvaloniaVS.Navigation;
using Microsoft.CodeAnalysis;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Shell.TableControl;
using Microsoft.VisualStudio.Shell.TableManager;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
using Serilog;
using Task = System.Threading.Tasks.Task;

namespace AvaloniaVS.IntelliSense
{
    [Export(typeof(ITaggerProvider))]
    [ContentType("xml")]
    [TagType(typeof(IErrorTag))]
    internal sealed class BindingPathTaggerProvider : ITaggerProvider
    {
        private readonly ITableManagerProvider _tableManagerProvider;

        [ImportingConstructor]
        public BindingPathTaggerProvider(ITableManagerProvider tableManagerProvider)
        {
            _tableManagerProvider = tableManagerProvider;
        }

        public ITagger<T> CreateTagger<T>(ITextBuffer buffer) where T : ITag
        {
            if (!buffer.Properties.TryGetProperty(typeof(XamlBufferMetadata), out XamlBufferMetadata metadata))
            {
                return null;
            }

            var tagger = buffer.Properties.GetOrCreateSingletonProperty(
                () => new BindingPathTagger(buffer, metadata, _tableManagerProvider));
            if (metadata.OpenViewCount > 0)
            {
                tagger.AddToErrorList();
            }

            return tagger as ITagger<T>;
        }
    }

    /// <summary>A binding path member that doesn't exist.</summary>
    internal sealed class BindingPathProblem
    {
        public int Start { get; set; }

        public string MemberName { get; set; }

        /// <summary>Metadata name of the type the member was looked up on.</summary>
        public string OwnerTypeName { get; set; }

        /// <summary>The likely intended name, or null.</summary>
        public string Suggestion { get; set; }

        /// <summary>Whether the owner is hand-written code, so the member can be created.</summary>
        public bool CanCreate { get; set; }

        /// <summary>The attribute that is bound, to guess the new member's type from.</summary>
        public string ElementTypeName { get; set; }

        public string AttributeName { get; set; }

        public string Message { get; set; }
    }

    /// <summary>
    /// Warns about compiled binding paths whose members don't exist, checked in the background
    /// against the live compilation shortly after the XAML or C# changes.
    /// </summary>
    internal sealed class BindingPathTagger : ITagger<IErrorTag>, ITableDataSource
    {
        public const string ErrorCode = "AVXAML002";

        private static readonly TimeSpan s_editDelay = TimeSpan.FromMilliseconds(600);
        private static readonly TimeSpan s_codeDelay = TimeSpan.FromMilliseconds(1500);

        private readonly ITextBuffer _buffer;
        private readonly XamlBufferMetadata _metadata;
        private readonly ITableManager _tableManager;
        private readonly string _path;
        private bool _isInErrorList;
        private VisualStudioWorkspace _workspace;
        private CancellationTokenSource _pending;
        // One object, because GetTags can read it on another thread.
        private Results _results;
        private ITableDataSink _sink;

        // Roslyn drops compilations nobody uses. Holding the last one keeps completion fast.
        private Compilation _compilation;

        public BindingPathTagger(ITextBuffer buffer, XamlBufferMetadata metadata, ITableManagerProvider tableManagerProvider)
        {
            _buffer = buffer;
            _metadata = metadata;
            _path = XamlRoslynContext.GetFilePath(buffer);
            _tableManager = tableManagerProvider.GetTableManager(StandardTables.ErrorsTable);
            _buffer.Changed += (_, _) => Schedule(s_editDelay);
            _metadata.CompiledBindingsByDefaultChanged += (_, _) => Schedule(TimeSpan.Zero);
        }

        public event EventHandler<SnapshotSpanEventArgs> TagsChanged;

        string ITableDataSource.SourceTypeIdentifier => StandardTableDataSources.ErrorTableDataSource;

        string ITableDataSource.Identifier => "Avalonia XAML binding path checks";

        string ITableDataSource.DisplayName => "AXAML Tools";

        /// <summary>Starts checking and reporting to the Error List (when an editor opens).</summary>
        public void AddToErrorList()
        {
            if (_isInErrorList)
            {
                return;
            }

            _isInErrorList = true;
            _tableManager.AddSource(this,
                StandardTableColumnDefinitions.ErrorCode,
                StandardTableColumnDefinitions.ErrorSeverity,
                StandardTableColumnDefinitions.Text,
                StandardTableColumnDefinitions.DocumentName,
                StandardTableColumnDefinitions.Line,
                StandardTableColumnDefinitions.Column);

            _workspace = (Package.GetGlobalService(typeof(SComponentModel)) as IComponentModel)?.GetService<VisualStudioWorkspace>();
            if (_workspace != null)
            {
                _workspace.WorkspaceChanged += OnWorkspaceChanged;
            }

            Schedule(TimeSpan.Zero);
        }

        /// <summary>Stops both (when the last editor closes), so nothing keeps the buffer alive.</summary>
        public void RemoveFromErrorList()
        {
            if (!_isInErrorList)
            {
                return;
            }

            _isInErrorList = false;
            Interlocked.Exchange(ref _pending, null)?.Cancel();
            if (_workspace != null)
            {
                _workspace.WorkspaceChanged -= OnWorkspaceChanged;
                _workspace = null;
            }

            _sink?.RemoveAllEntries();
            _tableManager.RemoveSource(this);
            _sink = null;
            _compilation = null;
            _results = null;
        }

        /// <summary>The problem at <paramref name="position"/>, if the text there hasn't changed since it was found.</summary>
        public BindingPathProblem FindProblem(ITextSnapshot snapshot, int position, out SnapshotSpan span)
        {
            foreach (var (problem, problemSpan) in GetProblems(snapshot))
            {
                if (position >= problemSpan.Start && position <= problemSpan.End)
                {
                    span = problemSpan;
                    return problem;
                }
            }

            span = default;
            return null;
        }

        public IEnumerable<ITagSpan<IErrorTag>> GetTags(NormalizedSnapshotSpanCollection spans)
        {
            if (spans.Count == 0)
            {
                yield break;
            }

            foreach (var (problem, span) in GetProblems(spans[0].Snapshot))
            {
                if (spans.IntersectsWith(new NormalizedSnapshotSpanCollection(span)))
                {
                    yield return new TagSpan<IErrorTag>(span, new ErrorTag(PredefinedErrorTypeNames.Warning, problem.Message));
                }
            }
        }

        IDisposable ITableDataSource.Subscribe(ITableDataSink sink)
        {
            _sink = sink;
            Publish();
            return new TableSubscription(() =>
            {
                if (_sink == sink)
                {
                    _sink = null;
                }
            });
        }

        internal static IReadOnlyList<BindingPathProblem> Check(XamlRoslynContext context, XamlDocument document, bool compiledByDefault, CancellationToken cancellationToken)
        {
            var problems = new List<BindingPathProblem>();
            var typeSource = new RoslynXamlTypeSource(context);
            var resolver = new XamlTypeNameResolver(document.Text, null, typeSource);
            foreach (var path in XamlBindingPaths.FindCheckable(document, compiledByDefault, typeSource: typeSource))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ITypeSymbol type = context.GetType(path.RootTypeName);

                foreach (var segment in path.Segments)
                {
                    if (!BindableMembers.IsKnown(type))
                    {
                        break;
                    }

                    var member = BindableMembers.Find(type, segment.Name);
                    if (member is null)
                    {
                        // A field isn't bindable, but say nothing rather than claim it doesn't exist.
                        if (!XamlRoslynContext.FindMembers(type, segment.Name).Any())
                        {
                            problems.Add(CreateProblem(path, segment, type, resolver));
                        }

                        break;
                    }

                    type = BindableMembers.Follow(member.Type, segment.Suffix);
                }
            }

            return problems;
        }

        private static BindingPathProblem CreateProblem(XamlBindingPath path, XamlPathSegment segment, ITypeSymbol type, XamlTypeNameResolver resolver)
        {
            var suggestion = NameSuggester.FindClosest(segment.Name, BindableMembers.GetAll(type).Select(m => m.Name));
            var location = XamlRoslynContext.GetBestLocation(type);
            return new BindingPathProblem
            {
                Start = segment.Start,
                MemberName = segment.Name,
                OwnerTypeName = type is INamedTypeSymbol named ? XamlRoslynContext.GetMetadataName(named) : null,
                Suggestion = suggestion,
                CanCreate = type.TypeKind is TypeKind.Class or TypeKind.Struct && location != null &&
                    !XamlRoslynContext.IsGenerated(location.SourceTree?.FilePath) &&
                    segment.Equals(path.Segments[path.Segments.Count - 1]),
                ElementTypeName = resolver.Resolve(path.Element.Name),
                AttributeName = path.Attribute.Name,
                Message = $"'{segment.Name}' doesn't exist on '{type.Name}', so this binding won't compile." +
                    (suggestion is null ? "" : $" Did you mean '{suggestion}'?"),
            };
        }

        private IEnumerable<(BindingPathProblem, SnapshotSpan)> GetProblems(ITextSnapshot snapshot)
        {
            if (_results is not { } results)
            {
                yield break;
            }

            foreach (var problem in results.Problems)
            {
                var original = new SnapshotSpan(results.Snapshot, problem.Start, problem.MemberName.Length);
                var span = original.TranslateTo(snapshot, SpanTrackingMode.EdgeExclusive);
                if (span.GetText() == problem.MemberName)
                {
                    yield return (problem, span);
                }
            }
        }

        private void OnWorkspaceChanged(object sender, WorkspaceChangeEventArgs e)
        {
            // Not for edits to the XAML itself (an additional document): Buffer.Changed covers those.
            if (e.Kind is not (WorkspaceChangeKind.AdditionalDocumentChanged or WorkspaceChangeKind.DocumentInfoChanged))
            {
                Schedule(s_codeDelay);
            }
        }

        private void Schedule(TimeSpan delay)
        {
            if (!_isInErrorList)
            {
                return;
            }

            var source = new CancellationTokenSource();
            Interlocked.Exchange(ref _pending, source)?.Cancel();
            var token = source.Token;
            Services.BackgroundWork.Start(async () =>
            {
                try
                {
                    await Task.Delay(delay, token).ConfigureAwait(false);
                    await CheckAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Log.Logger.Debug(ex, "Couldn't check binding paths in {Path}", _path);
                }
            }, "AvaloniaVS/CheckBindingPaths");
        }

        private async Task CheckAsync(CancellationToken cancellationToken)
        {
            // Get off the UI thread: this can start there, and compiling is slow.
            await TaskScheduler.Default;

            var snapshot = _buffer.CurrentSnapshot;
            var context = await XamlRoslynContext.CreateAsync(_path, cancellationToken).ConfigureAwait(false);
            var problems = context is null
                ? Array.Empty<BindingPathProblem>()
                : await Task.Run(() => Check(context, XamlDocumentCache.Get(snapshot), _metadata.CompiledBindingsByDefault == true, cancellationToken), cancellationToken).ConfigureAwait(false);

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (!_isInErrorList)
            {
                return;
            }

            _compilation = context?.Compilation;
            _results = new Results(snapshot, problems);
            Publish();

            var current = _buffer.CurrentSnapshot;
            TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(current, 0, current.Length)));
        }

        private void Publish()
        {
            var entries = GetProblems(_buffer.CurrentSnapshot)
                .Select(p =>
                {
                    var line = p.Item2.Start.GetContainingLine();
                    return (ITableEntry)new Entry(_path, p.Item1.Message, line.LineNumber, p.Item2.Start - line.Start);
                })
                .ToList();
            _sink?.AddEntries(entries, removeAllEntries: true);
        }

        private sealed class Results
        {
            public Results(ITextSnapshot snapshot, IReadOnlyList<BindingPathProblem> problems)
            {
                Snapshot = snapshot;
                Problems = problems;
            }

            public ITextSnapshot Snapshot { get; }

            public IReadOnlyList<BindingPathProblem> Problems { get; }
        }

        private sealed class Entry : TableEntryBase
        {
            private readonly string _path;
            private readonly string _message;
            private readonly int _line;
            private readonly int _column;

            public Entry(string path, string message, int line, int column)
            {
                _path = path;
                _message = message;
                _line = line;
                _column = column;
            }

            public override bool TryGetValue(string keyName, out object content)
            {
                content = keyName switch
                {
                    StandardTableKeyNames.ErrorCode => ErrorCode,
                    StandardTableKeyNames.ErrorSeverity => __VSERRORCATEGORY.EC_WARNING,
                    StandardTableKeyNames.Text => _message,
                    StandardTableKeyNames.DocumentName => _path,
                    StandardTableKeyNames.Line => _line,
                    StandardTableKeyNames.Column => _column,
                    StandardTableKeyNames.BuildTool => "AXAML Tools",
                    _ => null,
                };
                return content != null;
            }
        }
    }
}
