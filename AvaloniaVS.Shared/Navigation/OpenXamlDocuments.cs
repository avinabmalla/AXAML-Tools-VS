using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.TextManager.Interop;

namespace AvaloniaVS.Navigation
{
    /// <summary>XAML text as it is now: unsaved text for open files, otherwise what's on disk.</summary>
    internal static class OpenXamlDocuments
    {
        /// <summary>The buffers of the XAML files open in any editor, by path.</summary>
        public static Dictionary<string, ITextBuffer> GetBuffers()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var result = new Dictionary<string, ITextBuffer>(StringComparer.OrdinalIgnoreCase);
            foreach (var info in new RunningDocumentTable(ServiceProvider.GlobalProvider))
            {
                // A tab that hasn't loaded since VS started has no unsaved text: don't load it.
                if (IsXaml(info.Moniker) && ((_VSRDTFLAGS4)info.Flags & _VSRDTFLAGS4.RDT_PendingInitialization) == 0 && GetBuffer(info.DocData) is { } buffer)
                {
                    result[info.Moniker] = buffer;
                }
            }

            return result;
        }

        /// <summary>The current text of the open XAML files, by path.</summary>
        public static async Task<Dictionary<string, string>> GetTextsAsync(CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            return GetBuffers().ToDictionary(b => b.Key, b => b.Value.CurrentSnapshot.GetText(), StringComparer.OrdinalIgnoreCase);
        }

        public static ITextBuffer GetBuffer(object docData)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var textBuffer = docData as IVsTextBuffer;
            if (textBuffer is null && docData is IVsTextBufferProvider provider && provider.GetTextBuffer(out var lines) == 0)
            {
                textBuffer = lines;
            }

            return textBuffer is null
                ? null
                : (Package.GetGlobalService(typeof(SComponentModel)) as IComponentModel)?.GetService<IVsEditorAdaptersFactoryService>().GetDocumentBuffer(textBuffer);
        }

        public static bool IsXaml(string path) =>
            path != null && (path.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Reads a file and the encoding to write it back with. Returns false if writing it back
        /// unchanged wouldn't reproduce the file, so editing it could damage it.
        /// </summary>
        public static bool TryRead(string path, out string text, out Encoding encoding)
        {
            var bytes = File.ReadAllBytes(path);
            using (var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true))
            {
                text = reader.ReadToEnd();
                encoding = reader.CurrentEncoding;
            }

            return encoding.GetPreamble().Concat(encoding.GetBytes(text)).SequenceEqual(bytes);
        }
    }
}
