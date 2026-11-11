using System;
using System.Collections.Generic;
using System.Linq;
using CSharpImageLibrary;
using Xv2CoreLib.ABC;
using Xv2CoreLib.Iggy;
using Xv2CoreLib.IggyTexture;
using Xv2CoreLib.Resource.Image;
using Xv2CoreLib.Resource.UndoRedo;

namespace IggyEditor.Model
{
    /// <summary>
    /// A timeline is named by its owner (IggyDocument.ROOT_TIMELINE or a sprite ID).
    /// Placement edits change the place command that is active at the shown frame (DisplayObject.LastPlace), like a keyframe.
    /// </summary>
    public static partial class Edits
    {
        public const string DEFAULT_FONT_CLASS = "sysfont01";

        #region Placement
        public static void SetMatrix(IggyDocument document, int ownerId, DisplayObject item, IggyMatrix matrix)
        {
            IggyPlace place = item.LastPlace;
            var undos = new List<IUndoRedo>();
            SpreadMatrix(document, ownerId, item, matrix, undos);
            SetFlag(undos, place, IggyPlace.FLAG_MATRIX, true);
            Set(undos, place, nameof(IggyPlace.Matrix), matrix);
            Commit(document, undos, "Placement matrix");
        }

        public static void SetColorTransform(IggyDocument document, int ownerId, DisplayObject item, Action<IggyColorTransform> change)
        {
            IggyPlace place = item.LastPlace;
            IggyColorTransform transform = item.ColorTransform?.Clone() ?? IggyColorTransform.CreateIdentity();
            change(transform);
            transform.UseAllTerms();

            var undos = new List<IUndoRedo>();
            SpreadColorTransform(document, ownerId, item, transform, undos);
            Set(undos, place, nameof(IggyPlace.ColorTransform), transform);
            SetFlag(undos, place, IggyPlace.FLAG_COLOR_TRANSFORM, true);
            Commit(document, undos, "Color transform");
        }

        public static void RemoveColorTransform(IggyDocument document, int ownerId, DisplayObject item)
        {
            IggyPlace place = item.LastPlace;

            if (place.ColorTransform == null)
                throw new InvalidOperationException("The color transform comes from an earlier frame. Remove it on the frame that sets it.");

            var undos = new List<IUndoRedo>();
            Set(undos, place, nameof(IggyPlace.ColorTransform), null);
            SetFlag(undos, place, IggyPlace.FLAG_COLOR_TRANSFORM, false);
            Commit(document, undos, "Remove color transform");
        }

        public static void SetBlendMode(IggyDocument document, int ownerId, DisplayObject item, byte blendMode)
        {
            var undos = new List<IUndoRedo>();
            Set(undos, item.LastPlace, nameof(IggyPlace.BlendMode), blendMode);
            Commit(document, undos, "Blend mode");
        }

        public static void SetRatio(IggyDocument document, int ownerId, DisplayObject item, ushort ratio)
        {
            var undos = new List<IUndoRedo>();
            Set(undos, item.LastPlace, nameof(IggyPlace.Ratio), ratio);
            Commit(document, undos, "Morph ratio");
        }

        /// <summary>0 makes the object a normal object again.</summary>
        public static void SetClipDepth(IggyDocument document, int ownerId, DisplayObject item, ushort clipDepth)
        {
            if (clipDepth != 0 && clipDepth <= item.Depth)
                throw new InvalidOperationException($"A mask covers the depths above it, so the clip depth must be above {item.Depth}.");

            var undos = new List<IUndoRedo>();
            Set(undos, item.LastPlace, nameof(IggyPlace.ClipDepth), clipDepth);
            SetFlag(undos, item.LastPlace, IggyPlace.FLAG_CLIP_DEPTH, clipDepth != 0);
            Commit(document, undos, "Clip depth");
        }

        /// <summary>The instance name AS3 finds the object by. Empty removes it.</summary>
        public static void SetName(IggyDocument document, int ownerId, DisplayObject item, string name)
        {
            name = string.IsNullOrEmpty(name) ? null : name;
            var undos = new List<IUndoRedo>();
            Set(undos, item.LastPlace, nameof(IggyPlace.Name), name);
            SetFlag(undos, item.LastPlace, IggyPlace.FLAG_NAME, name != null);
            Commit(document, undos, "Instance name");
        }

        /// <summary>Move the object, with all its moves and its remove, to another depth. The depth must be unused in the timeline.</summary>
        public static void SetDepth(IggyDocument document, int ownerId, DisplayObject item, ushort depth)
        {
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            List<IggyTimelineCommand> owned = GetObjectCommands(commands, item.Place);

            if (depth == 0)
                throw new InvalidOperationException("The frame player skips objects at depth 0.");

            if (commands.Except(owned).Any(command => IggyTimeline.GetDepth(command) == depth))
                throw new InvalidOperationException($"Depth {depth} is already used in this timeline.");

            var undos = new List<IUndoRedo>();

            foreach (IggyTimelineCommand command in owned)
                Set(undos, command, nameof(IggyPlace.Depth), depth);

            Commit(document, undos, "Depth");
        }

        public static void RemovePlacement(IggyDocument document, int ownerId, DisplayObject item)
        {
            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            var undos = new List<IUndoRedo>();

            foreach (IggyTimelineCommand command in GetObjectCommands(commands, item.Place).AsEnumerable().Reverse())
                Remove(undos, commands, command);

            Commit(document, undos, "Remove placement");
        }

        /// <summary>Place a record of this document at frame, on a depth above all others, with its origin at (x, y).</summary>
        public static IggyPlace AddPlacement(IggyDocument document, int ownerId, int frame, int characterId, float x, float y)
        {
            var undos = new List<IUndoRedo>();
            IggyPlace place = AddPlacement(document, ownerId, frame, characterId, x, y, undos);
            Commit(document, undos, "Add placement");
            return place;
        }

        private static IggyPlace AddPlacement(IggyDocument document, int ownerId, int frame, int characterId, float x, float y, List<IUndoRedo> undos)
        {
            if (ownerId == characterId)
                throw new InvalidOperationException("A sprite cannot be placed on its own timeline.");

            List<IggyTimelineCommand> commands = document.GetTimeline(ownerId);
            int depth = IggyTimeline.GetDepthCount(commands);

            if (depth > ushort.MaxValue)
                throw new InvalidOperationException("No depth is free above the other objects.");

            var place = new IggyPlace() { Character = characterId, Depth = (ushort)depth, Flags = IggyPlace.FLAG_MATRIX, Matrix = new IggyMatrix() { A = 1, D = 1, Tx = x, Ty = y } };

            if (!commands.OfType<IggyShowFrame>().Any())
                Insert(undos, commands, commands.Count, new IggyShowFrame());

            Insert(undos, commands, GetFrameEnd(commands, frame), place);
            return place;
        }

        /// <summary>
        /// Place the record of item again at frame, above all others, with the state item has at its frame.
        /// The instance name is not copied, because AS3 finds objects by it.
        /// </summary>
        public static IggyPlace CopyPlacement(IggyDocument document, int ownerId, int frame, DisplayObject item)
        {
            if (item.Document != document || !item.CharacterId.HasValue)
                throw new InvalidOperationException("Only objects that show a record of the open movie can be copied.");

            var undos = new List<IUndoRedo>();
            IggyPlace place = AddPlacement(document, ownerId, frame, item.CharacterId.Value, 0, 0, undos);
            place.Matrix = item.Matrix;
            place.Ratio = item.Ratio;

            if (item.ColorTransform != null)
            {
                place.ColorTransform = item.ColorTransform.Clone();
                place.Flags |= IggyPlace.FLAG_COLOR_TRANSFORM;
            }

            Commit(document, undos, "Copy placement");
            return place;
        }

        private static List<IggyTimelineCommand> GetObjectCommands(List<IggyTimelineCommand> commands, IggyPlace place)
        {
            var result = new List<IggyTimelineCommand>() { place };

            foreach (IggyTimelineCommand command in commands.Skip(commands.IndexOf(place) + 1))
            {
                switch (command)
                {
                    case IggyPlace next when next.Depth == place.Depth:
                        if (next.CreatesObject)
                            return result;

                        result.Add(next);
                        break;
                    case IggyRemove remove when remove.Depth == place.Depth:
                        result.Add(remove);
                        return result;
                }
            }

            return result;
        }
        #endregion

        #region Frames
        //Index of the ShowFrame that ends frame, or the command count when the timeline has fewer frames
        private static int GetFrameEnd(List<IggyTimelineCommand> commands, int frame)
        {
            int current = 0;

            for (int i = 0; i < commands.Count; i++)
            {
                if (commands[i] is IggyShowFrame && current++ == frame)
                    return i;
            }

            return commands.Count;
        }
        #endregion

        #region Records
        /// <param name="target">The record, or a part of it such as a fill style.</param>
        public static void SetRecordProperty(IggyDocument document, IggyRecord record, object target, string property, object value)
        {
            if (!document.Records.ContainsValue(record))
                throw new InvalidOperationException("Only records of the open movie can be edited, not records of an imported library.");

            var undos = new List<IUndoRedo>();
            Set(undos, target, property, value);
            Commit(document, undos, property);
        }

        /// <summary>A new sprite with one empty frame, placed at (x, y) on the shown timeline when ownerId is set.</summary>
        public static int NewSprite(IggyDocument document, int? ownerId, int frame, float x, float y)
        {
            return AddNewRecord(document, IggySprite.Create((ushort)document.GetFreeId()), ownerId, frame, x, y, "New clip");
        }

        public static int NewEditText(IggyDocument document, int? ownerId, int frame, float x, float y)
        {
            //The game finds the font class in the imported font library, as in every DBXV2 edit text
            if (!document.Imports.Any(import => System.IO.Path.GetFileNameWithoutExtension(import.Path) == DEFAULT_FONT_CLASS))
                throw new InvalidOperationException($"The movie does not import the {DEFAULT_FONT_CLASS} font library, so a new edit text would have no font.");

            var bounds = new IggyRect() { XMin = 0, YMin = 0, XMax = 240, YMax = 30 };
            string html = "<p align=\"left\"><font size=\"20\" color=\"#FFFFFF\" letterSpacing=\"0.00\" kerning=\"1\">Text</font></p>";
            return AddNewRecord(document, IggyEditText.Create((ushort)document.GetFreeId(), DEFAULT_FONT_CLASS, bounds, html), ownerId, frame, x, y, "New edit text");
        }

        /// <summary>
        /// Add a bitmap record for a DDS and put the DDS in the .iggytex (and the .iggyted when the movie has one) under the
        /// same ID. The authored size is the DDS size divided by 1.5, as in vanilla movies: the stage is 1280 x 720 and the game
        /// draws at 1080p, so the bitmap shows at its DDS size in game. Placed like NewSprite.
        /// </summary>
        public static int AddBitmap(IggyDocument document, byte[] dds, int? ownerId, int frame, float x, float y)
        {
            int id = document.GetFreeId();
            var size = GetDdsSize(dds);
            int ordinal = document.Records.Values.Count(record => record.Type == RecordType.Bitmap);
            var undos = new List<IUndoRedo>();

            if (document.Textures == null)
                document.CreateTextures();

            List<IggyTextureEntry> entries = document.Textures.Entries;
            int index = entries.Count(entry => entry.TextureId < id);
            Insert(undos, entries, index, new IggyTextureEntry() { TextureId = (ushort)id, Data = dds });

            //An .iggyted entry with a source ID uses the .iggytex texture with that ID
            if (document.Ted != null)
            {
                List<IggyTextureEntry> tedEntries = document.Ted.Entries;
                Insert(undos, tedEntries, tedEntries.Count(entry => entry.TextureId < id), new IggyTextureEntry() { TextureId = (ushort)id, SourceId = (ushort)id });
            }

            document.ChangedTextures.Add(id);
            var bitmap = IggyBitmap.Create((ushort)id, ToAuthored(size.Width), ToAuthored(size.Height), SwfBitmapTag.DefineBitsLossless2, ordinal);
            return AddNewRecord(document, bitmap, ownerId, frame, x, y, "Add bitmap", undos);
        }

        /// <summary>Replace the texture of a bitmap. With an .iggyted the entry gets its own data, so other entries keep theirs.</summary>
        public static void ReplaceBitmap(IggyDocument document, int bitmapId, byte[] dds)
        {
            GetDdsSize(dds);
            var undos = new List<IUndoRedo>();
            IggyTextureEntry entry = (document.Ted ?? document.Textures)?.Entries.FirstOrDefault(texture => texture.TextureId == bitmapId);

            if (entry == null)
                throw new InvalidOperationException($"Bitmap {bitmapId} has no texture entry to replace.");

            if (document.Ted != null)
                Set(undos, entry, nameof(IggyTextureEntry.SourceId), IggyDocument.TED_OWN_DATA);

            Set(undos, entry, nameof(IggyTextureEntry.Data), dds);
            document.ChangedTextures.Add(bitmapId);
            Commit(document, undos, "Replace bitmap");
        }

        public static void ImportFont(IggyDocument document, IggyFont font, IggyFontImport import)
        {
            if (!document.Records.ContainsValue(font))
                throw new InvalidOperationException("Only fonts of the open movie can be edited. Open the font library (data/system/iggy/sysfont01_ab.iggy) first.");

            var undos = new List<IUndoRedo>();
            Set(undos, font, nameof(IggyFont.Glyphs), import.Glyphs);
            Set(undos, font, nameof(IggyFont.Codes), import.Codes);
            Set(undos, font, nameof(IggyFont.Advances), import.Advances);
            Set(undos, font, nameof(IggyFont.Kerning), import.Kerning);
            Set(undos, font, nameof(IggyFont.Ascent), import.Ascent);
            Set(undos, font, nameof(IggyFont.Descent), import.Descent);
            Set(undos, font, nameof(IggyFont.Leading), import.Leading);
            Set(undos, font, nameof(IggyFont.Bounds), import.Bounds);
            Commit(document, undos, "Import TTF");
        }

        /// <summary>A copy of a record under a free ID, not placed. A bitmap copy gets copies of its texture entries.</summary>
        public static int DuplicateRecord(IggyDocument document, int characterId)
        {
            IggyRecord record = GetOwnRecord(document, characterId);

            //Edit texts and the game find a font by its name, so a second font with the same name is never used
            if (record is IggyFont)
                throw new InvalidOperationException("Fonts are found by name, so a copy of a font would never be used.");

            ushort id = (ushort)document.GetFreeId();
            var undos = new List<IUndoRedo>();

            if (record is IggyBitmap)
            {
                foreach (IggyTextureFile textures in document.TextureFiles)
                {
                    IggyTextureEntry entry = textures.Entries.FirstOrDefault(texture => texture.TextureId == characterId);

                    if (entry != null)
                    {
                        ushort sourceId = entry.SourceId == characterId ? id : entry.SourceId;
                        Insert(undos, textures.Entries, textures.Entries.Count(texture => texture.TextureId < id), new IggyTextureEntry() { TextureId = id, SourceId = sourceId, Data = entry.Data });
                    }
                }

                document.ChangedTextures.Add(id);
            }

            return AddNewRecord(document, Xv2CoreLib.Iggy.Deserializer.CopyRecord(record, id), null, 0, 0, 0, "Duplicate record", undos);
        }

        /// <summary>Delete a record that nothing uses. A bitmap loses its texture entries too.</summary>
        public static void DeleteRecord(IggyDocument document, int characterId)
        {
            IggyRecord record = GetOwnRecord(document, characterId);
            List<string> uses = FindUses(document, record);

            if (uses.Count > 0)
                throw new InvalidOperationException($"Record {characterId} is still used by: {string.Join(", ", uses.Take(8))}{(uses.Count > 8 ? $" and {uses.Count - 8} more" : "")}.");

            var undos = new List<IUndoRedo>();

            if (record is IggyBitmap)
            {
                foreach (IggyTextureFile textures in document.TextureFiles)
                {
                    IggyTextureEntry entry = textures.Entries.FirstOrDefault(texture => texture.TextureId == characterId);

                    if (entry != null)
                        Remove(undos, textures.Entries, entry);
                }

                document.ChangedTextures.Add(characterId);
            }

            document.RemoveRecord(record);
            undos.Add(new UndoActionDelegate(document, nameof(IggyDocument.AddRecord), nameof(IggyDocument.RemoveRecord), false, "Delete record", new object[] { record }));
            Commit(document, undos, "Delete record");
        }

        private static List<string> FindUses(IggyDocument document, IggyRecord record)
        {
            int characterId = record.CharacterId;
            var uses = new List<string>();

            if (document.RootTimeline.OfType<IggyPlace>().Any(place => place.Character == characterId))
                uses.Add("the main timeline");

            foreach (var export in document.Exports.Where(export => export.CharacterId == characterId))
                uses.Add($"export {export.Name}");

            if (document.Ted != null)
                uses.AddRange(document.Ted.Entries.Where(entry => entry.SourceId == characterId && entry.TextureId != characterId).Select(entry => $".iggyted texture {entry.TextureId}"));

            //An edit text names its font by ID in a plain field, so the writer does not list it as a reference
            bool isFont = record is IggyFont;
            uses.AddRange(document.Records.Values.Where(other => other.CharacterId != characterId &&
                (Xv2CoreLib.Iggy.Deserializer.GetReferencedIds(other).Contains(characterId) || (isFont && other is IggyEditText text && text.FontId == characterId)))
                .Select(other => $"{RecordInfo.GetTypeName(other)} {other.CharacterId}"));

            return uses;
        }

        private static IggyRecord GetOwnRecord(IggyDocument document, int characterId)
        {
            if (!document.Records.TryGetValue(characterId, out IggyRecord record))
                throw new InvalidOperationException($"Record {characterId} is not a record of the open movie.");

            return record;
        }

        private static int AddNewRecord(IggyDocument document, IggyRecord record, int? ownerId, int frame, float x, float y, string message, List<IUndoRedo> undos = null)
        {
            undos ??= new List<IUndoRedo>();
            AddRecord(undos, document, record, message);

            if (ownerId.HasValue)
                AddPlacement(document, ownerId.Value, frame, record.CharacterId, x, y, undos);

            Commit(document, undos, message);
            return record.CharacterId;
        }

        /// <summary>
        /// A DDS or PNG file as a DDS the game can load. A DDS the game loads (IggyTextureFile.IsGameReadyDds) is kept byte for byte, BC7 included.
        /// Anything else is written through TextureHelper as the EEPK Organiser texture editor saves: one level, a standard header,
        /// DXT5 when both sides are multiples of 4, else uncompressed 32-bit.
        /// </summary>
        public static byte[] ReadAsDds(string path)
        {
            byte[] bytes = System.IO.File.ReadAllBytes(path);

            if (IggyTextureFile.IsGameReadyDds(bytes))
                return bytes;

            var image = TextureHelper.GetWpfBitmap(bytes, out _);

            if (image == null)
                throw new InvalidOperationException($"{System.IO.Path.GetFileName(path)} is not a texture.");

            bool blockSize = image.PixelWidth % 4 == 0 && image.PixelHeight % 4 == 0;
            return TextureHelper.SaveToBytes(image, blockSize ? ImageEngineFormat.DDS_DXT5 : ImageEngineFormat.DDS_ARGB);
        }

        private static ushort ToAuthored(ushort ddsSize) => (ushort)Math.Max(1, Math.Round(ddsSize / 1.5));

        private static (ushort Width, ushort Height) GetDdsSize(byte[] dds)
        {
            var header = IggyTextureFile.ReadDdsHeader(dds) ?? throw new InvalidOperationException("The texture is not a DDS file.");
            int width = header.Width, height = header.Height;

            if (width <= 0 || height <= 0 || width > short.MaxValue || height > short.MaxValue)
                throw new InvalidOperationException($"The DDS size {width} x {height} does not fit a bitmap record.");

            return ((ushort)width, (ushort)height);
        }
        #endregion

        private static void Set(List<IUndoRedo> undos, object target, string property, object value)
        {
            var info = target.GetType().GetProperty(property);
            object old = info.GetValue(target);
            info.SetValue(target, value);
            undos.Add(new UndoableProperty<object>(property, target, old, value));
        }

        private static void SetFlag(List<IUndoRedo> undos, IggyPlace place, byte flag, bool on)
        {
            Set(undos, place, nameof(IggyPlace.Flags), (byte)(on ? place.Flags | flag : place.Flags & ~flag));
        }

        private static void Insert<T>(List<IUndoRedo> undos, List<T> list, int index, T item)
        {
            list.Insert(index, item);
            undos.Add(new UndoableListInsert<T>(list, index, item));
        }

        private static void Remove<T>(List<IUndoRedo> undos, List<T> list, T item)
        {
            int index = list.IndexOf(item);
            list.RemoveAt(index);
            undos.Add(new UndoableListRemove<T>(list, item, index));
        }

        private static void AddRecord(List<IUndoRedo> undos, IggyDocument document, IggyRecord record, string message)
        {
            document.AddRecord(record);
            undos.Add(new UndoActionDelegate(document, nameof(IggyDocument.RemoveRecord), nameof(IggyDocument.AddRecord), false, message, new object[] { record }));
        }

        private static void SetAbc(List<IUndoRedo> undos, IggyDocument document, Abc abc)
        {
            Set(undos, document, nameof(IggyDocument.Abc), abc);
            document.AbcChanged = true;
        }

        public static void SetAbc(IggyDocument document, Abc abc, string message)
        {
            var undos = new List<IUndoRedo>();
            SetAbc(undos, document, abc);
            Commit(document, undos, message);
        }

        private static void Commit(IggyDocument document, List<IUndoRedo> undos, string message)
        {
            UndoManager.Instance.AddCompositeUndo(undos, message);
            document.RaiseChanged();
        }
    }
}
