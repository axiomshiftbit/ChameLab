using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace ChameLab.Views;

public partial class ChameleonView : UserControl
{
    public ChameleonView()
    {
        InitializeComponent();
    }

    // Confirm buttons run their command via binding; this just closes whichever flyout is open.
    // Click is raised before the command runs: hiding the flyout right away detached the button
    // from its data context, so the confirmed action was silently dropped. Close it afterwards.
    private void OnCloseFlyout(object? sender, RoutedEventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        ResetButton.Flyout?.Hide();
        WipeButton.Flyout?.Hide();
        ClearBondsButton.Flyout?.Hide();
    });
}
