using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;
using IggyEditor.Model;
using Xv2CoreLib.Iggy;

namespace IggyEditor.ViewModel
{
    public class ShapeViewModel
    {
        public string Header { get; }
        public string BoundsName { get; }
        public string Bounds { get; }
        //Null for a shape that is not a morph shape
        public string EndBounds { get; }
        public bool HasEndBounds => EndBounds != null;
        public int SubShapes { get; }
        public int Vertices { get; }
        public bool HasCurves { get; }
        public List<FillStyleViewModel> Fills { get; }
        public List<LineStyleViewModel> Lines { get; }
        public bool HasFills => Fills.Count > 0;
        public bool HasLines => Lines.Count > 0;

        public ShapeViewModel(IggyDocument document, IggyShape shape, bool editable)
        {
            bool morph = shape.Type == RecordType.MorphShape;
            Header = RecordInfo.GetTypeName(shape);
            BoundsName = morph ? "Start bounds" : "Bounds";
            Bounds = RecordInfo.Rect(shape.Bounds);
            EndBounds = morph ? RecordInfo.Rect(shape.EndBounds) : null;
            SubShapes = shape.SubShapes.Count;
            Vertices = shape.SubShapes.Sum(sub => sub.Vertices.Count);
            HasCurves = shape.HasCurves;
            Fills = shape.SubShapes.SelectMany(sub => sub.Fills ?? new List<IggyFillStyle>())
                .Select((fill, index) => new FillStyleViewModel(document, shape, fill, $"Fill {index + 1}", editable)).ToList();
            Lines = shape.SubShapes.SelectMany(sub => sub.Lines ?? new List<IggyLineStyle>())
                .Select((line, index) => new LineStyleViewModel(document, shape, line, $"Line {index + 1}", editable)).ToList();
        }
    }

    public class FillStyleViewModel : PropertyViewModel
    {
        private readonly IggyDocument document;
        private readonly IggyShape shape;
        private readonly IggyFillStyle fill;

        public string Name { get; }
        //Only solid fills have one color to edit. The others show a summary.
        public bool HasColor { get; }
        public bool IsEditable { get; }
        public string Summary { get; }
        public bool IsSummaryShown => !HasColor;

        public FillStyleViewModel(IggyDocument document, IggyShape shape, IggyFillStyle fill, string name, bool editable)
        {
            this.document = document;
            this.shape = shape;
            this.fill = fill;
            Name = name;
            HasColor = fill.Type == IggyFillType.Solid;
            IsEditable = editable;
            Summary = GetSummary(document, fill);
        }

        public Color? Color
        {
            get => RecordInfo.ToColor(fill.ColorRgba);
            set
            {
                if (value.HasValue && RecordInfo.ToRgba(value.Value) != fill.ColorRgba)
                    Edit(Name, () => Edits.SetRecordProperty(document, shape, fill, nameof(IggyFillStyle.ColorRgba), RecordInfo.ToRgba(value.Value)));
            }
        }

        private static string GetSummary(IggyDocument document, IggyFillStyle fill)
        {
            if (fill.IsBitmap)
                return $"{fill.Type}, bitmap {fill.BitmapId?.ToString() ?? "none"}{(fill.BitmapId.HasValue && document.GetTexture(fill.BitmapId.Value) == null ? " (no texture)" : "")}";

            if (fill.IsGradient)
                return $"{fill.Type}, {fill.Gradient.StopCount} stops: " + string.Join(" ", Enumerable.Range(0, fill.Gradient.StopCount).Select(stop => $"{RecordInfo.Color(fill.Gradient.GetColorRgba(stop))}@{fill.Gradient.GetRatio(stop)}"));

            return $"Solid, {RecordInfo.Color(fill.ColorRgba)}";
        }
    }

    public class LineStyleViewModel : PropertyViewModel
    {
        private readonly IggyDocument document;
        private readonly IggyShape shape;
        private readonly IggyLineStyle line;

        public string Name { get; }
        public string ColorName => Name + " color";
        public string WidthName => Name + " width";
        public bool IsEditable { get; }

        public LineStyleViewModel(IggyDocument document, IggyShape shape, IggyLineStyle line, string name, bool editable)
        {
            this.document = document;
            this.shape = shape;
            this.line = line;
            Name = name;
            IsEditable = editable;
        }

        public Color? Color
        {
            get => RecordInfo.ToColor(line.ColorRgba);
            set
            {
                if (value.HasValue && RecordInfo.ToRgba(value.Value) != line.ColorRgba)
                    Edit(Name, () => Edits.SetRecordProperty(document, shape, line, nameof(IggyLineStyle.ColorRgba), RecordInfo.ToRgba(value.Value)));
            }
        }

        public double? Width
        {
            get => Round(line.Width);
            set
            {
                if (value.HasValue && value != Width)
                    Edit(Name, () => Edits.SetRecordProperty(document, shape, line, nameof(IggyLineStyle.Width), (float)value.Value));
            }
        }
    }
}
