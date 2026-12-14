namespace MiniDesk.Core.Windows;
public enum DesktopLocation { Embedded, Detached }
public sealed class DesktopPresentationState
{
    public DesktopLocation Location {get;private set;}
    public bool Moving {get;private set;}
    public bool Begin(DesktopLocation target){if(Moving||target==Location)return false;Moving=true;return true;}
    public void Commit(DesktopLocation target){if(!Moving)throw new InvalidOperationException("No display transition");Location=target;Moving=false;}
    public void Abort()=>Moving=false;
    // Closing a display requests return to embedded; it is never a session sign-out.
    public DesktopLocation CloseTarget=>DesktopLocation.Embedded;
}
