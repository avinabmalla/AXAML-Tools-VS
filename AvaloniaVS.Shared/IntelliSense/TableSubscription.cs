using System;

namespace AvaloniaVS.IntelliSense
{
    /// <summary>Runs an action once, when the Error List drops its subscription to a source.</summary>
    internal sealed class TableSubscription : IDisposable
    {
        private Action _onDispose;

        public TableSubscription(Action onDispose) => _onDispose = onDispose;

        public void Dispose()
        {
            _onDispose?.Invoke();
            _onDispose = null;
        }
    }
}
