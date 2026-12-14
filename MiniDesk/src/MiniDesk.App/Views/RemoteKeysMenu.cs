using System.Windows.Controls;
using System.Windows.Controls.Primitives;
namespace MiniDesk.App.Views;

/// <summary>Opens a toolbar button's "Remote keys" context menu on left click (same pattern as Add connection).</summary>
static class RemoteKeysMenu
{
    public static void Open(object sender)
    {
        if(sender is not Button {ContextMenu:{} menu} button||!button.IsEnabled)return;
        menu.PlacementTarget=button;menu.Placement=PlacementMode.Bottom;menu.IsOpen=true;
    }
}
