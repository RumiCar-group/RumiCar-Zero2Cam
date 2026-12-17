using RumiCar.Mobile.Core;
using RumiCar.Protocol.Control;
using IImage = Microsoft.Maui.Graphics.IImage;
using Font = Microsoft.Maui.Graphics.Font;

namespace RumiCar.Mobile;

/// <summary>The camera image with the logic's detections over it, scaled to fit.</summary>
internal sealed class CameraDrawable : IDrawable
{
    private IImage? _image;

    public IReadOnlyList<OverlayBox> Boxes { get; private set; } = Array.Empty<OverlayBox>();
    public string Note { get; set; } = "";

    /// <summary>Takes over the image; the one before it is released.</summary>
    public void Show(IImage? image, IReadOnlyList<OverlayBox> boxes)
    {
        var before = _image;
        _image = image;
        Boxes = boxes;
        before?.Dispose();
    }

    public void Draw(ICanvas canvas, RectF area)
    {
        canvas.FillColor = Color.FromArgb("#111827");
        canvas.FillRectangle(area);
        if (_image is null || _image.Width <= 0 || _image.Height <= 0)
        {
            canvas.FontColor = Color.FromArgb("#D1D5DB");
            canvas.FontSize = 14;
            canvas.DrawString(Note, area, HorizontalAlignment.Center, VerticalAlignment.Center);
            return;
        }
        var scale = Math.Min(area.Width / _image.Width, area.Height / _image.Height);
        var left = area.Left + (area.Width - _image.Width * scale) / 2;
        var top = area.Top + (area.Height - _image.Height * scale) / 2;
        canvas.DrawImage(_image, left, top, _image.Width * scale, _image.Height * scale);
        foreach (var b in Boxes)
        {
            var color = b.Color switch
            {
                OverlayColor.Red => Colors.Red,
                OverlayColor.Green => Colors.Lime,
                OverlayColor.Vehicle => Colors.DeepSkyBlue,
                OverlayColor.Intersection => Colors.Orange,
                _ => Colors.Yellow,
            };
            canvas.StrokeColor = color;
            canvas.StrokeSize = b.Confirmed ? 4 : 1.5f;
            canvas.DrawRectangle(left + (float)b.X * scale, top + (float)b.Y * scale, (float)b.Width * scale, (float)b.Height * scale);
            var size = canvas.GetStringSize(b.Label, Font.Default, 11);
            var x = left + (float)b.LabelX * scale;
            var y = top + (float)b.LabelY * scale;
            canvas.FillColor = Color.FromRgba(0, 0, 0, 170);
            canvas.FillRectangle(x, y, size.Width + 6, 15);
            canvas.FontColor = color;
            canvas.FontSize = 11;
            canvas.DrawString(b.Label, x + 3, y, size.Width + 12, 15, HorizontalAlignment.Left, VerticalAlignment.Center);
        }
    }
}

/// <summary>
/// The pad: up is forward, down is reverse, the left and right thirds steer; the
/// marker shows the command being sent.  The zones are those of ManualInput.
/// </summary>
internal sealed class PadDrawable : IDrawable
{
    public (double X, double Y)? Marker { get; set; }
    public bool Enabled { get; set; }

    public void Draw(ICanvas canvas, RectF area)
    {
        canvas.FillColor = Enabled ? Color.FromArgb("#EEF2FF") : Color.FromArgb("#E5E7EB");
        canvas.FillRoundedRectangle(area, 10);
        var w = area.Width;
        var h = area.Height;
        // The dead zone around the centre line: the car stands.
        canvas.FillColor = Enabled ? Color.FromArgb("#C7D2FE") : Color.FromArgb("#D1D5DB");
        var dead = (float)ManualInput.DriveDeadZone * h / 2;
        canvas.FillRectangle(area.Left, area.Center.Y - dead, w, dead * 2);
        canvas.StrokeColor = Color.FromArgb("#9CA3AF");
        canvas.StrokeSize = 1;
        foreach (var side in new[] { -1f, 1f })
        {
            var x = area.Center.X + side * (float)ManualInput.SteerEnter * w / 2;
            canvas.DrawLine(x, area.Top, x, area.Bottom);
        }
        canvas.FontSize = 13;
        canvas.FontColor = Color.FromArgb("#4B5563");
        if (!Enabled)
        {
            canvas.DrawString("「手動」を選ぶとここで操作できます", area, HorizontalAlignment.Center, VerticalAlignment.Center);
            return;
        }
        canvas.DrawString("前進", area.Left, area.Top + 6, w, 20, HorizontalAlignment.Center, VerticalAlignment.Top);
        canvas.DrawString("後退", area.Left, area.Bottom - 26, w, 20, HorizontalAlignment.Center, VerticalAlignment.Bottom);
        canvas.DrawString("左", area.Left + 8, area.Top, 40, h, HorizontalAlignment.Left, VerticalAlignment.Center);
        canvas.DrawString("右", area.Right - 48, area.Top, 40, h, HorizontalAlignment.Right, VerticalAlignment.Center);
        if (Marker is not { } m) return;
        const float r = 20;
        if (w < 2 * r || h < 2 * r) return;   // while the page is laid out again (turning the phone)
        var cx = Math.Clamp(area.Center.X + (float)m.X * w / 2, area.Left + r, area.Right - r);
        var cy = Math.Clamp(area.Center.Y - (float)m.Y * h / 2, area.Top + r, area.Bottom - r);
        canvas.FillColor = Color.FromArgb("#1D4ED8");
        canvas.FillCircle(cx, cy, r);
    }
}
