using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Avalonia.Ide.CompletionEngine;
using System.Windows.Input;
using Avalonia.Ide.CompletionEngine.Navigation;
using Avalonia.Ide.CompletionEngine.AssemblyMetadata;
using Avalonia.Ide.CompletionEngine.DnlibMetadataProvider;
using AvaloniaVS.Models;
using AvaloniaVS.Services;
using AvaloniaVS.Shared.Services;
using EnvDTE;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Threading;
using Serilog;
using VSLangProj;
using Task = System.Threading.Tasks.Task;

namespace AvaloniaVS.Views
{
    public enum AvaloniaDesignerView
    {
        Split,
        Design,
        Source,
    }

    /// <summary>
    /// The Avalonia XAML designer control.
    /// </summary>
    internal partial class AvaloniaDesigner : UserControl, IDisposable
    {
        private static readonly DependencyPropertyKey TargetsPropertyKey =
            DependencyProperty.RegisterReadOnly(
                nameof(Targets),
                typeof(IReadOnlyList<DesignerRunTarget>),
                typeof(AvaloniaDesigner),
                new PropertyMetadata());

        public static readonly DependencyProperty SelectedTargetProperty =
            DependencyProperty.Register(
                nameof(SelectedTarget),
                typeof(DesignerRunTarget),
                typeof(AvaloniaDesigner),
                new PropertyMetadata(HandleSelectedTargetChanged));

        public static readonly DependencyProperty SplitOrientationProperty =
            DependencyProperty.Register(
                nameof(SplitOrientation),
                typeof(Orientation),
                typeof(AvaloniaDesigner),
                new PropertyMetadata(Orientation.Horizontal, HandleSplitOrientationChanged));

        public static readonly DependencyProperty ViewProperty =
            DependencyProperty.Register(
                nameof(View),
                typeof(AvaloniaDesignerView),
                typeof(AvaloniaDesigner),
                new PropertyMetadata(AvaloniaDesignerView.Split, HandleViewChanged));

        public static readonly DependencyProperty TargetsProperty =
            TargetsPropertyKey.DependencyProperty;

        public static readonly DependencyProperty ZoomLevelProperty =
            DependencyProperty.Register(
                nameof(ZoomLevel),
                typeof(string),
                typeof(AvaloniaDesigner),
                new PropertyMetadata("100%", HandleZoomLevelChanged));



        public static string[] ZoomLevels { get; } = AvaloniaVS.ZoomLevels.Levels;


        private static readonly GridLength ZeroStar = new GridLength(0, GridUnitType.Star);
        private static readonly GridLength OneStar = new GridLength(1, GridUnitType.Star);
        private readonly Throttle<ITextSnapshot> _throttle;
        private readonly ColumnDefinition _previewCol = new ColumnDefinition { Width = OneStar };
        private readonly ColumnDefinition _codeCol = new ColumnDefinition { Width = OneStar };
        private Project _project;
        private IWpfTextViewHost _editor;
        private string _xamlPath;
        private bool _loadingTargets;
        private bool _isStarted;
        private bool _isPaused;
        private bool _isBuilding;
        private DateTime _lastCrashRestart = DateTime.MinValue;
        private static readonly TimeSpan CrashRestartWindow = TimeSpan.FromSeconds(60);
        private SemaphoreSlim _startingProcess = new SemaphoreSlim(1, 1);
        private bool _disposed;
        private double _scaling = 1;
        private AvaloniaDesignerView _unPausedView;
        private bool _buildRequired;
        private bool _firstFrame = true;
        private readonly Throttle<double> _previewResizethrottle;

        /// <summary>
        /// Initializes a new instance of the <see cref="AvaloniaDesigner"/> class.
        /// </summary>
        public AvaloniaDesigner()
        {
            InitializeComponent();

            _throttle = new Throttle<ITextSnapshot>(TimeSpan.FromMilliseconds(300), UpdateXaml);
            _previewResizethrottle = new(TimeSpan.FromMilliseconds(500), UpdateScaling);
            Process = new PreviewerProcess();
            Process.ErrorChanged += ErrorChanged;
            Process.FrameReceived += FrameReceived;
            Process.ProcessExited += ProcessExited;
            previewer.Process = Process;
            previewer.RestartRequested += (_, _) => RestartProcessAsync().FireAndForget();
            previewer.ErrorLocationRequested += (_, location) => NavigateToXaml(location.Line, location.Column);
            previewer.PreviewClicked += (_, click) => BackgroundWork.Start(() => PickAndNavigateAsync(click), "AvaloniaVS/PreviewPick");
            pausedMessage.Visibility = Visibility.Collapsed;
            UpdateLayoutForView();

            Loaded += (s, e) =>
            {
                StartStopProcessAsync().FireAndForget();
            };
        }

        /// <summary>
        /// Gets or sets the paused state of the designer.
        /// </summary>
        public bool IsPaused
        {
            get => _isPaused;
            set
            {
                if (_isPaused != value)
                {
                    Log.Logger.Debug("Setting pause state to {State}", value);

                    _isPaused = value;
                    StartStopProcessAsync().FireAndForget();

                    if (value)
                    {
                        _unPausedView = View;
                        // Hide the designer and only show the xaml source when debugging
                        // This matches UWP/WPF's designer
                        View = AvaloniaDesignerView.Source;
                    }
                    else
                    {
                        View = _unPausedView;
                    }
                }
            }
        }

        /// <summary>
        /// Gets or sets a value indicating whether a build is running.
        /// </summary>
        /// <remarks>
        /// The previewer host loads the project's output assemblies, so it is stopped while
        /// building to avoid locking them. Unlike <see cref="IsPaused"/> (debugging), the view
        /// isn't switched to Source and the last rendered frame stays on screen; the preview
        /// restarts automatically when the build finishes.
        /// </remarks>
        public bool IsBuilding
        {
            get => _isBuilding;
            set
            {
                if (_isBuilding != value)
                {
                    Log.Logger.Debug("Setting building state to {State}", value);
                    _isBuilding = value;
                    StartStopProcessAsync().FireAndForget();
                }
            }
        }

        /// <summary>
        /// Gets the previewer process used by the designer.
        /// </summary>
        public PreviewerProcess Process { get; }

        /// <summary>
        /// Gets the list of targets that the designer can use to preview the XAML.
        /// </summary>
        public IReadOnlyList<DesignerRunTarget> Targets
        {
            get => (IReadOnlyList<DesignerRunTarget>)GetValue(TargetsProperty);
            private set => SetValue(TargetsPropertyKey, value);
        }

        /// <summary>
        /// Gets or sets the selected target.
        /// </summary>
        public DesignerRunTarget SelectedTarget
        {
            get => (DesignerRunTarget)GetValue(SelectedTargetProperty);
            set => SetValue(SelectedTargetProperty, value);
        }

        /// <summary>
        /// Gets or sets the orientation of the split view.
        /// </summary>
        public Orientation SplitOrientation
        {
            get => (Orientation)GetValue(SplitOrientationProperty);
            set => SetValue(SplitOrientationProperty, value);
        }

        /// <summary>
        /// Gets or sets whether the split view panes are swapped.
        /// </summary>
        public bool PreviewAndXamlPanesSwapped
        {
            get => SplitOrientation switch
            {
                Orientation.Horizontal => Grid.GetRow(editorHost) != 0,
                Orientation.Vertical => Grid.GetColumn(editorHost) != 0,
                _ => throw new NotSupportedException(),
            };

            set
            {
                if (value == PreviewAndXamlPanesSwapped)
                {
                    return;
                }

                switch (SplitOrientation)
                {
                    case Orientation.Horizontal:
                        if (value)
                        {
                            Grid.SetRow(editorHost, 2);
                            Grid.SetRow(previewer, 0);
                        }
                        else
                        {
                            Grid.SetRow(editorHost, 0);
                            Grid.SetRow(previewer, 2);
                        }
                        break;

                    case Orientation.Vertical:
                        if (value)
                        {
                            Grid.SetColumn(editorHost, 2);
                            Grid.SetColumn(previewer, 0);
                        }
                        else
                        {
                            Grid.SetColumn(editorHost, 0);
                            Grid.SetColumn(previewer, 2);
                        }
                        break;

                    default:
                        throw new NotSupportedException();
                }
            }
        }

        /// <summary>
        /// Gets or sets the type of view to display.
        /// </summary>
        public AvaloniaDesignerView View
        {
            get => (AvaloniaDesignerView)GetValue(ViewProperty);
            set => SetValue(ViewProperty, value);
        }

        /// <summary>
        /// Gets or sets the zoom level as a string.
        /// </summary>
        public string ZoomLevel
        {
            get => (string)GetValue(ZoomLevelProperty);
            set => SetValue(ZoomLevelProperty, value);
        }

        protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
        {
            if (e.Property == SelectedTargetProperty)
            {
                previewer.SelectedProject = SelectedTarget.Project;
            }
            base.OnPropertyChanged(e);
        }

        /// <summary>
        /// Starts the designer.
        /// </summary>
        /// <param name="project">The project containing the XAML file.</param>
        /// <param name="xamlPath">The path to the XAML file.</param>
        /// <param name="editor">The VS text editor control host.</param>
        public void Start(Project project, string xamlPath, IWpfTextViewHost editor)
        {
            Log.Logger.Verbose("Started AvaloniaDesigner.Start()");

            if (_isStarted)
            {
                throw new InvalidOperationException("The designer has already been started.");
            }

            _project = project ?? throw new ArgumentNullException(nameof(project));
            _xamlPath = xamlPath ?? throw new ArgumentNullException(nameof(xamlPath));
            _editor = editor ?? throw new ArgumentNullException(nameof(editor));

            InitializeEditor();
            ReadCompiledBindingsSetting();
            UpdateWindowChrome(_editor.TextView.TextSnapshot);
            Navigation.XamlRoslynContext.WarmUp(xamlPath);
            LoadTargetsAndStartProcessAsync().FireAndForget();

            Log.Logger.Verbose("Finished AvaloniaDesigner.Start()");
        }

        /// <summary>
        /// Invalidates the intellisense completion metadata.
        /// </summary>
        /// <remarks>
        /// Should be called when the designer is paused; when unpaused the completion metadata
        /// will be updated.
        /// </remarks>
        public void InvalidateCompletionMetadata()
        {
            var buffer = _editor.TextView.TextBuffer;

            if (buffer.Properties.TryGetProperty<XamlBufferMetadata>(
                    typeof(XamlBufferMetadata),
                    out var metadata))
            {
                metadata.NeedInvalidation = true;
            }
        }

        /// <summary>
        /// Disposes of the designer and all resources.
        /// </summary>
        public void Dispose()
        {
            _disposed = true;

            if (_editor?.TextView.TextBuffer is ITextBuffer2 oldBuffer)
            {
                oldBuffer.ChangedOnBackground -= TextChanged;
            }

            if (_editor?.IsClosed == false)
            {
                _editor.Close();
            }

            Process.FrameReceived -= FrameReceived;

            _throttle.Dispose();
            previewer.Dispose();
            Process.Dispose();
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            Process.SetScalingAsync(newDpi.DpiScaleX * _scaling).FireAndForget();
        }

        private void InitializeEditor()
        {
            // The HostControl for the IWpfTextViewHost comes parented to two borders,
            // find the root and use that for insertion into our designer pane.
            // The old code unparented the WPF control from the inner border, which is fine,
            // but this feels safer incase anything changes in the future
            var content = _editor.HostControl as FrameworkElement;
            var parent = VisualTreeHelper.GetParent(content);
            while (parent != null)
            {
                content = parent as FrameworkElement;
                parent = VisualTreeHelper.GetParent(content);
            }

            editorHost.Child = content;

            _editor.TextView.TextBuffer.Properties.RemoveProperty(typeof(PreviewerProcess));
            _editor.TextView.TextBuffer.Properties.AddProperty(typeof(PreviewerProcess), Process);

            _editor.TextView.Properties.RemoveProperty(typeof(AvaloniaDesigner));
            _editor.TextView.Properties.AddProperty(typeof(AvaloniaDesigner), this);

            if (_editor.TextView.TextBuffer is ITextBuffer2 newBuffer)
            {
                newBuffer.ChangedOnBackground += TextChanged;
            }
        }

        private async Task LoadTargetsAndStartProcessAsync()
        {
            Log.Logger.Verbose("Started AvaloniaDesigner.LoadTargetsAndStartProcessAsync()");

            await LoadTargetsAsync();

            if (!_disposed)
            {
                _isStarted = true;
                await StartStopProcessAsync();
            }

            Log.Logger.Verbose("Finished AvaloniaDesigner.LoadTargetsAndStartProcessAsync()");
        }

        private async Task LoadTargetsAsync()
        {
            Log.Logger.Verbose("Started AvaloniaDesigner.LoadTargetsAsync()");

            _loadingTargets = true;

            try
            {
                var projects = await AvaloniaPackage.SolutionService.GetProjectsAsync();

                bool IsValidTarget(ProjectInfo project)
                {
                    return project.IsExecutable &&
                        project.References.Contains("Avalonia.DesignerSupport") &&
                        (project.Project == _project || project.ProjectReferences.Contains(_project));
                }

                bool IsValidOutput(ProjectOutputInfo output)
                {
                    return (output.IsNetCore || output.IsNetFramework)
                        && output.RuntimeIdentifier != "browser-wasm"
                        && (output.TargetPlatformIdentifier == ""
                            || string.Equals(output.TargetPlatformIdentifier, "windows", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(output.TargetPlatformIdentifier, "macos", StringComparison.OrdinalIgnoreCase));
                }

                string GetXamlAssembly(ProjectOutputInfo output)
                {
                    var project = projects.FirstOrDefault(x => x.Project == _project);

                    // Ideally we'd have the path to the `project` assembly that `output` uses, but
                    // I'm not sure how to get that information, so instead look for a netcore output
                    // or failing that a netstandard output, and pray.
                    return project?.Outputs
                        .OrderBy(x => !x.IsNetCore)
                        .ThenBy(x => !x.IsNetStandard)
                        .FirstOrDefault()?
                        .TargetAssembly;
                }

                var oldSelectedTarget = SelectedTarget;

                // Prefer the project that owns the XAML. Test projects go last: their generated
                // entry point has no BuildAvaloniaApp method, so they usually can't host a preview.
                Targets = (from project in projects
                           where IsValidTarget(project)
                           orderby project.Project != _project, project.IsTestProject, !project.IsStartupProject, project.Name
                           from output in project.Outputs
                           where IsValidOutput(output)
                           select new DesignerRunTarget
                           {
                               Name = $"{project.Name} [{output.TargetFramework}]",
                               ExecutableAssembly = output.TargetAssembly,
                               XamlAssembly = GetXamlAssembly(output),
                               HostApp = output.HostApp,
                               Project = project.Project,
                               IsNetFramework = output.IsNetFramework
                           }).ToList();

                SelectedTarget = Targets.FirstOrDefault(t => t.Name == oldSelectedTarget?.Name) ?? Targets.FirstOrDefault();
            }
            finally
            {
                _loadingTargets = false;
            }

            Log.Logger.Verbose("Finished AvaloniaDesigner.LoadTargetsAsync()");
        }

        private async Task StartStopProcessAsync()
        {
            if (!_isStarted)
            {
                return;
            }

            // Change: keep the preview process alive even if we're in 
            // Source only mode - it prevents the error icon from showing because
            // of process exited and keeps the Error tagger active
            if (IsPaused || IsBuilding)
            {
                pausedMessage.Text = IsPaused
                    ? "The designer is paused while debugging."
                    : "Building\u2026 the preview will refresh when the build finishes.";
                pausedMessage.Visibility = Visibility.Visible;
                Process.Stop();
            }
            else if (!Process.IsRunning && IsLoaded)
            {
                pausedMessage.Visibility = Visibility.Collapsed;

                if (SelectedTarget == null)
                {
                    await LoadTargetsAsync();
                }

                await StartProcessAsync();
            }
        }

        public bool TryProcessZoomLevelValue(out double scaling)
        {
            scaling = 1;
            var zoomLevel = ZoomLevel;
            if (string.IsNullOrEmpty(zoomLevel))
                return false;

            BitmapSource bitmap = default;

            if (Process.IsReady)
            {
                bitmap = Process.Bitmap;
            }

            if (bitmap is not null && zoomLevel.StartsWith("Fit All", StringComparison.OrdinalIgnoreCase) == true)
            {
                var processScaling = Process.Scaling;
                var viewportSize = previewer.GetViewportSize(10);
                double x = viewportSize.Width / (bitmap.Width / processScaling);
                double y = viewportSize.Height / (bitmap.Height / processScaling);

                scaling = Math.Round(Math.Min(x, y), 2, MidpointRounding.ToEven);

                return true;
            }
            else if (bitmap is not null && zoomLevel.StartsWith("Fit to Width", StringComparison.OrdinalIgnoreCase) == true)
            {
                var processScaling = Process.Scaling;
                var viewportSize = previewer.GetViewportSize(10);
                double x = viewportSize.Width / (bitmap.Width / processScaling);
                //double y = viewportSize.Height / (bitmap.Height / processScaling);

                scaling = Math.Round(x, 2, MidpointRounding.ToEven);

                return true;
            }
            else if (double.TryParse(ZoomLevel.TrimEnd('%'), NumberStyles.Number, CultureInfo.InvariantCulture, out double zoomPercent)
                     && zoomPercent > 0 && zoomPercent <= 1000)
            {
                scaling = zoomPercent / 100;
                return true;
            }

            return false;
        }

        private async Task StartProcessAsync()
        {
            Log.Logger.Verbose("Started AvaloniaDesigner.StartProcessAsync()");

            ShowPreview();

            var assemblyPath = SelectedTarget?.XamlAssembly;
            var executablePath = SelectedTarget?.ExecutableAssembly;
            var hostAppPath = SelectedTarget?.HostApp;
            var isNetFx = SelectedTarget?.IsNetFramework;

            if (assemblyPath != null && executablePath != null && string.IsNullOrEmpty(hostAppPath))
            {
                Log.Logger.Error("No previewer host found for {ExecutablePath}", executablePath);
                ShowError(
                    "Previewer Not Found",
                    $"Couldn't find Avalonia's previewer host (Avalonia.Designer.HostApp) for '{SelectedTarget.Name}'. " +
                    "Make sure the project references Avalonia, has been restored, and has been built at least once.");
            }
            else if (assemblyPath != null && executablePath != null && hostAppPath != null && isNetFx != null)
            {
                RebuildMetadata(assemblyPath, executablePath);

                _buildRequired = false;

                try
                {
                    await _startingProcess.WaitAsync();

                    if (!IsPaused && !IsBuilding)
                    {
                        await Process.SetScalingAsync(VisualTreeHelper.GetDpi(this).DpiScaleX * _scaling);
                        await Process.StartAsync(assemblyPath, executablePath, hostAppPath, (bool)isNetFx);
                        await Process.UpdateXamlAsync(PrepareXamlForPreview(_editor.TextView.TextSnapshot.GetText()));
                    }
                }
                catch (ApplicationException ex)
                {
                    // Don't display an error here: ProcessExited should handle that.
                    Log.Logger.Debug(ex, "Process.StartAsync exited with error");
                }
                catch (FileNotFoundException ex)
                {
                    _buildRequired = true;
                    ShowError("Build Required", ex.Message);
                    Log.Logger.Debug(ex, "StartAsync could not find executable");
                }
                catch (Exception ex)
                {
                    ShowError("Error", ex.Message);
                    Log.Logger.Debug(ex, "StartAsync exception");
                }
                finally
                {
                    _startingProcess.Release();
                }
            }
            else
            {
                Log.Logger.Error("No executable found");

                // This message is unfortunate but I can't work out how to tell when all references
                // have finished loading for all projects in the solution.
                ShowError(
                    "No Executable",
                    "Reference the library from an executable or wait for the solution to finish loading.");
            }

            Log.Logger.Verbose("Finished AvaloniaDesigner.StartProcessAsync()");
        }

        private string GetReferencesFilePath(IVsBuildPropertyStorage storage)
        {
            // .NET 8 SDK Artifacts output layout
            // https://learn.microsoft.com/en-us/dotnet/core/sdk/artifacts-output
            // Example
            // MSBuildProjectDirectory: X:\abcd\src\Mobius.Windows\
            // IntermediateOutputPath: X:\abcd\src\artifacts\obj\Mobius.Windows\debug_net8.0-windows10.0.19041.0

            var intermediateOutputPath = GetMSBuildProperty("IntermediateOutputPath", storage);
            if (Path.IsPathRooted(intermediateOutputPath))
            {
                return Path.Combine(intermediateOutputPath, "Avalonia", "references");
            }
            else
            {
                var projDir = GetMSBuildProperty("MSBuildProjectDirectory", storage);
                return Path.Combine(projDir, intermediateOutputPath.TrimStart(Path.DirectorySeparatorChar), "Avalonia", "references");
            }
        }

        private void RebuildMetadata(string assemblyPath, string executablePath)
        {
            
            assemblyPath ??= SelectedTarget?.XamlAssembly;
            var project = SelectedTarget?.Project;

            if (assemblyPath != null && project != null)
            {
                var buffer = _editor.TextView.TextBuffer;
                var metadata = buffer.Properties.GetOrCreateSingletonProperty(
                    typeof(XamlBufferMetadata),
                    () => new XamlBufferMetadata());
                buffer.Properties["AssemblyName"] = Path.GetFileNameWithoutExtension(assemblyPath);

                if (metadata.CompletionMetadata == null || metadata.NeedInvalidation)
                {
                    Func<IAssemblyProvider> assemblyProviderFunc = () =>
                    {
                        if (VsProjectAssembliesProvider.TryCreate(project, assemblyPath) is { } vsProjectAsmProvider)
                        {
                            return vsProjectAsmProvider;
                        }
                        else if (GetReferencesFilePath(GetMSBuildPropertyStorage(project)) is { } referencesPath
                            && File.Exists(referencesPath))
                        {
                            return new ReferenceFileAssemblyProvider(referencesPath, assemblyPath);
                        }
                        return new DepsJsonFileAssemblyProvider(executablePath, assemblyPath);
                    };

                    LoadMetadataThenRefreshPreviewAsync(executablePath, assemblyProviderFunc, metadata).FireAndForget();
                }
            }
        }

        /// <summary>
        /// Loads completion metadata, then resends the XAML: the first preview may have been sent
        /// before the metadata existed, so its event handlers couldn't be removed yet.
        /// </summary>
        private async Task LoadMetadataThenRefreshPreviewAsync(string executablePath, Func<IAssemblyProvider> assemblyProviderFunc, XamlBufferMetadata metadata)
        {
            await CreateCompletionMetadataAsync(executablePath, assemblyProviderFunc, metadata);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

            if (!_disposed && Process.IsReady && _editor?.TextView is { } view)
            {
                await Process.UpdateXamlAsync(PrepareXamlForPreview(view.TextSnapshot.GetText()));
            }
        }

        /// <summary>
        /// The XAML as sent to the previewer: event handler attributes are blanked out, so clicking
        /// in the interactive preview never runs code-behind handlers. Unchanged until completion
        /// metadata has loaded (it's needed to tell events from properties).
        /// </summary>
        private string PrepareXamlForPreview(string text)
        {
            var buffer = _editor?.TextView.TextBuffer;
            if (buffer is null ||
                !buffer.Properties.TryGetProperty(typeof(XamlBufferMetadata), out XamlBufferMetadata metadata) ||
                metadata.CompletionMetadata is null)
            {
                return text;
            }

            try
            {
                buffer.Properties.TryGetProperty("AssemblyName", out string assemblyName);
                var helper = new CompletionEngine.MetadataHelper();
                helper.SetMetadata(metadata.CompletionMetadata, text, assemblyName);
                return XamlPreviewTransform.RemoveEventHandlers(XamlDocument.Parse(text), helper);
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Couldn't remove event handlers from the preview XAML");
                return text;
            }
        }

        private static Dictionary<string, Task<Metadata>> _metadataCache;

        // Kept in a field on purpose: DTE event objects stop raising events once they're collected.
        private static BuildEvents _metadataCacheBuildEvents;
        private static bool _isBuildRunning;

        private static readonly MetadataReader _metadataReader = new(new DnlibMetadataProvider());

        private static async Task CreateCompletionMetadataAsync(
            string executablePath,
            Func<IAssemblyProvider> assemblyProviderFunc,
            XamlBufferMetadata target)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

            if (_metadataCache == null)
            {
                _metadataCache = new Dictionary<string, Task<Metadata>>();
                var dte = (DTE)Package.GetGlobalService(typeof(DTE));

                _metadataCacheBuildEvents = dte.Events.BuildEvents;
                _metadataCacheBuildEvents.OnBuildBegin += (s, e) =>
                {
                    _isBuildRunning = true;
                    _metadataCache.Clear();
                };
                _metadataCacheBuildEvents.OnBuildDone += (s, e) => _isBuildRunning = false;
            }

            Log.Logger.Information("Started AvaloniaDesigner.CreateCompletionMetadataAsync() for {ExecutablePath}", executablePath);

            Task<Metadata> metadataLoad = null;

            try
            {
                var sw = Stopwatch.StartNew();

                if (!_metadataCache.TryGetValue(executablePath, out metadataLoad))
                {
                    var assemblyProvider = assemblyProviderFunc();
                    metadataLoad = Task.Run(() => _metadataReader.GetForTargetAssembly(assemblyProvider));

                    // Assemblies read during a build may be about to change, so don't keep the result.
                    if (!_isBuildRunning)
                    {
                        _metadataCache[executablePath] = metadataLoad;
                    }
                }

                target.CompletionMetadata = await metadataLoad;

                target.NeedInvalidation = false;

                sw.Stop();

                Log.Logger.Verbose("Finished AvaloniaDesigner.CreateCompletionMetadataAsync() took {Time} for {ExecutablePath}", sw.Elapsed, executablePath);
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "Error creating XAML completion metadata");

                // Don't cache the failure, so the next request tries again.
                if (metadataLoad != null &&
                    _metadataCache.TryGetValue(executablePath, out var cached) &&
                    cached == metadataLoad)
                {
                    _metadataCache.Remove(executablePath);
                }
            }
            finally
            {
                Log.Logger.Verbose("Finished AvaloniaDesigner.CreateCompletionMetadataAsync()");
            }
        }

        private async void ErrorChanged(object sender, EventArgs e)
        {
            if (Process.Error != null)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                // Keep the last good frame visible with an error banner over it.
                ShowMarkupError(Process.Error);
            }
            else if (Process.Bitmap == null)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                ShowError("Invalid Markup", "Check the Error List for more information.");
            }
            else if (Process.Error == null)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                ShowPreview();
            }
        }

        private async void FrameReceived(object sender, EventArgs e)
        {
            if (Process.Bitmap != null && Process.Error == null)
            {
                if (_firstFrame)
                {
                    _firstFrame = false;
                    if (TryProcessZoomLevelValue(out var scaling))
                    {
                        UpdateScaling(scaling);
                    }
                }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                ShowPreview();
            }
        }

        private async void ProcessExited(object sender, EventArgs e)
        {
            _firstFrame = true;

            if (IsPaused || IsBuilding || _disposed || Process.LastExitWasRequested)
            {
                return;
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

            // Restart once automatically; if it crashes again soon after, stop and explain.
            var now = DateTime.UtcNow;
            if (now - _lastCrashRestart > CrashRestartWindow)
            {
                _lastCrashRestart = now;
                Log.Logger.Warning("Previewer exited unexpectedly (code {ExitCode}); restarting", Process.LastExitCode);
                await RestartProcessAsync();
                return;
            }

            var message = Process.LastExitCode is int code
                ? $"The previewer process exited unexpectedly with code {code}."
                : "The previewer process exited unexpectedly.";

            var output = LastLines(Process.RecentOutput, 8);
            if (!string.IsNullOrWhiteSpace(output))
            {
                message += Environment.NewLine + Environment.NewLine + output;
            }

            message += Environment.NewLine + Environment.NewLine + "The full log is in the Output window (AXAML Tools).";

            ShowError("Process Exited", message, canRestart: true);
        }

        private async Task RestartProcessAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

            if (_disposed || IsPaused || IsBuilding)
            {
                return;
            }

            Process.Stop();
            await StartProcessAsync();
        }

        /// <summary>
        /// Clicking the preview selects the clicked control's tag in the XAML. The previewer can't
        /// hit-test, so this renders an ID-coloured copy of the XAML out of sight and reads the
        /// colour under the click (see <see cref="XamlPicking"/>).
        /// </summary>
        private async Task PickAndNavigateAsync(AvaloniaPreviewer.PreviewClickEventArgs click)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

            var buffer = _editor?.TextView.TextBuffer;
            if (buffer is null || !Process.IsReady)
            {
                return;
            }

            if (!buffer.Properties.TryGetProperty(typeof(XamlBufferMetadata), out XamlBufferMetadata metadata) ||
                metadata.CompletionMetadata is null)
            {
                await Navigation.NavigationHelper.SetStatusAsync("Build the project so the preview can find controls in the XAML.");
                return;
            }

            var snapshot = buffer.CurrentSnapshot;
            buffer.Properties.TryGetProperty("AssemblyName", out string assemblyName);
            var helper = new CompletionEngine.MetadataHelper();
            helper.SetMetadata(metadata.CompletionMetadata, snapshot.GetText(), assemblyName);

            var map = XamlPicking.Create(IntelliSense.XamlDocumentCache.Get(snapshot), helper);
            if (map.Count == 0)
            {
                return;
            }

            var pickXaml = XamlPreviewTransform.RemoveEventHandlers(XamlDocument.Parse(map.Xaml), helper);
            var frame = await Process.CapturePickFrameAsync(pickXaml, TimeSpan.FromSeconds(3));
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

            var element = frame?.Data is null
                ? null
                : map.HitTest(
                    frame.Data,
                    frame.Width,
                    frame.Height,
                    frame.Stride,
                    (int)(click.X * frame.Width),
                    (int)(click.Y * frame.Height));

            if (element is null)
            {
                await Navigation.NavigationHelper.SetStatusAsync("Couldn't tell which control was clicked.");
                return;
            }

            // Select the element's tag name (translated in case the text changed meanwhile).
            var view = _editor.TextView;
            var span = new SnapshotSpan(snapshot, element.NameStart, element.Name.Length)
                .TranslateTo(view.TextSnapshot, SpanTrackingMode.EdgeExclusive);

            if (View == AvaloniaDesignerView.Design)
            {
                View = AvaloniaDesignerView.Split;
            }

            view.Selection.Select(span, isReversed: false);
            view.Caret.MoveTo(span.Start);
            view.ViewScroller.EnsureSpanVisible(span, EnsureSpanVisibleOptions.AlwaysCenter);
            Keyboard.Focus(view.VisualElement);
        }

        private void NavigateToXaml(int line, int column)
        {
            if (_editor?.TextView is not { } view || line < 1)
            {
                return;
            }

            var snapshot = view.TextSnapshot;
            var lineNumber = Math.Min(line, snapshot.LineCount) - 1;
            var textLine = snapshot.GetLineFromLineNumber(lineNumber);
            var position = textLine.Start.Position + Math.Max(0, Math.Min(column - 1, textLine.Length));
            var point = new SnapshotPoint(snapshot, position);

            if (View == AvaloniaDesignerView.Design)
            {
                View = AvaloniaDesignerView.Split;
            }

            view.Caret.MoveTo(point);
            view.ViewScroller.EnsureSpanVisible(new SnapshotSpan(point, 0), EnsureSpanVisibleOptions.AlwaysCenter);
            System.Windows.Input.Keyboard.Focus(view.VisualElement);
        }

        private static string LastLines(string text, int count)
        {
            if (string.IsNullOrEmpty(text))
            {
                return text;
            }

            var lines = text.Split(new[] { Environment.NewLine }, StringSplitOptions.None);
            return string.Join(Environment.NewLine, lines.Skip(Math.Max(0, lines.Length - count)));
        }

        private void ShowError(string heading, string message, bool canRestart = false)
        {
            errorIndicator.Visibility = Visibility.Visible;
            errorHeading.Text = heading;
            errorMessage.Text = message;
            previewer.ShowBlockingError(heading, message, showBuild: _buildRequired, showRestart: canRestart);
        }

        private void ShowMarkupError(Avalonia.Remote.Protocol.Designer.ExceptionDetails error)
        {
            errorIndicator.Visibility = Visibility.Visible;
            errorHeading.Text = "Invalid Markup";
            errorMessage.Text = error?.Message ?? "Check the Error List for more information.";
            previewer.ShowMarkupError(error);
        }

        private void ShowPreview()
        {
            errorIndicator.Visibility = Visibility.Collapsed;
            previewer.HideErrors();
        }

        private void TextChanged(object sender, TextContentChangedEventArgs e)
        {
            // Queue the immutable snapshot, not its text: GetText() copies the whole
            // document, so only do it once the user pauses typing.
            _throttle.Queue(e.After);
        }

        private void UpdateLayoutForView()
        {
            void HorizontalGrid()
            {
                if (mainGrid.RowDefinitions.Count == 0)
                {
                    mainGrid.RowDefinitions.Add(previewRow);
                    mainGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    mainGrid.RowDefinitions.Add(codeRow);
                    mainGrid.ColumnDefinitions.Clear();
                    splitter.Height = 5;
                    splitter.Width = double.NaN;
                }
            }

            void VerticalGrid()
            {
                if (mainGrid.ColumnDefinitions.Count == 0)
                {
                    mainGrid.ColumnDefinitions.Add(_previewCol);
                    mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    mainGrid.ColumnDefinitions.Add(_codeCol);
                    mainGrid.RowDefinitions.Clear();
                    splitter.Width = 5;
                    splitter.Height = double.NaN;
                }
            }

            if (View == AvaloniaDesignerView.Split)
            {
                previewRow.Height = OneStar;
                codeRow.Height = OneStar;

                if (SplitOrientation == Orientation.Horizontal)
                {
                    HorizontalGrid();
                    var content = SwapPanesButton.Content as UIElement;
                    content.RenderTransform = new RotateTransform(90);
                }
                else
                {
                    VerticalGrid();
                    var content = SwapPanesButton.Content as UIElement;
                    content.RenderTransform = null;
                }

                splitter.Visibility = Visibility.Visible;
                SwapPanesButton.Visibility = Visibility.Visible;
            }
            else
            {
                HorizontalGrid();
                previewRow.Height = View == AvaloniaDesignerView.Design ? OneStar : ZeroStar;
                codeRow.Height = View == AvaloniaDesignerView.Source ? OneStar : ZeroStar;
                splitter.Visibility = Visibility.Collapsed;
                SwapPanesButton.Visibility = Visibility.Collapsed;
            }
        }

        private void SwapPreviewAndXamlPanes(object sender, RoutedEventArgs args) => PreviewAndXamlPanesSwapped = !PreviewAndXamlPanesSwapped;

        private void UpdateXaml(ITextSnapshot snapshot)
        {
            UpdateWindowChrome(snapshot);
            var xaml = snapshot.GetText();
            if (Process.IsReady)
            {
                Process.UpdateXamlAsync(PrepareXamlForPreview(xaml)).FireAndForget();
            }
        }

        /// <summary>
        /// Shows window chrome around the preview when the root element is a Window (Window itself,
        /// or a type named like one, e.g. MyAppWindow), titled with its Title attribute.
        /// </summary>
        private void UpdateWindowChrome(ITextSnapshot snapshot)
        {
            var root = IntelliSense.XamlDocumentCache.Get(snapshot).Root;
            var name = root?.LocalName ?? "";
            var isWindow = name.EndsWith("Window", StringComparison.Ordinal) && !root.IsPropertyElement;
            if (!isWindow)
            {
                previewer.SetWindowChrome(null);
                return;
            }

            // A literal attribute value, or null when it's missing or bound ({Binding ...}).
            string Literal(string attribute)
            {
                var value = root.GetAttribute(attribute)?.Value?.Trim();
                return string.IsNullOrEmpty(value) || value.StartsWith("{", StringComparison.Ordinal) ? null : value;
            }

            bool IsFalse(string attribute) => string.Equals(Literal(attribute), "False", StringComparison.OrdinalIgnoreCase);

            // SystemDecorations (WindowDecorations in newer Avalonia): None, BorderOnly or Full.
            var decorations = Literal("SystemDecorations") ?? Literal("WindowDecorations");

            previewer.SetWindowChrome(new AvaloniaPreviewer.WindowChrome
            {
                // A bound or empty title: show the class name instead, as a placeholder.
                Title = Literal("Title") ?? root.GetXamlDirective("Class")?.Value?.Split('.').LastOrDefault() ?? "",
                ShowBorder = !string.Equals(decorations, "None", StringComparison.OrdinalIgnoreCase),
                ShowTitleBar = !string.Equals(decorations, "BorderOnly", StringComparison.OrdinalIgnoreCase),
                CanMinimize = !IsFalse("CanMinimize"),
                // A window that can't be resized has no maximize button either.
                CanMaximize = !IsFalse("CanMaximize") && !IsFalse("CanResize"),
            });
        }

        private void UpdateScaling(double scaling)
        {
            _scaling = scaling;

            if (Process.IsReady)
            {
                Process.SetScalingAsync(VisualTreeHelper.GetDpi(this).DpiScaleX * _scaling).FireAndForget();
            }
        }

        private async Task SelectedTargetChangedAsync(object sender, DependencyPropertyChangedEventArgs e)
        {
            var oldValue = (DesignerRunTarget)e.OldValue;
            var newValue = (DesignerRunTarget)e.NewValue;

            Log.Logger.Debug(
                "AvaloniaDesigner.SelectedTarget changed from {OldTarget} to {NewTarget}",
                oldValue?.ExecutableAssembly,
                newValue?.ExecutableAssembly);

            if (oldValue?.ExecutableAssembly != newValue?.ExecutableAssembly)
            {
                if (_isStarted)
                {
                    try
                    {
                        Log.Logger.Debug("Waiting for StartProcessAsync to finish");
                        await _startingProcess.WaitAsync();
                        Process.Stop();
                        StartProcessAsync().FireAndForget();
                    }
                    finally
                    {
                        _startingProcess.Release();
                    }
                }
            }
        }

        private static void HandleSelectedTargetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is AvaloniaDesigner designer && !designer._loadingTargets)
            {
                designer.SelectedTargetChangedAsync(d, e).FireAndForget();
            }
        }

        private static void HandleSplitOrientationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is AvaloniaDesigner designer)
            {
                designer.UpdateLayoutForView();
            }
        }

        private static void HandleViewChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is AvaloniaDesigner designer)
            {
                designer.UpdateLayoutForView();
            }
        }

        private static void HandleZoomLevelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is AvaloniaDesigner designer && designer.TryProcessZoomLevelValue(out double scaling))
            {
                designer.UpdateScaling(scaling);
            }
        }

        private static async Task<string> ReadAllTextAsync(string fileName)
        {
            using (var reader = File.OpenText(fileName))
            {
                return await reader.ReadToEndAsync();
            }
        }

        private IVsBuildPropertyStorage GetMSBuildPropertyStorage(Project project)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            IVsSolution solution = (IVsSolution)ServiceProvider.GlobalProvider.GetService(typeof(SVsSolution));

            int hr = solution.GetProjectOfUniqueName(project.FullName, out var hierarchy);
            System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(hr);

            return hierarchy as IVsBuildPropertyStorage;
        }

        /// <summary>
        /// Reads <c>AvaloniaUseCompiledBindingsByDefault</c> for the project so the XAML editor can
        /// warn about bindings that need <c>x:DataType</c>. Avalonia 12's build props set it to
        /// true; Avalonia 11 leaves it unset (false).
        /// </summary>
        private void ReadCompiledBindingsSetting()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var metadata = _editor.TextView.TextBuffer.Properties.GetOrCreateSingletonProperty(() => new XamlBufferMetadata());

            try
            {
                if (GetMSBuildPropertyStorage(_project) is { } storage &&
                    ErrorHandler.Succeeded(storage.GetPropertyValue(
                        "AvaloniaUseCompiledBindingsByDefault", null, (uint)_PersistStorageType.PST_PROJECT_FILE, out var value)))
                {
                    metadata.CompiledBindingsByDefault = string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
                    return;
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Couldn't read AvaloniaUseCompiledBindingsByDefault");
            }

            metadata.CompiledBindingsByDefault = false;
        }

        private string GetMSBuildProperty(string key, IVsBuildPropertyStorage storage)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            int hr = storage.GetPropertyValue(key, null, (uint)_PersistStorageType.PST_USER_FILE, out var value);
            int E_XML_ATTRIBUTE_NOT_FOUND = unchecked((int)0x8004C738);

            // ignore this HR, it means that there's no value for this key
            if (hr != E_XML_ATTRIBUTE_NOT_FOUND)
            {
                System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(hr);
            }

            return value;
        }

        private void Preview_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (TryProcessZoomLevelValue(out double scaling))
            {
                _previewResizethrottle.Queue(scaling);
            }
        }
    }
}
