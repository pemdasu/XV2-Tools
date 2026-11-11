using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Media;
using IggyEditor.Model;
using Xv2CoreLib.Iggy;

namespace IggyEditor.ViewModel
{
    public class EditTextViewModel : PropertyViewModel
    {
        private readonly IggyDocument owner;
        private readonly IggyEditText text;

        public bool IsEditable { get; }
        public bool IsReadOnly => !IsEditable;
        public static string[] Aligns { get; } = Enum.GetNames(typeof(IggyTextAlign));
        //Font classes the text can use: the export names of font records in the movie and its libraries
        public List<FontChoice> Fonts { get; }

        public EditTextViewModel(IggyDocument owner, IggyEditText text, bool editable)
        {
            this.owner = owner;
            this.text = text;
            IsEditable = editable;
            Fonts = owner.GetAllDocuments()
                .SelectMany(document => document.Exports.Where(export => document.Records.TryGetValue(export.CharacterId, out IggyRecord record) && record is IggyFont)
                    .Select(export => new FontChoice(export.Name, $"{((IggyFont)document.Records[export.CharacterId]).Name}, {Path.GetFileNameWithoutExtension(document.Path)}")))
                .GroupBy(font => font.Name).Select(group => group.First()).OrderBy(font => font.Name).ToList();
        }

        public string TextName => text.Flags.HasFlag(IggyEditTextFlags.Html) ? "Text (HTML)" : "Text";

        public string Text
        {
            get => text.Text ?? "";
            set
            {
                if ((value ?? "") != Text)
                    Edit("Text", () => SetText(nameof(IggyEditText.Text), value ?? ""));
            }
        }

        public string FontClass
        {
            get => text.FontClass ?? "";
            set
            {
                if ((value ?? "") != FontClass)
                    Edit("Font class", () => SetText(nameof(IggyEditText.FontClass), string.IsNullOrEmpty(value) ? null : value));
            }
        }

        //An edit text with a font record ID (FontId) has no font class
        public string FontWarning => FontClass.Length > 0 && !Fonts.Any(font => font.Name == FontClass)
            ? $"No font in this movie or its libraries is exported as \"{FontClass}\", so the game draws no text." : null;

        public double? FontSize { get => Round(text.FontHeight / RecordInfo.TWIPS); set => SetTwips(value, FontSize, nameof(IggyEditText.FontHeight)); }
        public double? LeftMargin { get => Round(text.LeftMargin / RecordInfo.TWIPS); set => SetTwips(value, LeftMargin, nameof(IggyEditText.LeftMargin)); }
        public double? RightMargin { get => Round(text.RightMargin / RecordInfo.TWIPS); set => SetTwips(value, RightMargin, nameof(IggyEditText.RightMargin)); }
        public double? Indent { get => Round(text.Indent / RecordInfo.TWIPS); set => SetTwips(value, Indent, nameof(IggyEditText.Indent)); }

        public double? Leading
        {
            get => Round(text.Leading / RecordInfo.TWIPS);
            set
            {
                if (value.HasValue && value != Leading)
                    Edit("Leading", () => SetText(nameof(IggyEditText.Leading), (short)Math.Round(value.Value * RecordInfo.TWIPS)));
            }
        }

        public double? MaxLength
        {
            get => text.MaxLength;
            set
            {
                if (value.HasValue && value != text.MaxLength)
                    Edit("Max length", () => SetText(nameof(IggyEditText.MaxLength), (ushort)value.Value));
            }
        }

        public Color? Color
        {
            get => RecordInfo.ToColor(text.ColorRgba);
            set
            {
                if (value.HasValue && RecordInfo.ToRgba(value.Value) != text.ColorRgba)
                    Edit("Color", () => SetText(nameof(IggyEditText.ColorRgba), RecordInfo.ToRgba(value.Value)));
            }
        }

        public int Align
        {
            get => text.Align;
            set
            {
                if (value >= 0 && value != text.Align)
                    Edit("Align", () => SetText(nameof(IggyEditText.Align), (byte)value));
            }
        }

        public double? Left { get => Round(text.Bounds.XMin); set => SetBound(value, Left, (bounds, edge) => bounds[0].XMin = edge); }
        public double? Top { get => Round(text.Bounds.YMin); set => SetBound(value, Top, (bounds, edge) => bounds[0].YMin = edge); }
        public double? Right { get => Round(text.Bounds.XMax); set => SetBound(value, Right, (bounds, edge) => bounds[0].XMax = edge); }
        public double? Bottom { get => Round(text.Bounds.YMax); set => SetBound(value, Bottom, (bounds, edge) => bounds[0].YMax = edge); }

        public bool WordWrap { get => HasFlag(IggyEditTextFlags.WordWrap); set => SetFlag(IggyEditTextFlags.WordWrap, value); }
        public bool Multiline { get => HasFlag(IggyEditTextFlags.Multiline); set => SetFlag(IggyEditTextFlags.Multiline, value); }
        public bool Password { get => HasFlag(IggyEditTextFlags.Password); set => SetFlag(IggyEditTextFlags.Password, value); }
        public bool ReadOnly { get => HasFlag(IggyEditTextFlags.ReadOnly); set => SetFlag(IggyEditTextFlags.ReadOnly, value); }
        public bool AutoSize { get => HasFlag(IggyEditTextFlags.AutoSize); set => SetFlag(IggyEditTextFlags.AutoSize, value); }
        public bool NoSelect { get => HasFlag(IggyEditTextFlags.NoSelect); set => SetFlag(IggyEditTextFlags.NoSelect, value); }
        public bool Border { get => HasFlag(IggyEditTextFlags.Border); set => SetFlag(IggyEditTextFlags.Border, value); }
        public bool WasStatic { get => HasFlag(IggyEditTextFlags.WasStatic); set => SetFlag(IggyEditTextFlags.WasStatic, value); }
        public bool Html { get => HasFlag(IggyEditTextFlags.Html); set => SetFlag(IggyEditTextFlags.Html, value); }
        public bool UseOutlines { get => HasFlag(IggyEditTextFlags.UseOutlines); set => SetFlag(IggyEditTextFlags.UseOutlines, value); }

        private void SetText(string property, object value) => Edits.SetRecordProperty(owner, text, text, property, value);

        private void SetTwips(double? value, double? current, string property)
        {
            if (value.HasValue && value != current)
                Edit(property, () => SetText(property, (ushort)Math.Round(value.Value * RecordInfo.TWIPS)));
        }

        private void SetBound(double? value, double? current, Action<IggyRect[], float> change)
        {
            if (!value.HasValue || value == current)
                return;

            var bounds = new[] { text.Bounds };
            change(bounds, (float)value.Value);
            Edit("Bounds", () => SetText(nameof(IggyEditText.Bounds), bounds[0]));
        }

        private bool HasFlag(IggyEditTextFlags flag) => text.Flags.HasFlag(flag);

        private void SetFlag(IggyEditTextFlags flag, bool value)
        {
            if (value != HasFlag(flag))
                Edit("Flags", () => SetText(nameof(IggyEditText.Flags), value ? text.Flags | flag : text.Flags & ~flag));
        }
    }

    public class FontChoice
    {
        public string Name { get; }
        public string Detail { get; }

        public FontChoice(string name, string detail)
        {
            Name = name;
            Detail = detail;
        }

        //An editable ComboBox writes the text of the picked item into its Text
        public override string ToString() => Name;
    }
}
