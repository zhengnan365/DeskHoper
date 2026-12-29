using System.Windows;

namespace MonitorSwitch.Views;

public partial class ProfileEditWindow : Window
{
    public ProfileEditWindow()
    {
        InitializeComponent();
        MaxWidth = Math.Max(420, SystemParameters.WorkArea.Width - 24);
        MaxHeight = Math.Max(400, SystemParameters.WorkArea.Height - 24);
    }
    private void Save_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
