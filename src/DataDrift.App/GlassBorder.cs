using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DataDrift.App;

// DWM supplies the backdrop. Only local reflections follow the pointer.
public sealed class GlassBorder : Border
{
    private readonly RadialGradientBrush highlight = new(Colors.White, Color.FromArgb(0, 255, 255, 255))
    {
        MappingMode = BrushMappingMode.Absolute, RadiusX = 110, RadiusY = 72, Opacity = 0
    };
    private readonly Pen rim;
    private readonly RadialGradientBrush reflection = new(Color.FromArgb(25, 255, 255, 255), Color.FromArgb(0, 255, 255, 255))
    {
        MappingMode = BrushMappingMode.Absolute, RadiusX = 104, RadiusY = 56, Opacity = 0
    };

    public GlassBorder() => rim = new Pen(highlight, 1);

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (Application.Current is not App { UseGlass: true } || ActualWidth < 6 || ActualHeight < 6) return;
        double radius = Math.Max(0, CornerRadius.TopLeft - 1);
        dc.DrawRoundedRectangle(reflection, rim, new Rect(1, 1, ActualWidth - 2, ActualHeight - 2), radius, radius);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!SystemParameters.ClientAreaAnimation || Application.Current is not App { UseGlass: true }) return;
        var point = e.GetPosition(this);
        if ((point - highlight.Center).LengthSquared < 16 && highlight.Opacity > 0) return;
        reflection.Center = reflection.GradientOrigin = point;
        reflection.Opacity = 1;
        highlight.Center = highlight.GradientOrigin = point;
        highlight.Opacity = .42;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        reflection.Opacity = highlight.Opacity = 0;
    }
}
