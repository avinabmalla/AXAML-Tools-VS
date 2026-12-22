using System;
using System.Windows;
using System.Windows.Controls;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace AvaloniaVS.Navigation
{
    /// <summary>Asks for a new name.</summary>
    internal sealed class RenameDialog : DialogWindow
    {
        private readonly TextBox _name;
        private readonly TextBlock _error;
        private readonly Button _ok;
        private readonly string _oldName;
        private readonly Func<string, string> _validate;

        private RenameDialog(string oldName, string description, Func<string, string> validate)
        {
            _oldName = oldName;
            _validate = validate;
            Title = $"Rename '{oldName}'";
            Width = 440;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ThemedDialogStyleLoader.SetUseDefaultThemedDialogStyles(this, true);

            _name = new TextBox { Text = oldName, Margin = new Thickness(0, 4, 0, 4) };
            _error = new TextBlock { TextWrapping = TextWrapping.Wrap, MinHeight = 32 };
            _ok = new Button { Content = "Rename", IsDefault = true, MinWidth = 80, Margin = new Thickness(0, 0, 8, 0), IsEnabled = false };
            _ok.Click += (_, _) => DialogResult = true;
            _name.TextChanged += (_, _) => Validate();

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            buttons.Children.Add(_ok);
            buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, MinWidth = 80 });

            var panel = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(new Label { Content = "New _name:", Target = _name, Padding = new Thickness(0) });
            panel.Children.Add(_name);
            panel.Children.Add(_error);
            panel.Children.Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(buttons);
            Content = panel;

            Loaded += (_, _) =>
            {
                _name.Focus();
                _name.SelectAll();
            };
        }

        /// <summary>Shows the dialog. Returns null if it's cancelled.</summary>
        /// <param name="validate">Returns what's wrong with a name, or null if it can be used.</param>
        public static string Show(string oldName, string description, Func<string, string> validate)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var dialog = new RenameDialog(oldName, description, validate);
            return dialog.ShowModal() == true ? dialog._name.Text.Trim() : null;
        }

        private void Validate()
        {
            var name = _name.Text.Trim();
            var error = name == _oldName ? "" : _validate(name);
            _error.Text = error ?? "";
            _ok.IsEnabled = error is null;
        }
    }
}
