using System.Windows;

namespace MonitorSwitch.Views;

public enum CloseChoiceAction { Cancel, Tray, Exit }

public partial class CloseChoiceWindow : Window
{
    public CloseChoiceWindow() => InitializeComponent();
    public CloseChoiceAction Action { get; private set; } = CloseChoiceAction.Cancel;
    public bool Answered => Action != CloseChoiceAction.Cancel;
    public bool ChoseTray => Action == CloseChoiceAction.Tray;
    public bool Remember => RememberCheck.IsChecked == true;
    private void Tray_Click(object sender, RoutedEventArgs e) { Action = CloseChoiceAction.Tray; DialogResult = true; }
    private void Exit_Click(object sender, RoutedEventArgs e) { Action = CloseChoiceAction.Exit; DialogResult = false; }
}
