using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using Windows.UI.Core;

namespace FeasibilityPoc.Controls;

/// <summary>
/// Hit-testable vertical divider grip along the sidebar edge that displays the native
/// Windows horizontal-resize cursor (<see cref="InputSystemCursorShape.SizeWestEast"/>).
/// </summary>
public sealed class SidebarResizeGrip : Grid
{
    private static readonly InputCursor ResizeCursor =
        InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);

    public SidebarResizeGrip()
    {
        ProtectedCursor = ResizeCursor;
    }
}
