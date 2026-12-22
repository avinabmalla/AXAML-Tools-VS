using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Language.Intellisense;

namespace AvaloniaVS.Shared.SuggestedActions.Actions
{
    /// <summary>A light bulb action without a preview.</summary>
    internal sealed class DelegateSuggestedAction : ISuggestedAction
    {
        private readonly Action _invoke;

        public DelegateSuggestedAction(string displayText, Action invoke)
        {
            DisplayText = displayText;
            _invoke = invoke;
        }

        public string DisplayText { get; }

        public bool HasActionSets => false;

        public bool HasPreview => false;

        public ImageMoniker IconMoniker => default;

        public string IconAutomationText => null;

        public string InputGestureText => null;

        public void Invoke(CancellationToken cancellationToken) => _invoke();

        public Task<IEnumerable<SuggestedActionSet>> GetActionSetsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Enumerable.Empty<SuggestedActionSet>());

        public Task<object> GetPreviewAsync(CancellationToken cancellationToken) => Task.FromResult<object>(null);

        public bool TryGetTelemetryId(out Guid telemetryId)
        {
            telemetryId = Guid.Empty;
            return false;
        }

        public void Dispose()
        {
        }
    }
}
