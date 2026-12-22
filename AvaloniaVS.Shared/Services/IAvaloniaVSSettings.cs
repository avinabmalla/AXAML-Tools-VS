using System.ComponentModel;
using System.Windows.Controls;
using Avalonia.Ide.CompletionEngine.Navigation;
using AvaloniaVS.Views;
using Serilog.Events;

namespace AvaloniaVS.Services
{
    public interface IAvaloniaVSSettings : INotifyPropertyChanged
    {
        Orientation DesignerSplitOrientation { get; set; }
        bool DesignerSplitSwapped { get; set; }
        AvaloniaDesignerView DesignerView { get; set; }
        LogEventLevel MinimumLogVerbosity { get; set; }
        string ZoomLevel { get; set; }

        /// <summary>Pattern for generated event handler names, e.g. <c>{Name}_{Event}</c>.</summary>
        string EventHandlerNamingPattern { get; set; }

        /// <summary>Open a newly generated event handler in the C# editor.</summary>
        bool NavigateToGeneratedEventHandler { get; set; }

        /// <summary>How formatting lays out the attributes of a start tag.</summary>
        XamlAttributeLayout AttributeLayout { get; set; }

        /// <summary>The length above which formatting wraps a tag's attributes.</summary>
        int MaxLineLength { get; set; }

        /// <summary>Whether formatting moves names, namespaces and attached properties first.</summary>
        bool SortAttributes { get; set; }

        /// <summary>Format Avalonia XAML files when they're saved.</summary>
        bool FormatOnSave { get; set; }

        void Save();
        void Load();
    }
}
