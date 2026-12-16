using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace WinBlip.Controls;

public sealed class SidebarDivider : UserControl
{
    private uint? _drag;
    private double _offset;
    public event Action<double>? ResizeTo;
    public event Action? ResetWidth;
    public event Action<bool>? Highlight;

    public SidebarDivider()
    {
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        PointerEntered += (_, _) => Highlight?.Invoke(true);
        PointerExited += (_, _) => Highlight?.Invoke(_drag.HasValue);
        PointerPressed += (_, e) =>
        {
            var point = e.GetCurrentPoint(this);
            if (_drag.HasValue || !point.Properties.IsLeftButtonPressed || !CapturePointer(e.Pointer)) return;
            _offset = point.Position.X;
            _drag = e.Pointer.PointerId;
            Highlight?.Invoke(true);
            e.Handled = true;
        };
        PointerMoved += (_, e) =>
        {
            if (_drag != e.Pointer.PointerId) return;
            // Measure against the workspace, not the divider that moves under the pointer.
            ResizeTo?.Invoke(e.GetCurrentPoint((Microsoft.UI.Xaml.UIElement)Parent).Position.X - _offset);
            e.Handled = true;
        };
        PointerReleased += (_, e) =>
        {
            if (_drag == e.Pointer.PointerId) ReleasePointerCapture(e.Pointer);
        };
        PointerCaptureLost += (_, e) =>
        {
            if (_drag != e.Pointer.PointerId) return;
            _drag = null;
            Highlight?.Invoke(false);
        };
        DoubleTapped += (_, e) => { ResetWidth?.Invoke(); e.Handled = true; };
        KeyDown += (_, e) =>
        {
            if (e.Key is not (VirtualKey.Left or VirtualKey.Right)) return;
            var x = TransformToVisual((Microsoft.UI.Xaml.UIElement)Parent).TransformPoint(default).X;
            ResizeTo?.Invoke(x + (e.Key == VirtualKey.Left ? -16 : 16));
            e.Handled = true;
        };
    }
}
