using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Siua.Controls;

/// <summary>随明暗主题自动切换黑白配色的 Siua 矢量图标。</summary>
public sealed class SiuaLogo : UserControl
{
    private const string BackRibbonData =
        "M 25,114 C 12,114 8,101 16,88 C 23,76 35,66 52,54 C 72,41 94,35 109,38 C 122,41 125,55 117,66 C 110,76 96,80 86,90 C 75,101 58,105 42,111 C 35,113 30,114 25,114 Z";

    private const string UpperWingData =
        "M 68,7 C 81,7 87,20 86,38 C 85,54 79,68 74,80 C 66,95 57,108 51,98 C 46,88 45,79 34,72 C 21,64 11,57 12,46 C 13,34 25,31 37,37 C 42,39 45,39 48,30 C 53,16 58,7 68,7 Z";

    private const string FrontTeardropData =
        "M 63,52 C 74,62 84,78 84,96 C 84,111 76,119 67,119 C 56,119 48,107 48,89 C 48,72 54,60 63,52 Z";

    public SiuaLogo()
    {
        var canvas = new Canvas
        {
            Width = 128,
            Height = 128
        };

        canvas.Children.Add(CreatePath(BackRibbonData, 0.32));
        canvas.Children.Add(CreatePath(UpperWingData, 0.68));
        canvas.Children.Add(CreatePath(FrontTeardropData, 1.0));

        Content = new Viewbox
        {
            Stretch = Stretch.Uniform,
            Child = canvas
        };
    }

    private static Path CreatePath(string geometryData, double opacity)
    {
        var path = new Path
        {
            Data = Geometry.Parse(geometryData),
            Opacity = opacity
        };
        path[!Shape.FillProperty] = new DynamicResourceExtension("SiuaLogoBrush");
        return path;
    }
}
