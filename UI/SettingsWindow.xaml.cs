using System.Windows;

namespace MonitorSwitch.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        MaxWidth = Math.Max(480, SystemParameters.WorkArea.Width - 24);
        MaxHeight = Math.Max(420, SystemParameters.WorkArea.Height - 24);
    }
}
