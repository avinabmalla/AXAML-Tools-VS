using System;
using System.ComponentModel.Composition;
using AvaloniaVS.Models;
using AvaloniaVS.Shared.IntelliSense;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Utilities;

namespace AvaloniaVS.IntelliSense
{
    /// <summary>
    /// Registers a <see cref="XamlCompletionCommandHandler"/> with newly-created text views.
    /// </summary>
    [Export(typeof(IVsTextViewCreationListener))]
    [Name("Avalonia XAML completion handler")]
    [ContentType("xml")]
    [TextViewRole(PredefinedTextViewRoles.Editable)]
    internal class XamlCompletionHandlerProvider : IVsTextViewCreationListener
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly IVsEditorAdaptersFactoryService _adapterService;
        private readonly ICompletionBroker _completionBroker;
        private readonly ITextUndoHistoryRegistry _textUndoHistoryRegistry;
        private readonly CompletionEngineSource _completionEngineSource;

        [Import]
        internal IPeekBroker PeekBroker { get; set; }

        [ImportingConstructor]
        public XamlCompletionHandlerProvider(
            [Import(typeof(SVsServiceProvider))] IServiceProvider serviceProvider,
            IVsEditorAdaptersFactoryService adapterService,
            ICompletionBroker completionBroker,
            ITextUndoHistoryRegistry textUndoHistoryRegistry,
            CompletionEngineSource completionEngineSource)
        {
            _serviceProvider = serviceProvider;
            _adapterService = adapterService;
            _completionBroker = completionBroker;
            _textUndoHistoryRegistry = textUndoHistoryRegistry;
            _completionEngineSource = completionEngineSource;
        }

        public void VsTextViewCreated(IVsTextView textViewAdapter)
        {
            var textView = _adapterService.GetWpfTextView(textViewAdapter);

            // If the buffer contains Avalonia XAML, register a completion handler on it.
            if (textView.TextBuffer.Properties.ContainsProperty(typeof(XamlBufferMetadata)))
            {
                textView.Properties.GetOrCreateSingletonProperty(
                    () => new XamlCompletionCommandHandler(
                        _serviceProvider,
                        _completionBroker,
                        textView,
                        textViewAdapter,
                        _completionEngineSource.CompletionEngine));

                // Registered after the completion handler, so it runs first: it passes Enter on
                // (letting completion commit or the editor insert the newline), then fixes indentation.
                textView.Properties.GetOrCreateSingletonProperty(
                    () => new XamlIndentCommandHandler(textView, textViewAdapter, _textUndoHistoryRegistry, _completionBroker));

                // Navigation is optional: if it fails to set up, log it rather than failing the
                // whole editor (which VS reports as "Catastrophic failure").
                try
                {
                    textView.Properties.GetOrCreateSingletonProperty(
                        () => new Navigation.XamlNavigationCommandHandler(textView, textViewAdapter, PeekBroker));
                }
                catch (System.Exception ex)
                {
                    Serilog.Log.Logger.Error(ex, "Couldn't set up XAML Go To Definition for this view");
                }

                textView.Properties.GetOrCreateSingletonProperty(() => new XamlEditingCommandHandler(textView, textViewAdapter));
                XamlFormatOnSave.EnsureStarted();

                textView.Properties.GetOrCreateSingletonProperty(
                    () => new XamlPasteCommandHandler(
                        _serviceProvider,
                        textView,
                        textViewAdapter,
                        _textUndoHistoryRegistry,
                        _completionEngineSource.CompletionEngine));
            }
        }
    }
}
