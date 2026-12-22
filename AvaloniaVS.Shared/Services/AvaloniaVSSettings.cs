using System;
using System.ComponentModel;
using System.ComponentModel.Composition;
using System.Runtime.CompilerServices;
using System.Windows.Controls;
using Avalonia.Ide.CompletionEngine.Navigation;
using AvaloniaVS.Views;
using Microsoft.VisualStudio.Settings;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Settings;
using Serilog;
using Serilog.Events;

namespace AvaloniaVS.Services
{
    [Export(typeof(IAvaloniaVSSettings))]
    public class AvaloniaVSSettings : IAvaloniaVSSettings, INotifyPropertyChanged
    {
        private const string SettingsKey = "AxamlToolsSettings";
        private readonly WritableSettingsStore _settings;
        private Orientation _designerSplitOrientation;
        private bool _designerSplitSwapped = false;
        private AvaloniaDesignerView _designerView = AvaloniaDesignerView.Split;
        private LogEventLevel _minimumLogVerbosity = LogEventLevel.Information;
        private string _zoomLevel;
        private string _eventHandlerNamingPattern = Avalonia.Ide.CompletionEngine.Navigation.EventHandlerNaming.DefaultPattern;
        private bool _navigateToGeneratedEventHandler;
        private XamlAttributeLayout _attributeLayout = XamlAttributeLayout.WrapLongTags;
        private int _maxLineLength = 120;
        private bool _sortAttributes;
        private bool _formatOnSave;

        [ImportingConstructor]
        public AvaloniaVSSettings(SVsServiceProvider vsServiceProvider)
        {
            var shellSettingsManager = new ShellSettingsManager(vsServiceProvider);
            _settings = shellSettingsManager.GetWritableSettingsStore(SettingsScope.UserSettings);
            Load();
        }

        public Orientation DesignerSplitOrientation
        {
            get => _designerSplitOrientation;
            set
            {
                if (_designerSplitOrientation != value)
                {
                    _designerSplitOrientation = value;
                    RaisePropertyChanged();
                }
            }
        }

        public AvaloniaDesignerView DesignerView
        {
            get => _designerView;
            set
            {
                if (_designerView != value)
                {
                    _designerView = value;
                    RaisePropertyChanged();
                }
            }
        }

        public bool DesignerSplitSwapped
        {
            get => _designerSplitSwapped;
            set
            {
                if (_designerSplitSwapped != value)
                {
                    _designerSplitSwapped = value;
                    RaisePropertyChanged();
                }
            }
        }

        public LogEventLevel MinimumLogVerbosity
        {
            get => _minimumLogVerbosity;
            set
            {
                if (_minimumLogVerbosity != value)
                {
                    _minimumLogVerbosity = value;
                    RaisePropertyChanged();
                }
            }
        }

        public string ZoomLevel
        {
            get => _zoomLevel;
            set
            {
                if (_zoomLevel != value)
                {
                    _zoomLevel = value;
                    RaisePropertyChanged();
                }
            }
        }


        public string EventHandlerNamingPattern
        {
            get => _eventHandlerNamingPattern;
            set
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    value = Avalonia.Ide.CompletionEngine.Navigation.EventHandlerNaming.DefaultPattern;
                }

                if (_eventHandlerNamingPattern != value)
                {
                    _eventHandlerNamingPattern = value;
                    RaisePropertyChanged();
                }
            }
        }

        public bool NavigateToGeneratedEventHandler
        {
            get => _navigateToGeneratedEventHandler;
            set
            {
                if (_navigateToGeneratedEventHandler != value)
                {
                    _navigateToGeneratedEventHandler = value;
                    RaisePropertyChanged();
                }
            }
        }

        public XamlAttributeLayout AttributeLayout
        {
            get => _attributeLayout;
            set
            {
                if (_attributeLayout != value)
                {
                    _attributeLayout = value;
                    RaisePropertyChanged();
                }
            }
        }

        public int MaxLineLength
        {
            get => _maxLineLength;
            set
            {
                value = Math.Max(40, value);
                if (_maxLineLength != value)
                {
                    _maxLineLength = value;
                    RaisePropertyChanged();
                }
            }
        }

        public bool SortAttributes
        {
            get => _sortAttributes;
            set
            {
                if (_sortAttributes != value)
                {
                    _sortAttributes = value;
                    RaisePropertyChanged();
                }
            }
        }

        public bool FormatOnSave
        {
            get => _formatOnSave;
            set
            {
                if (_formatOnSave != value)
                {
                    _formatOnSave = value;
                    RaisePropertyChanged();
                }
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public void Load()
        {
            try
            {
                DesignerSplitOrientation = (Orientation)_settings.GetInt32(
                    SettingsKey,
                    nameof(DesignerSplitOrientation),
                    (int)Orientation.Vertical);
                DesignerSplitSwapped = _settings.GetBoolean(
                    SettingsKey,
                    nameof(DesignerSplitSwapped),
                    false);
                DesignerView = (AvaloniaDesignerView)_settings.GetInt32(
                    SettingsKey,
                    nameof(DesignerView),
                    (int)AvaloniaDesignerView.Split);
                MinimumLogVerbosity = (LogEventLevel)_settings.GetInt32(
                    SettingsKey,
                    nameof(MinimumLogVerbosity),
                    (int)LogEventLevel.Information);
                ZoomLevel = _settings.GetString(
                    SettingsKey,
                    nameof(ZoomLevel),
                  "100%");
                EventHandlerNamingPattern = _settings.GetString(
                    SettingsKey,
                    nameof(EventHandlerNamingPattern),
                    Avalonia.Ide.CompletionEngine.Navigation.EventHandlerNaming.DefaultPattern);
                NavigateToGeneratedEventHandler = _settings.GetBoolean(
                    SettingsKey,
                    nameof(NavigateToGeneratedEventHandler),
                    false);
                AttributeLayout = (XamlAttributeLayout)_settings.GetInt32(SettingsKey, nameof(AttributeLayout), (int)XamlAttributeLayout.WrapLongTags);
                MaxLineLength = _settings.GetInt32(SettingsKey, nameof(MaxLineLength), 120);
                SortAttributes = _settings.GetBoolean(SettingsKey, nameof(SortAttributes), false);
                FormatOnSave = _settings.GetBoolean(SettingsKey, nameof(FormatOnSave), false);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to load settings");
            }
        }

        public void Save()
        {
            try
            {
                if (!_settings.CollectionExists(SettingsKey))
                {
                    _settings.CreateCollection(SettingsKey);
                }

                _settings.SetInt32(SettingsKey, nameof(DesignerSplitOrientation), (int)DesignerSplitOrientation);
                _settings.SetBoolean(SettingsKey, nameof(DesignerSplitSwapped), DesignerSplitSwapped);
                _settings.SetInt32(SettingsKey, nameof(DesignerView), (int)DesignerView);
                _settings.SetInt32(SettingsKey, nameof(MinimumLogVerbosity), (int)MinimumLogVerbosity);
                _settings.SetString(SettingsKey, nameof(ZoomLevel), ZoomLevel);
                _settings.SetString(SettingsKey, nameof(EventHandlerNamingPattern), EventHandlerNamingPattern);
                _settings.SetBoolean(SettingsKey, nameof(NavigateToGeneratedEventHandler), NavigateToGeneratedEventHandler);
                _settings.SetInt32(SettingsKey, nameof(AttributeLayout), (int)AttributeLayout);
                _settings.SetInt32(SettingsKey, nameof(MaxLineLength), MaxLineLength);
                _settings.SetBoolean(SettingsKey, nameof(SortAttributes), SortAttributes);
                _settings.SetBoolean(SettingsKey, nameof(FormatOnSave), FormatOnSave);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to save settings");
            }
        }

        private void RaisePropertyChanged([CallerMemberName] string propName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }
}
