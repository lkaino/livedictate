using System.Windows;
using System.Windows.Controls.Primitives;

namespace TeamsCaptionsSaver.Desktop;

/// <summary>Small handlers for the main window's toolbar chrome (menu buttons).</summary>
public partial class MainWindow
{
    /// <summary>Opens the clicked toolbar button's ContextMenu as a drop-down menu under it.</summary>
    private void OnMenuButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.VerticalOffset = 4;
        menu.IsOpen = true;
    }
}
