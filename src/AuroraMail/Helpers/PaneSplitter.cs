using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace AuroraMail.Helpers;

/// <summary>Separador arrastrable para redimensionar la columna que tiene a su izquierda.</summary>
public sealed class PaneSplitter : Grid
{
    public ColumnDefinition? Target { get; set; }
    public double MinTarget { get; set; } = 200;
    public double MaxTarget { get; set; } = 700;
    public event Action<double>? Resized;

    private bool _dragging;
    private double _startX, _startWidth;
    private readonly Border _line;

    public PaneSplitter()
    {
        Width = 6;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        _line = new Border { Width = 2, HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0, CornerRadius = new CornerRadius(1) };
        Children.Add(_line);
        Loaded += (_, _) => _line.Background = (Brush)Application.Current.Resources["AuroraAccentBrush"];
        PointerEntered += (_, _) => _line.Opacity = 0.8;
        PointerExited += (_, _) => { if (!_dragging) _line.Opacity = 0; };
        PointerPressed += OnPressed;
        PointerMoved += OnMoved;
        PointerReleased += OnReleased;
        PointerCaptureLost += (_, _) => { _dragging = false; _line.Opacity = 0; };
    }

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (Target == null) return;
        _dragging = true;
        _startX = e.GetCurrentPoint(null).Position.X;
        _startWidth = Target.ActualWidth;
        CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || Target == null) return;
        var x = e.GetCurrentPoint(null).Position.X;
        var w = Math.Clamp(_startWidth + (x - _startX), MinTarget, MaxTarget);
        Target.Width = new GridLength(w);
        e.Handled = true;
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        ReleasePointerCapture(e.Pointer);
        _line.Opacity = 0;
        if (Target != null) Resized?.Invoke(Target.ActualWidth);
    }
}
