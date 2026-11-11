using System;
using IggyEditor.Model;
using Xv2CoreLib.Iggy;
using Xv2CoreLib.IggyTexture;

namespace IggyEditor.ViewModel
{
    public class BitmapViewModel : PropertyViewModel
    {
        private readonly IggyDocument owner;
        private readonly IggyBitmap bitmap;

        public bool IsEditable { get; }
        public string Channels { get; }
        public string SourceTag { get; }
        public string Texture { get; }

        public BitmapViewModel(IggyDocument owner, IggyBitmap bitmap, bool editable)
        {
            this.owner = owner;
            this.bitmap = bitmap;
            IsEditable = editable;
            Channels = bitmap.Channels.ToString();
            SourceTag = Enum.IsDefined(typeof(SwfBitmapTag), bitmap.SourceTag) ? bitmap.SourceTag.ToString() : $"0x{(byte)bitmap.SourceTag:X2}";
            IggyTextureEntry texture = owner.GetTexture(bitmap.CharacterId);
            Texture = texture == null ? "Missing in " + (owner.Ted != null ? ".iggyted" : ".iggytex") : RecordInfo.GetDdsSummary(texture.Data);
        }

        public double? Width
        {
            get => bitmap.Width;
            set
            {
                if (value.HasValue && value != bitmap.Width)
                    Edit("Width", () => Edits.SetRecordProperty(owner, bitmap, bitmap, nameof(IggyBitmap.Width), (short)value.Value));
            }
        }

        public double? Height
        {
            get => bitmap.Height;
            set
            {
                if (value.HasValue && value != bitmap.Height)
                    Edit("Height", () => Edits.SetRecordProperty(owner, bitmap, bitmap, nameof(IggyBitmap.Height), (short)value.Value));
            }
        }
    }
}
