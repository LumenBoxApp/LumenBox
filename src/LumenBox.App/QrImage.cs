using System.Windows;
using System.Windows.Media;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>A QR code as a WPF image (dark modules on white, with the 4-module quiet zone phones need).</summary>
static class QrImage
{
    public static ImageSource Create(string text)
    {
        var qr = QrCode.Encode(text);
        const int quiet = 4;
        int n = qr.Size + quiet * 2;
        var dark = new GeometryGroup { FillRule = FillRule.Nonzero };
        for (int y = 0; y < qr.Size; y++)
            for (int x = 0; x < qr.Size; x++)
                if (qr[x, y]) dark.Children.Add(new RectangleGeometry(new Rect(x + quiet, y + quiet, 1, 1)));
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(0, 0, n, n))));
        group.Children.Add(new GeometryDrawing(Brushes.Black, null, dark));
        // Sharp edges when scaled up.
        RenderOptions.SetEdgeMode(group, EdgeMode.Aliased);
        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }
}
