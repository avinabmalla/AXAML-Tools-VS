using System;
using Avalonia.Ide.CompletionEngine.Navigation;
using AvaloniaVS.Models;
using AvaloniaVS.Navigation;
using AvaloniaVS.Services;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.OLE.Interop;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using Serilog;

namespace AvaloniaVS.IntelliSense
{
    /// <summary>Formats XAML buffers with the user's settings.</summary>
    internal static class XamlFormatting
    {
        /// <summary>
        /// Formats the buffer, or the lines in <paramref name="range"/>, as one undo step. Returns
        /// false if the XAML isn't well-formed.
        /// </summary>
        public static bool Format(ITextBuffer buffer, Span? range = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var components = (IComponentModel)Package.GetGlobalService(typeof(SComponentModel));
            var settings = components.GetService<IAvaloniaVSSettings>();

            // The buffer's options include .editorconfig.
            var editor = components.GetService<IEditorOptionsFactoryService>().GetOptions(buffer);
            var options = new XamlFormatOptions
            {
                TabSize = editor.GetOptionValue(DefaultOptions.TabSizeOptionId),
                IndentSize = editor.GetOptionValue(DefaultOptions.IndentSizeOptionId),
                UseTabs = !editor.GetOptionValue(DefaultOptions.ConvertTabsToSpacesOptionId),
                AttributeLayout = settings.AttributeLayout,
                MaxLineLength = settings.MaxLineLength,
                SortAttributes = settings.SortAttributes,
            };

            var edits = XamlFormatter.GetEdits(
                XamlDocumentCache.Get(buffer.CurrentSnapshot), options, range?.Start ?? 0, range?.End ?? int.MaxValue);
            if (edits is null)
            {
                return false;
            }

            if (edits.Count > 0)
            {
                using var edit = buffer.CreateEdit();
                foreach (var e in edits)
                {
                    edit.Replace(e.Start, e.Length, e.NewText);
                }

                edit.Apply();
            }

            return true;
        }
    }

    /// <summary>Format Document, Format Selection and Rename in Avalonia XAML.</summary>
    internal sealed class XamlEditingCommandHandler : IOleCommandTarget
    {
        private readonly ITextView _view;
        private readonly IOleCommandTarget _next;

        public XamlEditingCommandHandler(ITextView view, IVsTextView textViewAdapter)
        {
            _view = view;
            textViewAdapter.AddCommandFilter(this, out _next);
        }

        public int QueryStatus(ref Guid pguidCmdGroup, uint cCmds, OLECMD[] prgCmds, IntPtr pCmdText)
        {
            var result = _next.QueryStatus(ref pguidCmdGroup, cCmds, prgCmds, pCmdText);
            for (var i = 0; i < cCmds; i++)
            {
                if (IsOurs(pguidCmdGroup, prgCmds[i].cmdID))
                {
                    prgCmds[i].cmdf = (uint)(OLECMDF.OLECMDF_SUPPORTED | OLECMDF.OLECMDF_ENABLED);
                    result = VSConstants.S_OK;
                }
            }

            return result;
        }

        public int Exec(ref Guid pguidCmdGroup, uint nCmdID, uint nCmdexecopt, IntPtr pvaIn, IntPtr pvaOut)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            if (!IsOurs(pguidCmdGroup, nCmdID))
            {
                return _next.Exec(ref pguidCmdGroup, nCmdID, nCmdexecopt, pvaIn, pvaOut);
            }

            try
            {
                if (nCmdID == (uint)VSConstants.VSStd2KCmdID.RENAME)
                {
                    var target = XamlNavigationService.Classify(_view, _view.Caret.Position.BufferPosition);
                    if (XamlRenameService.CanRename(target))
                    {
                        BackgroundWork.Start(() => XamlRenameService.RenameFromXamlAsync(_view, target), "AvaloniaVS/XamlRename");
                    }
                    else
                    {
                        SetStatus("Put the caret on a binding member, event handler or x:Name to rename it.");
                    }
                }
                else
                {
                    var selection = nCmdID == (uint)VSConstants.VSStd2KCmdID.FORMATSELECTION
                        ? new Span(_view.Selection.Start.Position, _view.Selection.End.Position - _view.Selection.Start.Position)
                        : (Span?)null;
                    if (!XamlFormatting.Format(_view.TextBuffer, selection))
                    {
                        SetStatus("Can't format: fix the XML errors in this file first.");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "XAML editing command failed");
                SetStatus($"The command failed: {ex.Message}");
            }

            return VSConstants.S_OK;
        }

        private static bool IsOurs(Guid group, uint id) =>
            group == VSConstants.VSStd2K &&
            id is (uint)VSConstants.VSStd2KCmdID.FORMATDOCUMENT or (uint)VSConstants.VSStd2KCmdID.FORMATSELECTION or (uint)VSConstants.VSStd2KCmdID.RENAME;

        private static void SetStatus(string message) =>
            BackgroundWork.Start(() => NavigationHelper.SetStatusAsync(message), "AvaloniaVS/Status");
    }

    /// <summary>Formats Avalonia XAML just before it's saved, when that's turned on.</summary>
    internal sealed class XamlFormatOnSave : IVsRunningDocTableEvents3
    {
        private static XamlFormatOnSave s_instance;
        private readonly RunningDocumentTable _documents;

        private XamlFormatOnSave()
        {
            _documents = new RunningDocumentTable(ServiceProvider.GlobalProvider);
            _documents.Advise(this);
        }

        /// <summary>Starts listening for saves, once per VS session.</summary>
        public static void EnsureStarted()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            s_instance ??= new XamlFormatOnSave();
        }

        public int OnBeforeSave(uint docCookie)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            try
            {
                var settings = ((IComponentModel)Package.GetGlobalService(typeof(SComponentModel))).GetService<IAvaloniaVSSettings>();
                if (settings.FormatOnSave)
                {
                    var info = _documents.GetDocumentInfo(docCookie);
                    if (OpenXamlDocuments.IsXaml(info.Moniker) &&
                        OpenXamlDocuments.GetBuffer(info.DocData) is { } buffer &&
                        buffer.Properties.ContainsProperty(typeof(XamlBufferMetadata)))
                    {
                        XamlFormatting.Format(buffer);
                    }
                }
            }
            catch (Exception ex)
            {
                // Never get in the way of saving.
                Log.Logger.Error(ex, "Format on save failed");
            }

            return VSConstants.S_OK;
        }

        public int OnAfterFirstDocumentLock(uint docCookie, uint dwRDTLockType, uint dwReadLocksRemaining, uint dwEditLocksRemaining) => VSConstants.S_OK;

        public int OnBeforeLastDocumentUnlock(uint docCookie, uint dwRDTLockType, uint dwReadLocksRemaining, uint dwEditLocksRemaining) => VSConstants.S_OK;

        public int OnAfterSave(uint docCookie) => VSConstants.S_OK;

        public int OnAfterAttributeChange(uint docCookie, uint grfAttribs) => VSConstants.S_OK;

        public int OnBeforeDocumentWindowShow(uint docCookie, int fFirstShow, IVsWindowFrame pFrame) => VSConstants.S_OK;

        public int OnAfterDocumentWindowHide(uint docCookie, IVsWindowFrame pFrame) => VSConstants.S_OK;

        public int OnAfterAttributeChangeEx(uint docCookie, uint grfAttribs, IVsHierarchy pHierOld, uint itemidOld, string pszMkDocumentOld, IVsHierarchy pHierNew, uint itemidNew, string pszMkDocumentNew) => VSConstants.S_OK;
    }
}
