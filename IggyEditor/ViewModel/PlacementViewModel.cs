using System;
using System.Collections.Generic;
using System.Linq;
using IggyEditor.Model;
using IggyEditor.Rendering;
using Xv2CoreLib.Iggy;

namespace IggyEditor.ViewModel
{
    public class PlacementViewModel : PropertyViewModel
    {
        private static readonly (IggyBlendMode Mode, string Name)[] BlendModeNames =
        {
            (IggyBlendMode.Keep, "Keep previous"), (IggyBlendMode.Normal, "Normal"), (IggyBlendMode.Layer, "Layer"), (IggyBlendMode.Multiply, "Multiply"),
            (IggyBlendMode.Screen, "Screen"), (IggyBlendMode.Lighten, "Lighten"), (IggyBlendMode.Darken, "Darken"), (IggyBlendMode.Add, "Add"),
            (IggyBlendMode.Subtract, "Subtract"), (IggyBlendMode.Difference, "Difference"), (IggyBlendMode.Invert, "Invert"), (IggyBlendMode.Alpha, "Alpha"),
            (IggyBlendMode.Erase, "Erase"), (IggyBlendMode.Overlay, "Overlay"), (IggyBlendMode.HardLight, "Hard light")
        };

        private readonly IggyDocument document;
        private readonly int ownerId;
        private readonly int frame;
        private DisplayObject item;
        private bool shown;
        private readonly Action<bool> setHidden;
        private MatrixParts parts;
        private ColorTransform colorTransform;

        /// <param name="ownerId">The timeline the object is on: IggyDocument.ROOT_TIMELINE or a sprite ID.</param>
        /// <param name="frame">The frame of the timeline that item was taken from.</param>
        public PlacementViewModel(IggyDocument document, int ownerId, int frame, DisplayObject item, bool hidden, Action<bool> setHidden)
        {
            this.document = document;
            this.ownerId = ownerId;
            this.frame = frame;
            this.item = item;
            shown = !hidden;
            this.setHidden = setHidden;
            parts = MatrixParts.From(item.Matrix);
            colorTransform = ColorTransform.From(item.ColorTransform);
            Filters = (item.Place.Filters ?? new List<IggyFilter>()).Select(filter => new InfoRow() { Name = GetFilterName(filter), Value = "Not drawn" }).ToList();
        }

        //WPF reads a property again right after it sets it, so the getters must show the edit before the window builds a new view model
        private void EditPlace(string name, Action edit)
        {
            Edit(name, edit);
            item = Timeline.GetDisplayList(document, document.GetTimeline(ownerId), frame).FirstOrDefault(other => other.Place == item.Place) ?? item;
            parts = MatrixParts.From(item.Matrix);
            colorTransform = ColorTransform.From(item.ColorTransform);
        }

        #region Placement
        public double? Depth
        {
            get => item.Depth;
            set
            {
                if (value.HasValue && value.Value != item.Depth)
                    EditPlace("Depth", () => Edits.SetDepth(document, ownerId, item, (ushort)value.Value));
            }
        }

        public string InstanceName
        {
            get => item.Name ?? "";
            set
            {
                if ((value ?? "") != InstanceName)
                    EditPlace("Instance name", () => Edits.SetName(document, ownerId, item, value ?? ""));
            }
        }

        public bool ShowOnCanvas
        {
            get => shown;
            set
            {
                if (value == shown)
                    return;

                shown = value;
                setHidden(!shown);
            }
        }

        public static List<string> BlendModes { get; } = BlendModeNames
            .Select(blend => blend.Mode == IggyBlendMode.Keep || IggyCanvas.DrawsBlendMode((byte)blend.Mode) ? blend.Name : blend.Name + " (game preview only)").ToList();

        //A value that is not a blend mode shows as Keep previous
        public int BlendMode
        {
            get => Math.Max(0, Array.FindIndex(BlendModeNames, blend => (byte)blend.Mode == item.LastPlace.BlendMode));
            set
            {
                if (value >= 0 && value != BlendMode)
                    EditPlace("Blend mode", () => Edits.SetBlendMode(document, ownerId, item, (byte)BlendModeNames[value].Mode));
            }
        }

        public double? Ratio
        {
            get => item.Ratio;
            set
            {
                if (value.HasValue && value.Value != item.Ratio)
                    EditPlace("Morph ratio", () => Edits.SetRatio(document, ownerId, item, (ushort)value.Value));
            }
        }

        public double? ClipDepth
        {
            get => item.ClipDepth;
            set
            {
                if (value.HasValue && value.Value != item.ClipDepth)
                    EditPlace("Mask up to depth", () => Edits.SetClipDepth(document, ownerId, item, (ushort)value.Value));
            }
        }

        public string Character => item.CharacterId.HasValue ? $"{item.CharacterId} ({RecordInfo.GetTypeName(item.Document.GetRecord(item.CharacterId.Value))})" : "None";
        public string From => item.Document == null ? "Not found" : item.Document == document ? "This movie" : System.IO.Path.GetFileName(item.Document.Path);
        public string ClassName => item.Place.ClassName ?? "";
        public string PlacedOnFrame => (item.StartFrame + 1).ToString();
        public string RemovedOnFrame => item.Place.EndFrame == IggyTimeline.NEVER_REMOVED ? "Never" : (item.Place.EndFrame + 1).ToString();
        public string CacheAsBitmap => ((item.Place.Flags & IggyPlace.FLAG_CACHE_AS_BITMAP) != 0).ToString();
        public string RawFlags => $"0x{item.LastPlace.Flags:X2}";
        #endregion

        #region Transform
        public double? X { get => Round(parts.X); set => SetPart(value, X, (edited, number) => edited[0].X = number); }
        public double? Y { get => Round(parts.Y); set => SetPart(value, Y, (edited, number) => edited[0].Y = number); }
        public double? ScaleX { get => Round(parts.ScaleX); set => SetPart(value, ScaleX, (edited, number) => edited[0].ScaleX = number); }
        public double? ScaleY { get => Round(parts.ScaleY); set => SetPart(value, ScaleY, (edited, number) => edited[0].ScaleY = number); }
        public double? Rotation { get => Round(parts.Rotation); set => SetPart(value, Rotation, (edited, number) => edited[0].Rotation = number); }
        public double? Skew { get => Round(parts.Skew); set => SetPart(value, Skew, (edited, number) => edited[0].Skew = number); }

        public string MatrixValues => $"{RecordInfo.Number(item.Matrix.A)}, {RecordInfo.Number(item.Matrix.B)}, {RecordInfo.Number(item.Matrix.C)}, {RecordInfo.Number(item.Matrix.D)}";

        private void SetPart(double? value, double? current, Action<MatrixParts[], double> change)
        {
            if (!value.HasValue || value == current)
                return;

            var edited = new[] { parts };
            change(edited, value.Value);
            EditPlace("Transform", () => Edits.SetMatrix(document, ownerId, item, edited[0].ToMatrix()));
        }
        #endregion

        #region Color transform
        public double? MultiplyRed { get => Round(colorTransform.Multiply.X); set => SetMultiply(0, value, MultiplyRed); }
        public double? MultiplyGreen { get => Round(colorTransform.Multiply.Y); set => SetMultiply(1, value, MultiplyGreen); }
        public double? MultiplyBlue { get => Round(colorTransform.Multiply.Z); set => SetMultiply(2, value, MultiplyBlue); }
        public double? MultiplyAlpha { get => Round(colorTransform.Multiply.W); set => SetMultiply(3, value, MultiplyAlpha); }
        public double? AddRed { get => Round(colorTransform.Add.X * 255); set => SetAdd(0, value, AddRed); }
        public double? AddGreen { get => Round(colorTransform.Add.Y * 255); set => SetAdd(1, value, AddGreen); }
        public double? AddBlue { get => Round(colorTransform.Add.Z * 255); set => SetAdd(2, value, AddBlue); }
        public double? AddAlpha { get => Round(colorTransform.Add.W * 255); set => SetAdd(3, value, AddAlpha); }

        private void SetMultiply(int channel, double? value, double? current)
        {
            if (value.HasValue && value != current)
                EditPlace("Color transform", () => Edits.SetColorTransform(document, ownerId, item, edited => edited.SetMultiply(channel, (float)value.Value)));
        }

        private void SetAdd(int channel, double? value, double? current)
        {
            if (value.HasValue && value != current)
                EditPlace("Color transform", () => Edits.SetColorTransform(document, ownerId, item, edited => edited.SetAdd(channel, (short)value.Value)));
        }
        #endregion

        public List<InfoRow> Filters { get; }
        public bool HasFilters => Filters.Count > 0;

        private static string GetFilterName(IggyFilter filter)
        {
            switch (filter.FilterId)
            {
                case IggyFilter.DROP_SHADOW:
                    return "Drop shadow";
                case IggyFilter.GLOW:
                    return "Glow";
                case IggyFilter.COLOR_MATRIX:
                    return "Color matrix";
                default:
                    return $"Filter {filter.FilterId}";
            }
        }
    }
}
