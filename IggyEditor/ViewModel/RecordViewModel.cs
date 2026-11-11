using IggyEditor.Model;
using Xv2CoreLib.Iggy;

namespace IggyEditor.ViewModel
{
    /// <summary>The record head and the view model for the record's own type (Details), null for a type without one.</summary>
    public class RecordViewModel
    {
        public string Type { get; }
        public int CharacterId { get; }
        public string Export { get; }
        public IggyDocument Owner { get; }
        //Records in an imported library are read-only
        public bool IsReadOnly { get; }

        public object Details { get; }

        /// <param name="owner">The movie or library that has the record.</param>
        public RecordViewModel(IggyDocument owner, int characterId, bool editable)
        {
            IggyRecord record = owner.GetRecord(characterId);
            Type = RecordInfo.GetTypeName(record);
            CharacterId = characterId;
            Export = owner.GetExportName(characterId) ?? "None";
            Owner = owner;
            IsReadOnly = !editable;

            switch (record)
            {
                case IggyShape shape:
                    Details = new ShapeViewModel(owner, shape, editable);
                    break;
                case IggySprite sprite:
                    Details = new SpriteViewModel(sprite);
                    break;
                case IggyBitmap bitmap:
                    Details = new BitmapViewModel(owner, bitmap, editable);
                    break;
                case IggyEditText text:
                    Details = new EditTextViewModel(owner, text, editable);
                    break;
                case IggyFont font:
                    Details = new FontViewModel(font);
                    break;
            }
        }
    }
}
