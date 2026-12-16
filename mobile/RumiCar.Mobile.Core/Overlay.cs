using RumiCar.Protocol;
using RumiCar.Protocol.Telemetry;

namespace RumiCar.Mobile.Core;

public enum OverlayColor { Other, Red, Green, Vehicle, Intersection }

/// <summary>A frame drawn over the camera image, in image pixels.</summary>
/// <param name="Confirmed">Confirmed over several frames (drawn thick); otherwise seen in this frame only.</param>
public sealed record OverlayBox(double X, double Y, double Width, double Height, double LabelX, double LabelY,
                                string Label, OverlayColor Color, bool Confirmed);

/// <summary>
/// The detectors' results (aux output of cam_drive) as boxes over the image and
/// as text, the same as on the PC.  A detector that has reported cells says
/// where it looks (local); the others judge the whole view and frame the image.
/// </summary>
public sealed class Overlay
{
    private const double LabelHeight = 13;
    private readonly HashSet<int> _local = new();
    private List<string> _names = new();

    /// <summary>The detectors' names in the order of the aux output (status aux_names).</summary>
    public IReadOnlyList<string> Names => _names;

    public void SetNames(List<string> names)
    {
        if (!names.SequenceEqual(_names)) _local.Clear();   // another logic or pack: learn the kinds afresh
        _names = names;
    }

    public string Describe(AuxFormat1.Decoded? aux)
    {
        if (aux is null) return _names.Count == 0 ? "-" : "（このフレームには検出結果がありません）";
        Learn(aux);
        return string.Join("　", aux.Detections.Select(d =>
        {
            var name = d.Index < _names.Count ? Capability.DescribeDetector(_names[d.Index]) : $"#{d.Index}";
            var mark = d.Active ? " ●" : d.Present ? " ○" : "";
            return _local.Contains(d.Index) ? $"{name} {d.Score:F2} ({d.CellX},{d.CellY}) ×{d.Cells}{mark}" : $"{name} {d.Score:F2}{mark}";
        }));
    }

    public IReadOnlyList<OverlayBox> Boxes(AuxFormat1.Decoded? aux, int imageWidth, int imageHeight)
    {
        if (aux is null || imageWidth <= 0 || imageHeight <= 0) return Array.Empty<OverlayBox>();
        Learn(aux);
        var cellW = imageWidth / (double)aux.GridX;
        var cellH = imageHeight / (double)aux.GridY;
        var boxes = new List<OverlayBox>();
        var whole = 0;   // whole-view detectors so far: their frames and labels are stacked
        foreach (var d in aux.Detections)
        {
            if (!d.Present && !d.Active) continue;
            var name = d.Index < _names.Count ? _names[d.Index] : "";
            var label = $"{Capability.DescribeDetector(name)} {d.Score:F2}";
            if (_local.Contains(d.Index))
            {
                double x = d.CellX * cellW, y = d.CellY * cellH;
                boxes.Add(new OverlayBox(x, y, cellW, cellH, x, Math.Max(0, y - LabelHeight), label, ColorOf(name), d.Active));
            }
            else
            {
                var inset = 2 + 4 * whole;
                boxes.Add(new OverlayBox(inset, inset, imageWidth - 2 * inset, imageHeight - 2 * inset,
                                         inset + 2, inset + 2 + LabelHeight * whole, label, ColorOf(name), d.Active));
                whole++;
            }
        }
        return boxes;
    }

    private void Learn(AuxFormat1.Decoded aux)
    {
        foreach (var d in aux.Detections)
            if (d.Cells > 0) _local.Add(d.Index);
    }

    private static OverlayColor ColorOf(string name) =>
        name.Contains("red", StringComparison.Ordinal) ? OverlayColor.Red
        : name.Contains("green", StringComparison.Ordinal) ? OverlayColor.Green
        : name.Contains("vehicle", StringComparison.Ordinal) ? OverlayColor.Vehicle
        : name.Contains("intersection", StringComparison.Ordinal) ? OverlayColor.Intersection
        : OverlayColor.Other;
}
