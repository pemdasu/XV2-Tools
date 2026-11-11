using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xv2CoreLib.ABC;
using Xv2CoreLib.BCS;
using YAXLib;

namespace Xv2CoreLib.Iggy
{
    public class Parser
    {
        byte[] rawBytes;
        public IggyFile iggyFile { get; private set; } = new IggyFile();

        public Parser(string location, bool writeXml)
        {
            rawBytes = File.ReadAllBytes(location);
            Parse();

            if (writeXml)
                WriteXml(iggyFile, location + ".xml");
        }

        public Parser(byte[] bytes)
        {
            rawBytes = bytes;
            Parse();
        }

        private void Parse()
        {
            iggyFile.FontLibrary = !IggyFile.IsIggy(rawBytes);
            rawBytes = DecryptFontLibrary(rawBytes);

            if (rawBytes.Length < IggyFile.HEADER_SIZE || !IggyFile.IsIggy(rawBytes))
                throw new InvalidDataException("Iggy.Parser.Parse: not an .iggy file (signature not found, also after font library decryption).");

            iggyFile.Version = BitConverter.ToUInt32(rawBytes, 4);
            iggyFile.Platform = rawBytes.GetRange(8, 4);
            iggyFile.SwfVersion = BitConverter.ToUInt32(rawBytes, 12);
            iggyFile.HeaderReserved = rawBytes.GetRange(16, 12);

            //Fails on a platform with no layout
            _ = iggyFile.Layout;

            int count = BitConverter.ToInt32(rawBytes, 28);

            for (int i = 0; i < count; i++)
            {
                int entry = IggyFile.HEADER_SIZE + IggyFile.SECTION_ENTRY_SIZE * i;
                int size = BitConverter.ToInt32(rawBytes, entry + 4);
                int allocSize = BitConverter.ToInt32(rawBytes, entry + 8);
                int offset = BitConverter.ToInt32(rawBytes, entry + 12);

                if (allocSize != size)
                    throw new InvalidDataException($"Iggy.Parser.Parse: section {i} allocation size 0x{allocSize:X} is not its size 0x{size:X}.");

                if (offset < 0 || size < 0 || offset + size > rawBytes.Length)
                    throw new InvalidDataException($"Iggy.Parser.Parse: section {i} lies outside the file.");

                iggyFile.Sections.Add(new IggySection()
                {
                    Kind = rawBytes[entry],
                    Flags = rawBytes[entry + 1],
                    Target = rawBytes[entry + 2],
                    Extra = rawBytes[entry + 3],
                    Data = rawBytes.GetRange(offset, size)
                });
            }
        }

        #region FontLibrary
        //Key and IV that DBXV2 v1.26.1 uses to decrypt font libraries, as little-endian u32 words.
        private static readonly uint[] FontLibraryKey = { 0x7AB4AF6C, 0x4B4CB32F, 0xE7643FBC, 0x19EB45ED, 0x710DEE0E, 0xF54B4786, 0x2C4C4FA9, 0x8E69D9AB };
        private static readonly uint[] FontLibraryIv = { 0xCF8892F5, 0x014A947F, 0x41C693A2, 0xF2E0818B };

        public static byte[] DecryptFontLibrary(byte[] bytes) => IggyFile.IsIggy(bytes) ? bytes : CryptFontLibrary(bytes);

        /// <summary>
        /// The font libraries data\system\iggy\sysfont01_ab*.iggy and sysfont03*.iggy are AES-256-CTR encrypted in the CPK
        /// (big-endian 128-bit counter). The same call encrypts and decrypts. IggyFile.Load and SaveToBytes already decrypt
        /// and encrypt, so use it only for raw bytes that do not go through IggyFile.
        /// </summary>
        public static byte[] CryptFontLibrary(byte[] bytes)
        {
            byte[] counter = BitConverter_Ex.GetBytes(FontLibraryIv);
            byte[] result = new byte[bytes.Length];
            byte[] stream = new byte[16];

            using (var aes = System.Security.Cryptography.Aes.Create())
            {
                aes.Key = BitConverter_Ex.GetBytes(FontLibraryKey);
                aes.Mode = System.Security.Cryptography.CipherMode.ECB;
                aes.Padding = System.Security.Cryptography.PaddingMode.None;

                using (var encryptor = aes.CreateEncryptor())
                {
                    for (int at = 0; at < bytes.Length; at += 16)
                    {
                        encryptor.TransformBlock(counter, 0, 16, stream, 0);

                        for (int i = 0; i < 16 && at + i < bytes.Length; i++)
                            result[at + i] = (byte)(bytes[at + i] ^ stream[i]);

                        for (int i = 15; i >= 0; i--)
                        {
                            counter[i]++;

                            if (counter[i] != 0)
                                break;
                        }
                    }
                }
            }

            return result;
        }
        #endregion

        #region Fixups
        private static readonly Dictionary<FixupField, int> ArrayWidths = new Dictionary<FixupField, int>()
        {
            { FixupField.Swap16, 2 }, { FixupField.Swap32, 4 }, { FixupField.Swap64, 8 }
        };

        /// <summary>Section offset -> field type for every field the stream patches.</summary>
        internal static SortedDictionary<int, FixupField> ReadFixups(byte[] stream, int pointerSize)
        {
            int position = 1;
            var descriptors = ReadDescriptorTable(stream, ref position);
            var fixups = new SortedDictionary<int, FixupField>();
            int cursor = 0;

            while (position < stream.Length)
            {
                byte op = stream[position++];

                switch (op)
                {
                    case < 0x80:
                        cursor = Apply(descriptors[op], fixups, cursor);
                        break;
                    case < 0xC0:
                        FixupDescriptor descriptor = descriptors[stream[position++]];

                        for (int i = 0; i < op - 0x7F; i++)
                            cursor = Apply(descriptor, fixups, cursor);
                        break;
                    case < 0xD0:
                        cursor += (op - 0xBF) * 2;
                        break;
                    case < 0xE0:
                        var fieldType = (FixupField)(op & 0xF);
                        int count = stream[position++] + 1;

                        int width = fieldType == FixupField.Pointer ? pointerSize : ArrayWidths.TryGetValue(fieldType, out int size) ? size :
                            throw new InvalidDataException($"Iggy.Parser.ReadFixups: bad array op 0x{op:X2}.");

                        for (int i = 0; i < count; i++)
                        {
                            fixups[cursor] = fieldType;
                            cursor += width;
                        }
                        break;
                    case 0xFC:
                        position++;
                        break;
                    case 0xFD:
                        cursor = Apply(ReadDescriptor(stream, ref position), fixups, cursor);
                        break;
                    case 0xFE:
                        cursor += stream[position++] + 1;
                        break;
                    case 0xFF:
                        cursor += BitConverter.ToInt32(stream, position);
                        position += 4;
                        break;
                    default:
                        throw new InvalidDataException($"Iggy.Parser.ReadFixups: bad op 0x{op:X2} at 0x{position - 1:X}.");
                }
            }

            return fixups;
        }

        private static int Apply(FixupDescriptor descriptor, SortedDictionary<int, FixupField> fixups, int cursor)
        {
            foreach (var field in descriptor.Fields)
                fixups[cursor + field.Key] = field.Value;

            return cursor + descriptor.Size;
        }

        private static FixupDescriptor ReadDescriptor(byte[] stream, ref int position)
        {
            var descriptor = new FixupDescriptor() { Size = stream[position] };
            int count = stream[position + 1];

            for (int i = 0; i < count; i++)
            {
                descriptor.Fields.Add(new KeyValuePair<int, FixupField>(stream[position + 2 + 2 * i], (FixupField)stream[position + 3 + 2 * i]));
            }

            position += 2 + 2 * count;
            return descriptor;
        }

        internal static List<FixupDescriptor> ReadDescriptorTable(byte[] stream)
        {
            int position = 1;
            return ReadDescriptorTable(stream, ref position);
        }

        private static List<FixupDescriptor> ReadDescriptorTable(byte[] stream, ref int position)
        {
            var table = new List<FixupDescriptor>();

            for (int i = 0; i < stream[0]; i++)
                table.Add(ReadDescriptor(stream, ref position));

            return table;
        }
        #endregion

        #region Movie
        private const int MAX_ABC_PADDING = 0x40;

        /// <summary>Read the parts from an open movie, with its edits. File gives the file header and the fixup descriptor table.</summary>
        internal static IggyMovieParts ReadMovie(IggyFile file, IggyMovie movie)
        {
            if (file.Sections.Count(section => section.Kind != IggySection.KIND_FIXUPS) != 1 || file.MovieSection().Kind != IggySection.KIND_MOVIE ||
                file.Sections.Any(section => section.Flags != 0 || section.Extra != 0 || (section.Kind == IggySection.KIND_FIXUPS && section.Target != 0)))
                throw new InvalidDataException("Iggy.Parser.ReadMovie: only files with one movie section and its fixup streams are supported, as in all vanilla files.");

            byte[] data = movie.Data;
            IggyLayout layout = movie.Layout;
            int HeaderField(int field) => layout.Offset(IggyStruct.MovieHeader, field);
            int Field(IggyStruct kind, int at, int field) => at + layout.Offset(kind, field);
            int ReadTarget(int slot) => ReadPointerTarget(layout, data, slot);

            var parts = new IggyMovieParts()
            {
                Version = file.Version,
                Layout = layout,
                SwfVersion = file.SwfVersion,
                HeaderReserved = file.HeaderReserved,
                FontLibrary = file.FontLibrary,
                Header = movie.ReadHeader(),
                FixupDescriptors = ReadDescriptorTable(file.FixupSections(0)[0].Data)
            };

            parts.DictionarySize = movie.GetDictionary().Length;
            parts.Records = movie.ReadRecords();
            parts.RootTimeline = movie.ReadRootTimeline();

            int scenes = ReadTarget(HeaderField(IggyMovie.HEADER_SCENES));
            int sceneSize = layout.Size(IggyStruct.Scene);

            for (int i = 0; i < BitConverter.ToInt32(data, HeaderField(IggyMovie.HEADER_SCENE_COUNT)); i++)
            {
                int entry = scenes + sceneSize * i;
                parts.Scenes.Add((data.ReadStringUTF16(ReadTarget(entry)), layout.ReadWord(data, Field(IggyStruct.Scene, entry, 8))));
            }

            int headerString = ReadTarget(HeaderField(IggyMovie.HEADER_STRING));
            parts.HeaderString = data.GetRange(headerString, Array.IndexOf(data, (byte)0, headerString) - headerString);
            var names = movie.GetExports();

            for (int i = 0; i < names.Count; i++)
            {
                int entry = ReadTarget(HeaderField(IggyMovie.HEADER_EXPORTS)) + layout.Size(IggyStruct.Export) * i;

                if (layout.ReadWord(data, entry) != 0)
                    throw new InvalidDataException($"Iggy.Parser.ReadMovie: export {names[i].Name} has a value at +0x00. It is 0 in all vanilla files.");

                //+0x14 is padding in 64-bit files, so a 32-bit file has no Unknown14
                byte[] raw = layout.ToCanonical(IggyStruct.Export, data, entry, IggyLayout.Bits64.Size(IggyStruct.Export));
                parts.Exports.Add(new IggyExport() { Name = names[i].Name, CharacterId = names[i].CharacterId, Unknown14 = BitConverter.ToUInt32(raw, 0x14) });
            }
            parts.Abc = movie.GetAbc();
            int? abc = layout.ReadPointer(data, HeaderField(IggyMovie.HEADER_ABC));

            if (abc.HasValue && layout.ReadPointer(data, abc.Value).HasValue)
                throw new InvalidDataException("Iggy.Parser.ReadMovie: the movie has more than one ABC block. No vanilla file has.");

            if (layout.ReadPointer(data, HeaderField(IggyMovie.HEADER_NULL_SLOT_90)).HasValue || layout.ReadPointer(data, HeaderField(IggyMovie.HEADER_NULL_SLOT_78)).HasValue)
                throw new InvalidDataException("Iggy.Parser.ReadMovie: header pointers +0x78 and +0x90 must be null, as in all vanilla files.");

            foreach (var import in movie.GetImports())
            {
                if (import.SymbolCount != 0)
                    throw new InvalidDataException($"Iggy.Parser.ReadMovie: import {import.Path} has symbols. No vanilla file has.");

                parts.Imports.Add(import.Path);
            }

            int? importFixups = layout.ReadPointer(data, HeaderField(IggyMovie.HEADER_IMPORT_FIXUPS));

            if (importFixups.HasValue && BitConverter.ToInt32(data, Field(IggyStruct.ImportFixups, importFixups.Value, 8)) != 0)
                throw new InvalidDataException("Iggy.Parser.ReadMovie: the import fixup table is not empty. No vanilla file has one.");

            if (importFixups.HasValue != (parts.Imports.Count > 0))
                throw new InvalidDataException("Iggy.Parser.ReadMovie: a movie has an import fixup table exactly when it has imports, as in all vanilla files.");

            if (abc.HasValue)
            {
                int abcEnd = abc.Value + layout.Size(IggyStruct.AbcBlock) + parts.Abc.Length;
                int next = layout.ReadPointer(data, HeaderField(IggyMovie.HEADER_IMPORTS)) ?? data.Length - layout.Size(IggyStruct.ImportFixups);

                if (next < abcEnd || next - abcEnd >= MAX_ABC_PADDING)
                    throw new InvalidDataException("Iggy.Parser.ReadMovie: the imports or the import fixup table do not follow the ABC padding, as in all vanilla files.");

                parts.AbcPadding = data.GetRange(abcEnd, next - abcEnd);
            }

            return parts;
        }

        private static int ReadPointerTarget(IggyLayout layout, byte[] data, int slot)
        {
            int? target = layout.ReadPointer(data, slot);

            if (!target.HasValue || target < 0 || target > data.Length)
                throw new InvalidDataException($"Iggy.Parser.ReadMovie: pointer at 0x{slot:X} must point inside the section.");

            return target.Value;
        }
        #endregion

        #region Records
        internal static IggyRecord ReadRecord(RecordReader reader)
        {
            switch ((RecordType)reader.Data[reader.Start])
            {
                case RecordType.Shape:
                case RecordType.MorphShape:
                    return ReadShape(reader);
                case RecordType.Sprite:
                    return ReadSprite(reader);
                case RecordType.Bitmap:
                    return new IggyBitmap() { Raw = reader.Struct(IggyStruct.Bitmap, reader.Start) };
                case RecordType.EditText:
                    return ReadEditText(reader);
                case RecordType.Font:
                    return ReadFont(reader);
                default:
                    throw new InvalidDataException($"IggyRecord: unknown record type {reader.Data[reader.Start]} at 0x{reader.Start:X}.");
            }
        }

        private static IggyEditText ReadEditText(RecordReader reader)
        {
            int Field(int offset) => reader.Field(IggyStruct.EditText, reader.Start, offset);

            return new IggyEditText()
            {
                Raw = reader.Struct(IggyStruct.EditText, reader.Start),
                FontClass = reader.String(Field(0x38)),
                VariableName = reader.String(Field(0x58)),
                Text = reader.String(Field(0x60))
            };
        }

        private static IggyFont ReadFont(RecordReader reader)
        {
            int Field(int offset) => reader.Field(IggyStruct.Font, reader.Start, offset);

            var font = new IggyFont() { Raw = reader.Struct(IggyStruct.Font, reader.Start), Name = reader.String(Field(0x80)) };

            int? kerning = reader.Pointer(Field(0x60));

            int kerningCount = BitConverter.ToInt32(font.Raw, 0x48);

            if (kerningCount < 0 || (kerningCount > 0 && !kerning.HasValue))
                throw new InvalidDataException($"IggyFont: font {font.CharacterId} has {kerningCount} kerning pairs but no valid kerning table.");

            byte[] pairs = kerningCount > 0 ? reader.Bytes(kerning.Value, IggyKerning.SIZE * kerningCount) : new byte[0];

            for (int i = 0; i < kerningCount; i++)
                font.Kerning.Add(IggyKerning.Read(pairs, IggyKerning.SIZE * i));

            int? glyphs = reader.Pointer(Field(0x30));
            int? codes = reader.Pointer(Field(0x38));
            int? advances = reader.Pointer(Field(0x40));
            int glyphSize = reader.Layout.Size(IggyStruct.ShapeContainer);

            for (int i = 0; i < font.GlyphCount; i++)
            {
                font.Glyphs.Add(ReadGlyph(reader, glyphs.Value + glyphSize * i));
                font.Codes.Add(BitConverter.ToUInt16(reader.Data, codes.Value + 2 * i));
                font.Advances.Add(BitConverter.ToSingle(reader.Data, advances.Value + 4 * i));
            }

            return font;
        }

        private static IggyShape ReadShape(RecordReader reader)
        {
            IggyStruct kind = reader.Data[reader.Start] == (byte)RecordType.MorphShape ? IggyStruct.MorphShape : IggyStruct.Shape;
            int Field(int offset) => reader.Field(kind, reader.Start, offset);

            var shape = new IggyShape() { Raw = reader.Struct(kind, reader.Start) };
            shape.SubShapes = ReadSubShapes(reader, reader.Pointer(Field(0x48)), BitConverter.ToInt16(shape.Raw, 0x38));

            if (kind == IggyStruct.MorphShape)
                shape.EndSubShapes = ReadSubShapes(reader, reader.Pointer(Field(0x58)), BitConverter.ToInt16(shape.Raw, 0x50));

            return shape;
        }

        private static IggyGlyph ReadGlyph(RecordReader reader, int at)
        {
            var glyph = new IggyGlyph() { Raw = reader.Struct(IggyStruct.ShapeContainer, at) };
            glyph.SubShapes = ReadSubShapes(reader, reader.Pointer(reader.Field(IggyStruct.ShapeContainer, at, 0x18)), BitConverter.ToInt16(glyph.Raw, 8));
            return glyph;
        }

        private static List<IggySubShape> ReadSubShapes(RecordReader reader, int? array, int count)
        {
            var result = new List<IggySubShape>();

            for (int i = 0; i < count; i++)
                result.Add(ReadSubShape(reader, array.Value + reader.Layout.Size(IggyStruct.SubShape) * i));

            return result;
        }

        private static IggySubShape ReadSubShape(RecordReader reader, int at)
        {
            int Field(int offset) => reader.Field(IggyStruct.SubShape, at, offset);

            var sub = new IggySubShape() { Raw = reader.Struct(IggyStruct.SubShape, at) };
            int? vertices = reader.Pointer(Field(0x10));
            int? fills = reader.Pointer(Field(0x20));
            int? lines = reader.Pointer(Field(0x28));
            int? bounds = reader.Pointer(Field(0x30));

            for (int i = 0; i < BitConverter.ToInt32(sub.Raw, 0x18); i++)
                sub.Vertices.Add(IggyVertex.Read(reader.Bytes(vertices.Value + IggyVertex.SIZE * i, IggyVertex.SIZE)));

            if (fills.HasValue)
            {
                sub.Fills = ReadStyles(reader, fills.Value, IggyStruct.FillStyle, out uint pad);
                sub.FillListPad = pad;
            }

            if (lines.HasValue)
            {
                sub.Lines = ReadStyles(reader, lines.Value, IggyStruct.LineStyle, out uint pad).Cast<IggyLineStyle>().ToList();
                sub.LineListPad = pad;
            }

            if (bounds.HasValue)
            {
                sub.FillBounds = new List<IggyRect>();

                for (int i = 0; i < (sub.Fills?.Count ?? 0); i++)
                    sub.FillBounds.Add(IggyRect.Read(reader.Bytes(bounds.Value + 16 * i, 16), 0));
            }

            return sub;
        }

        private static List<IggyFillStyle> ReadStyles(RecordReader reader, int list, IggyStruct kind, out uint pad)
        {
            byte[] head = reader.Struct(IggyStruct.StyleListHead, list);
            int first = list + reader.Layout.Size(IggyStruct.StyleListHead);
            pad = BitConverter.ToUInt32(head, 4);

            return Enumerable.Range(0, BitConverter.ToInt32(head, 0))
                .Select(i => ReadFillStyle(reader, first + reader.Layout.Size(kind) * i, kind)).ToList();
        }

        private static IggyFillStyle ReadFillStyle(RecordReader reader, int at, IggyStruct kind)
        {
            IggyFillStyle style = kind == IggyStruct.LineStyle ? new IggyLineStyle() : new IggyFillStyle();
            style.Raw = reader.Struct(kind, at);
            int slot = reader.Field(kind, at, 0x40);

            switch (style.Type)
            {
                case IggyFillType.Solid:
                    if (reader.Pointer(slot).HasValue)
                        throw new InvalidDataException($"IggyFillStyle: solid fill at 0x{at:X} has a pointer.");
                    break;
                case IggyFillType.LinearGradient:
                case IggyFillType.RadialGradient:
                case IggyFillType.FocalGradient:
                    style.Gradient = reader.Shared(reader.Pointer(slot).Value, gradient => new IggyGradient()
                    {
                        Raw = reader.Bytes(gradient, IggyGradient.HEAD_SIZE + IggyGradient.STOP_SIZE * reader.Data[gradient + 2] + IggyGradient.TAIL_SIZE)
                    });
                    break;
                case IggyFillType.RepeatingBitmap:
                case IggyFillType.ClippedBitmap:
                case IggyFillType.RepeatingBitmapNoSmoothing:
                case IggyFillType.ClippedBitmapNoSmoothing:
                    style.BitmapId = reader.Reference(slot);
                    break;
                default:
                    throw new InvalidDataException($"IggyFillStyle: unknown fill type 0x{(byte)style.Type:X2} at 0x{at:X}.");
            }

            return style;
        }

        private static IggySprite ReadSprite(RecordReader reader)
        {
            int Field(int offset) => reader.Field(IggyStruct.Sprite, reader.Start, offset);

            int? grid = reader.Pointer(Field(0x20));
            var sprite = new IggySprite() { Raw = reader.Struct(IggyStruct.Sprite, reader.Start), Commands = ReadTimeline(reader, reader.Pointer(Field(0x38))) };

            if (grid.HasValue)
                sprite.ScalingGrid = IggyRect.Read(reader.Bytes(grid.Value, 16), 0);

            return sprite;
        }

        internal static List<IggyTimelineCommand> ReadTimeline(RecordReader reader, int? first)
        {
            var result = new List<IggyTimelineCommand>();

            for (int? node = first; node.HasValue; node = reader.Pointer(node.Value))
                result.Add(ReadCommand(reader, node.Value));

            return result;
        }

        private static IggyTimelineCommand ReadCommand(RecordReader reader, int at)
        {
            //The op follows the next pointer
            byte op = reader.Data[at + reader.Layout.PointerSize];

            switch (op)
            {
                case IggyShowFrame.OP:
                    return new IggyShowFrame() { Raw = reader.Struct(IggyStruct.ShowFrame, at) };
                case IggyPlace.OP:
                    return ReadPlace(reader, at);
                case IggyRemove.OP:
                    if (reader.Pointer(reader.Field(IggyStruct.Remove, at, 0x10)).HasValue)
                        throw new InvalidDataException($"IggyRemove: remove at 0x{at:X} names a character. No vanilla file does.");

                    return new IggyRemove() { Raw = reader.Struct(IggyStruct.Remove, at) };
                case IggyFrameLabel.OP:
                    return new IggyFrameLabel() { Raw = reader.Struct(IggyStruct.FrameLabel, at), Name = reader.String(reader.Field(IggyStruct.FrameLabel, at, 0x10)) };
                default:
                    throw new InvalidDataException($"IggyTimeline: unsupported command {op} at 0x{at:X}.");
            }
        }

        private static IggyPlace ReadPlace(RecordReader reader, int at)
        {
            int Field(int offset) => reader.Field(IggyStruct.Place, at, offset);

            var place = new IggyPlace() { Raw = reader.Struct(IggyStruct.Place, at, 0x40), Character = reader.Reference(Field(0x30)) };
            byte filterCount = place.Raw[0xA];

            if (filterCount != 0 && filterCount != IggyPlace.FILTERS_UNCHANGED)
                place.Filters = reader.Shared(reader.Pointer(Field(0x58)).Value, filters => ReadFilters(reader, filters, filterCount));

            place.Raw = reader.Struct(IggyStruct.Place, at, place.FileSize);

            if (place.LogicalSize > 0x40)
                place.Name = reader.String(Field(0x40));
            if (place.LogicalSize > 0x48)
                place.ColorTransform = ReadColorTransform(reader, reader.Pointer(Field(0x48)));
            if (place.LogicalSize > 0x50)
                place.ClassName = reader.String(Field(0x50));

            place.CheckFlags();
            return place;
        }

        private static IggyColorTransform ReadColorTransform(RecordReader reader, int? at)
        {
            return at.HasValue ? reader.Shared(at.Value, offset => new IggyColorTransform() { Raw = reader.Bytes(offset, IggyColorTransform.SIZE) }) : null;
        }

        private static List<IggyFilter> ReadFilters(RecordReader reader, int at, int count)
        {
            var result = new List<IggyFilter>();
            //Every kind of filter has the same size
            int size = reader.Layout.Size(IggyStruct.Filter);

            for (int i = 0; i < count; i++)
            {
                int filter = at + size * i;
                byte filterId = reader.Data[filter];

                switch (filterId)
                {
                    case IggyFilter.COLOR_MATRIX:
                        var matrix = new IggyFilter() { Raw = reader.Struct(IggyStruct.ColorMatrixFilter, filter) };
                        matrix.ColorMatrix = BitConverter_Ex.ToFloat32Array(reader.Bytes(reader.Pointer(reader.Field(IggyStruct.ColorMatrixFilter, filter, 8)).Value, 80), 0, 20);
                        result.Add(matrix);
                        break;
                    case > 2:
                        throw new InvalidDataException($"IggyFilter: filter type {filterId} at 0x{filter:X} is not supported. Vanilla files use 0, 2 and 6.");
                    default:
                        result.Add(new IggyFilter() { Raw = reader.Struct(IggyStruct.Filter, filter) });
                        break;
                }
            }

            return result;
        }
        #endregion

        #region Xml
        private static readonly BcsFloatSerializer FloatText = new BcsFloatSerializer();

        /// <summary>Write xmlPath (name.iggy.xml) and name.swf next to it.</summary>
        internal static void WriteXml(IggyFile file, string xmlPath)
        {
            IggyMovieParts parts = Parser.ReadMovie(file, new IggyMovie(file));
            string swfName = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(xmlPath)) + ".swf";
            byte[] header = parts.Header;

            //A movie without ActionScript (XV1 TENKAICHI_NAME) has no .swf and no <Abc>
            if (parts.Abc != null)
            {
                IggyRect stage = IggyMovieParts.ReadStage(header);
                Abc.WriteSwf(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(xmlPath)), swfName), parts.Abc, (byte)Math.Min(parts.SwfVersion, byte.MaxValue),
                    (int)(stage.XMax - stage.XMin), (int)(stage.YMax - stage.YMin), BitConverter.ToSingle(header, IggyMovie.HEADER_FRAME_RATE));
            }

            var xml = new IggyXmlFile()
            {
                Version = parts.Layout.Game,
                IggyVersion = parts.Version,
                SwfVersion = parts.SwfVersion,
                FontLibrary = parts.FontLibrary,
                Unknown = GetUnknown(parts.HeaderReserved, new byte[parts.HeaderReserved.Length], null),
                Header = WriteHeader(parts),
                Scenes = parts.Scenes.Select(scene => new IggyXmlScene() { Name = scene.Name, Frame = scene.Frame }).ToList(),
                Exports = parts.Exports.Select(WriteExport).ToList(),
                Imports = parts.Imports.Select(path => new IggyXmlImport() { Path = path }).ToList(),
                Abc = parts.Abc != null ? WriteAbc(parts, swfName) : null,
                RootTimeline = parts.RootTimeline.Select(WriteCommand).ToList(),
                Records = parts.Records.Select(WriteRecord).ToList()
            };

            new YAXSerializer(typeof(IggyXmlFile), YAXSerializationOptions.DontSerializeNullObjects).SerializeToFile(xml, xmlPath);
        }

        private static IggyXmlHeader WriteHeader(IggyMovieParts parts)
        {
            byte[] header = parts.Header;
            byte[] baseline = new byte[header.Length];

            foreach (int slot in IggyMovieParts.HeaderPointers)
                Utils.ReplaceRange(baseline, BitConverter.GetBytes(IggyLayout.NULL_POINTER), slot);

            return new IggyXmlHeader()
            {
                StageXMin = BitConverter.ToInt32(header, IggyMovie.HEADER_STAGE),
                StageYMin = BitConverter.ToInt32(header, IggyMovie.HEADER_STAGE + 4),
                StageXMax = BitConverter.ToInt32(header, IggyMovie.HEADER_STAGE + 8),
                StageYMax = BitConverter.ToInt32(header, IggyMovie.HEADER_STAGE + 12),
                FrameRate = BitConverter.ToSingle(header, IggyMovie.HEADER_FRAME_RATE),
                BackgroundColor = BitConverter.ToUInt32(header, IggyMovie.HEADER_BACKGROUND),
                DictionarySize = parts.DictionarySize,
                HeaderString = parts.HeaderString.Length > 0 ? HexText(parts.HeaderString) : null,
                //The writer sets the pointers and the counts at +0x40, +0x48, +0x4C, +0x50, +0x80 and +0xB0
                Unknown = GetUnknown(header, baseline, IggyMovieParts.HeaderPointers, (0x30, 0x44), (0x48, 0x5C), (0x80, 0x84), (0xB0, 0xB4))
            };
        }

        private static IggyXmlExport WriteExport(IggyExport export)
        {
            byte[] raw = new byte[IggyLayout.Bits64.Size(IggyStruct.Export)];
            Utils.ReplaceRange(raw, BitConverter.GetBytes(export.Unknown14), 0x14);
            return new IggyXmlExport() { Name = export.Name, Character = export.CharacterId, Unknown = GetUnknown(raw, new byte[raw.Length], null) };
        }

        //Zero padding is written as the count past the block alignment, so a new ABC of another size, or another game, still aligns
        private static IggyXmlAbc WriteAbc(IggyMovieParts parts, string swfName)
        {
            int alignment = IggyMovieParts.GetAbcAlignment(parts.Layout, parts.Abc.Length);
            byte[] padding = parts.AbcPadding;
            bool zero = padding.All(value => value == 0) && padding.Length >= alignment;

            return new IggyXmlAbc()
            {
                Swf = swfName,
                ExtraPadding = zero && padding.Length > alignment ? padding.Length - alignment : (int?)null,
                Padding = zero ? null : HexText(padding)
            };
        }

        private static IggyXmlCommand WriteCommand(IggyTimelineCommand command)
        {
            switch (command)
            {
                case IggyShowFrame showFrame:
                    return new IggyXmlShowFrame() { Unknown = GetUnknown(showFrame.Raw, IggyTimelineCommand.Baseline(IggyLayout.Bits64.Size(IggyStruct.ShowFrame), IggyShowFrame.OP), new[] { 0 }) };
                case IggyRemove remove:
                    return new IggyXmlRemove()
                    {
                        Depth = remove.Depth,
                        Unknown = GetUnknown(remove.Raw, IggyTimelineCommand.Baseline(IggyLayout.Bits64.Size(IggyStruct.Remove), IggyRemove.OP), new[] { 0, 0x10 }, (0xA, 0xC))
                    };
                case IggyFrameLabel label:
                    return new IggyXmlFrameLabel()
                    {
                        Name = label.Name,
                        NamedAnchor = label.Raw[9] != 0 ? Flag(label.Raw[9], "FrameLabel NamedAnchor") : (bool?)null,
                        Unknown = GetUnknown(label.Raw, IggyTimelineCommand.Baseline(IggyLayout.Bits64.Size(IggyStruct.FrameLabel), IggyFrameLabel.OP), new[] { 0, 0x10 }, (9, 10))
                    };
                case IggyPlace place:
                    return WritePlace(place);
                default:
                    throw new InvalidDataException($"IggyXml: unknown timeline command {command.GetType().Name}.");
            }
        }

        private static IggyXmlPlace WritePlace(IggyPlace place)
        {
            if (place.Filters != null && place.Filters.Count == 0)
                throw new InvalidDataException("IggyXml: a place with an empty filter list cannot be written.");

            byte flags = place.Flags;
            bool hasMatrix = (flags & IggyPlace.FLAG_MATRIX) != 0;
            bool hasClipDepth = (flags & IggyPlace.FLAG_CLIP_DEPTH) != 0;
            var known = new List<(int Start, int End)>() { (9, 0x10), (0x28, 0x2A), (0x38, 0x3A) };
            var slots = new List<int>() { 0, 0x30 };

            if (hasMatrix)
                known.Add((0x10, 0x28));
            if (hasClipDepth)
                known.Add((0x3A, 0x3C));

            //Slots past LogicalSize are stale exporter bytes, not pointers
            for (int slot = 0x40; slot < place.LogicalSize; slot += 8)
                slots.Add(slot);

            return new IggyXmlPlace()
            {
                Depth = place.Depth,
                Character = place.Character,
                Name = place.Name,
                ClassName = place.ClassName,
                Move = FlagOrNull(flags, IggyPlace.FLAG_MOVE),
                HasImage = FlagOrNull(flags, IggyPlace.FLAG_HAS_IMAGE),
                CacheAsBitmap = FlagOrNull(flags, IggyPlace.FLAG_CACHE_AS_BITMAP),
                Ratio = place.Ratio != 0 ? place.Ratio : (ushort?)null,
                ClipDepth = hasClipDepth ? place.ClipDepth : (ushort?)null,
                Blend = place.BlendMode != IggyPlace.BLEND_UNCHANGED ? (IggyBlendMode)place.BlendMode : (IggyBlendMode?)null,
                KeepFilters = place.Raw[0xA] == IggyPlace.FILTERS_UNCHANGED ? true : (bool?)null,
                Unknown = GetUnknown(place.Raw, IggyPlace.Baseline(place.Raw.Length), slots, known.ToArray()),
                Matrix = hasMatrix ? WriteMatrix(place.Matrix) : null,
                ColorTransform = place.ColorTransform != null ? WriteColorTransform(place.ColorTransform) : null,
                Filters = place.Filters?.Select(WriteFilter).ToList()
            };
        }

        private static IggyXmlColorTransform WriteColorTransform(IggyColorTransform transform)
        {
            byte[] raw = transform.Raw;

            //Flag checks the raw bytes, which the bool properties would hide
            return new IggyXmlColorTransform()
            {
                UseAlpha = Flag(raw[0], "ColorTransform UseAlpha"),
                HasAdd = Flag(raw[1], "ColorTransform HasAdd"),
                HasMultiply = Flag(raw[2], "ColorTransform HasMultiply"),
                MultiplyR = transform.GetMultiply(0),
                MultiplyG = transform.GetMultiply(1),
                MultiplyB = transform.GetMultiply(2),
                MultiplyA = transform.GetMultiply(3),
                AddR = transform.GetAdd(0),
                AddG = transform.GetAdd(1),
                AddB = transform.GetAdd(2),
                AddA = transform.GetAdd(3),
                Unknown = GetUnknown(raw, new byte[IggyColorTransform.SIZE], null, (0, 3), (4, IggyColorTransform.SIZE))
            };
        }

        private static IggyXmlFilter WriteFilter(IggyFilter filter)
        {
            var known = new List<(int Start, int End)>() { (0, 1) };
            var slots = new List<int>();
            var xml = IggyXmlTypes.Create<byte, IggyXmlFilter>(IggyXmlTypes.Filters, filter.FilterId, "filter type");

            switch (xml)
            {
                case IggyXmlShadowFilter shadow:
                    if (shadow is IggyXmlDropShadow dropShadow)
                    {
                        dropShadow.Angle = filter.Angle;
                        dropShadow.Distance = filter.Distance;
                    }

                    shadow.Color = filter.Color;
                    shadow.BlurX = filter.BlurX;
                    shadow.BlurY = filter.BlurY;
                    shadow.Strength = filter.Strength;
                    shadow.Passes = filter.Passes;
                    known.AddRange(new[] { (1, 2), (4, 0x10), (0x10, filter.StrengthOffset + 4) });

                    //Only decoded when no other flag bit is set
                    if ((filter.Flags & ~(IggyFilter.FLAG_INNER | IggyFilter.FLAG_KNOCKOUT)) == 0)
                    {
                        shadow.Inner = FlagOrNull(filter.Flags, IggyFilter.FLAG_INNER);
                        shadow.Knockout = FlagOrNull(filter.Flags, IggyFilter.FLAG_KNOCKOUT);
                        known.Add((2, 3));
                    }
                    break;
                case IggyXmlColorMatrix matrix:
                    matrix.Values = string.Join(", ", filter.ColorMatrix.Select(Float));
                    slots.Add(8);
                    break;
            }

            xml.Unknown = GetUnknown(filter.Raw, new byte[filter.Raw.Length], slots, known.ToArray());
            return xml;
        }

        internal static IggyXmlRecord WriteRecord(IggyRecord record)
        {
            switch (record)
            {
                case IggyShape shape:
                    return WriteShape(shape);
                case IggySprite sprite:
                    return WriteSprite(sprite);
                case IggyBitmap bitmap:
                    return WriteBitmap(bitmap);
                case IggyEditText text:
                    return WriteEditText(text);
                case IggyFont font:
                    return WriteFont(font);
                default:
                    throw new InvalidDataException($"IggyXml: unknown record type {record.Type}.");
            }
        }

        private static IggyXmlSprite WriteSprite(IggySprite sprite)
        {
            return new IggyXmlSprite()
            {
                ID = sprite.CharacterId,
                FrameCount = sprite.FrameCount,
                Unknown = GetUnknown(sprite.Raw, IggySprite.Baseline(), new[] { 0x10, 0x20, 0x38, 0x40 }, (2, 4), (0x28, 0x2C)),
                ScalingGrid = sprite.ScalingGrid.HasValue ? WriteRect(sprite.ScalingGrid.Value) : null,
                Timeline = sprite.Commands.Select(WriteCommand).ToList()
            };
        }

        private static IggyXmlBitmap WriteBitmap(IggyBitmap bitmap)
        {
            return new IggyXmlBitmap()
            {
                ID = bitmap.CharacterId,
                Width = bitmap.Width,
                Height = bitmap.Height,
                Channels = bitmap.Channels,
                SourceTag = bitmap.SourceTag,
                UScale = bitmap.UScale,
                VScale = bitmap.VScale,
                Unknown = GetUnknown(bitmap.Raw, IggyRecord.Baseline(bitmap.Raw.Length, RecordType.Bitmap), new[] { 0x10, 0x48 }, (2, 4), (0x20, 0x26), (0x30, 0x38))
            };
        }

        private static IggyXmlEditText WriteEditText(IggyEditText text)
        {
            return new IggyXmlEditText()
            {
                ID = text.CharacterId,
                Font = text.FontClass,
                FontId = text.FontId,
                FontHeight = text.FontHeight,
                Color = text.ColorRgba,
                Align = (IggyTextAlign)text.Align,
                LeftMargin = text.LeftMargin,
                RightMargin = text.RightMargin,
                Indent = text.Indent,
                Leading = text.Leading,
                MaxLength = text.MaxLength,
                Flags = text.Flags,
                Variable = text.VariableName,
                Text = text.Text,
                Unknown = GetUnknown(text.Raw, IggyRecord.Baseline(text.Raw.Length, RecordType.EditText), new[] { 0x10, 0x38, 0x58, 0x60 }, (2, 4), (0x20, 0x34), (0x40, 0x51)),
                Bounds = WriteRect(text.Bounds)
            };
        }

        private static IggyXmlFont WriteFont(IggyFont font)
        {
            return new IggyXmlFont()
            {
                ID = font.CharacterId,
                Name = font.Name,
                Ascent = font.Ascent,
                Descent = font.Descent,
                Leading = font.Leading,
                Version = font.Version,
                LanguageCode = font.LanguageCode,
                Unknown = GetUnknown(font.Raw, IggyRecord.Baseline(font.Raw.Length, RecordType.Font), new[] { 0x10, 0x30, 0x38, 0x40, 0x60, 0x80 }, (2, 4), (0x20, 0x2A), (0x48, 0x4C)),
                Glyphs = font.Glyphs.Select((glyph, index) => new IggyXmlGlyph()
                {
                    Code = font.Codes[index],
                    Advance = font.Advances[index],
                    HasCurves = Flag(glyph.Raw[0xA], "Glyph HasCurves"),
                    Unknown = GetUnknown(glyph.Raw, new byte[glyph.Raw.Length], new[] { 0x18 }, (8, 0xB)),
                    SubShapes = glyph.SubShapes.Select(WriteSubShape).ToList()
                }).ToList(),
                KerningPairs = font.Kerning.Select(pair => new IggyXmlKerning() { Code1 = pair.Code1, Code2 = pair.Code2, Adjustment = pair.Adjustment }).ToList()
            };
        }

        private static IggyXmlShape WriteShape(IggyShape shape)
        {
            bool morph = shape.Type == RecordType.MorphShape;
            var known = new List<(int Start, int End)>() { (2, 4), (0x20, 0x30), (0x38, 0x3B) };
            var slots = new List<int>() { 0x10, 0x48 };
            IggyXmlShape xml = morph ? new IggyXmlMorphShape() : new IggyXmlShape();

            if (xml is IggyXmlMorphShape morphXml)
            {
                known.AddRange(new[] { (0x50, 0x52), (0x60, 0x80) });
                slots.Add(0x58);
                morphXml.EndBounds = WriteRect(shape.EndBounds);
                morphXml.UnionBounds = WriteRect(shape.UnionBounds);
                morphXml.EndSubShapes = shape.EndSubShapes.Select(WriteSubShape).ToList();
            }

            xml.ID = shape.CharacterId;
            xml.HasCurves = Flag(shape.Raw[0x3A], "Shape HasCurves");
            xml.Unknown = GetUnknown(shape.Raw, IggyRecord.Baseline(shape.Raw.Length, shape.Type), slots, known.ToArray());
            xml.Bounds = WriteRect(shape.Bounds);
            xml.SubShapes = shape.SubShapes.Select(WriteSubShape).ToList();
            return xml;
        }

        private static IggyXmlSubShape WriteSubShape(IggySubShape sub)
        {
            return new IggyXmlSubShape()
            {
                NoLines = sub.NoLines ? true : (bool?)null,
                Unknown = GetUnknown(sub.Raw, new byte[sub.Raw.Length], new[] { 0x10, 0x20, 0x28, 0x30 }, (0, 0x10), (0x18, 0x1C), (0x38, 0x39)),
                FillStylesUnknown = sub.Fills != null ? StyleListPad(sub.FillListPad) : null,
                LineStylesUnknown = sub.Lines != null ? StyleListPad(sub.LineListPad) : null,
                Bounds = WriteRect(sub.Bounds),
                FillStyles = sub.Fills?.Select(WriteFillStyle).ToList(),
                LineStyles = sub.Lines?.Select(WriteLineStyle).ToList(),
                FillBounds = sub.FillBounds?.Select(WriteRect).ToList(),
                Vertices = sub.Vertices.Select(WriteVertex).ToList()
            };
        }

        //The count is +0..+3 of the style list head
        private static string StyleListPad(uint pad) => GetUnknown(BitConverter.GetBytes((ulong)pad << 32), new byte[8], null, (0, 4));

        private static IggyXmlVertex WriteVertex(IggyVertex vertex)
        {
            var xml = IggyXmlTypes.Create<IggyVertexType, IggyXmlVertex>(IggyXmlTypes.Vertices, vertex.Type, "vertex type");
            bool curve = vertex.Type == IggyVertexType.CurveTo;
            byte[] bytes = vertex.ToBytes();

            xml.X = vertex.X;
            xml.Y = vertex.Y;
            //Lines and moves keep stale control points in some vanilla shapes
            xml.ControlX = curve || BitConverter.ToInt32(bytes, 8) != 0 ? vertex.ControlX : (float?)null;
            xml.ControlY = curve || BitConverter.ToInt32(bytes, 12) != 0 ? vertex.ControlY : (float?)null;
            xml.FillStyle0 = vertex.Fill0 != 0 ? vertex.Fill0 : (ushort?)null;
            xml.FillStyle1 = vertex.Fill1 != 0 ? vertex.Fill1 : (ushort?)null;
            xml.LineStyle = vertex.Line != 0 ? vertex.Line : (ushort?)null;
            xml.Unknown = vertex.Unknown11 != 0 ? $"11:{vertex.Unknown11:X2}" : null;
            return xml;
        }

        private static IggyXmlFill WriteFillStyle(IggyFillStyle style)
        {
            var known = new List<(int Start, int End)>();
            IggyXmlFill xml = WriteFill(style, known);
            xml.Unknown = GetUnknown(style.Raw, new byte[style.Raw.Length], new[] { 0x40 }, known.ToArray());
            return xml;
        }

        //The Unknown of a line style covers its fill bytes too
        private static IggyXmlLineStyle WriteLineStyle(IggyLineStyle line)
        {
            var known = new List<(int Start, int End)>() { (0x48, line.Raw.Length) };

            return new IggyXmlLineStyle()
            {
                Width = line.Width,
                //Compared as an int so -0 is kept
                EndWidth = BitConverter.ToInt32(line.Raw, 0x50) != 0 ? line.EndWidth : (float?)null,
                MiterLimit = line.MiterLimit,
                StartCap = line.StartCap,
                Join = line.Join,
                EndCap = line.EndCap,
                Flags = line.Flags,
                Fill = new List<IggyXmlFill>() { WriteFill(line, known) },
                Unknown = GetUnknown(line.Raw, new byte[line.Raw.Length], new[] { 0x40 }, known.ToArray())
            };
        }

        private static IggyXmlFill WriteFill(IggyFillStyle style, List<(int Start, int End)> known)
        {
            var xml = IggyXmlTypes.Create<IggyFillType, IggyXmlFill>(IggyXmlTypes.Fills, style.Type, "fill type");

            bool hasEndMatrix = style.Raw.Skip(0x28).Take(0x18).Any(value => value != 0);
            known.Add((0, 1));

            switch (xml)
            {
                case IggyXmlSolidFill solid:
                    solid.Color = style.ColorRgba;
                    solid.EndColor = style.EndColorRgba != 0 ? style.EndColorRgba : (uint?)null;
                    known.Add((0x10, 0x18));
                    break;
                case IggyXmlGradientFill gradient:
                    gradient.Matrix = WriteMatrix(style.Matrix);
                    gradient.EndMatrix = hasEndMatrix ? WriteMatrix(style.EndMatrix) : null;
                    gradient.Gradient = WriteGradient(style.Gradient);
                    known.Add((0x10, 0x40));
                    break;
                case IggyXmlBitmapFill bitmap:
                    bitmap.Bitmap = style.BitmapId;
                    bitmap.Matrix = WriteMatrix(style.Matrix);
                    bitmap.EndMatrix = hasEndMatrix ? WriteMatrix(style.EndMatrix) : null;
                    known.Add((0x10, 0x40));
                    break;
            }

            return xml;
        }

        private static IggyXmlGradient WriteGradient(IggyGradient gradient)
        {
            return new IggyXmlGradient()
            {
                Spread = gradient.Spread,
                Interpolation = gradient.Interpolation,
                FocalPoint = gradient.FocalPoint,
                EndFocalPoint = gradient.EndFocalPoint,
                Unknown = GetUnknown(gradient.Raw, new byte[gradient.Raw.Length], null, (0, 3), (4, IggyGradient.HEAD_SIZE),
                    (IggyGradient.HEAD_SIZE, IggyGradient.StopOffset(gradient.StopCount))),
                Stops = Enumerable.Range(0, gradient.StopCount).Select(stop =>
                {
                    uint endColor = gradient.GetEndColorRgba(stop);
                    byte endRatio = gradient.GetEndRatio(stop);

                    return new IggyXmlGradientStop()
                    {
                        Ratio = gradient.GetRatio(stop),
                        Color = gradient.GetColorRgba(stop),
                        EndRatio = endRatio != 0 ? endRatio : (byte?)null,
                        EndColor = endColor != 0 ? endColor : (uint?)null
                    };
                }).ToList()
            };
        }

        /// <summary>
        /// "offset:hex" runs (offsets in hex) of the bytes that differ from baseline, outside the known ranges, or null when
        /// there are none. A pointer slot that points somewhere is compared as its baseline value, because the writer links it again.
        /// </summary>
        internal static string GetUnknown(byte[] raw, byte[] baseline, IEnumerable<int> pointerSlots, params (int Start, int End)[] known)
        {
            byte[] compare = (byte[])raw.Clone();
            bool[] skip = new bool[raw.Length];

            foreach (int slot in pointerSlots ?? Enumerable.Empty<int>())
            {
                long value = BitConverter.ToInt64(raw, slot);

                if (value != 0 && value != IggyLayout.NULL_POINTER)
                    Array.Copy(baseline, slot, compare, slot, 8);
            }

            foreach (var range in known)
            {
                for (int i = range.Start; i < range.End && i < skip.Length; i++)
                    skip[i] = true;
            }

            var runs = new List<string>();

            for (int i = 0; i < raw.Length; i++)
            {
                if (skip[i] || compare[i] == baseline[i])
                    continue;

                int end = i + 1;

                //Short equal gaps are kept inside a run
                for (int next = end; next < raw.Length && !skip[next] && next - end < 4; next++)
                {
                    if (compare[next] != baseline[next])
                        end = next + 1;
                }

                runs.Add($"{i:X}:{HexText(compare.GetRange(i, end - i))}");
                i = end - 1;
            }

            return runs.Count > 0 ? string.Join(" ", runs) : null;
        }

        private static IggyXmlMatrix WriteMatrix(IggyMatrix matrix)
        {
            return new IggyXmlMatrix() { A = matrix.A, B = matrix.B, C = matrix.C, D = matrix.D, Tx = matrix.Tx, Ty = matrix.Ty };
        }

        private static IggyXmlRect WriteRect(IggyRect rect)
        {
            return new IggyXmlRect() { XMin = rect.XMin, YMin = rect.YMin, XMax = rect.XMax, YMax = rect.YMax };
        }

        private static string Float(float value) => FloatText.SerializeToValue(value, null);

        internal static string HexText(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "");

        private static bool Flag(byte value, string what)
        {
            if (value > 1)
                throw new InvalidDataException($"IggyXml: {what} is {value}. Only 0 and 1 are known.");

            return value == 1;
        }

        private static bool? FlagOrNull(byte flags, byte flag) => (flags & flag) != 0 ? true : (bool?)null;
        #endregion
    }

    /// <summary>
    /// Reads one record of a movie. Shared targets (strings, color transforms) are read once, so the writer can share them again.
    /// Struct offsets are 64-bit layout offsets. <see cref="Field"/> and <see cref="Struct"/> convert them for the file.
    /// </summary>
    internal class RecordReader
    {
        public byte[] Data { get; }
        public IggyLayout Layout => movie.Layout;
        public int Start { get; }
        public int End { get; }

        private readonly IggyMovie movie;
        private readonly Dictionary<int, int> recordIds;
        private readonly Dictionary<int, object> shared = new Dictionary<int, object>();

        public RecordReader(IggyMovie movie, int start, int end, Dictionary<int, int> recordIds)
        {
            this.movie = movie;
            this.recordIds = recordIds;
            Data = movie.Data;
            Start = start;
            End = end;
        }

        private void CheckRange(int at, int length)
        {
            if (at < Start || length < 0 || at + length > End)
                throw new InvalidDataException($"IggyRecord: data at 0x{at:X} (0x{length:X} bytes) is outside the record at 0x{Start:X}.");
        }

        public byte[] Bytes(int at, int length)
        {
            CheckRange(at, length);
            return Data.GetRange(at, length);
        }

        /// <summary>A struct's bytes in the 64-bit layout, up to canonicalLength (the whole struct by default).</summary>
        public byte[] Struct(IggyStruct kind, int at, int canonicalLength = -1)
        {
            if (canonicalLength < 0)
                canonicalLength = IggyLayout.Bits64.Size(kind);

            CheckRange(at, Layout.Offset(kind, canonicalLength));
            return Layout.ToCanonical(kind, Data, at, canonicalLength);
        }

        public int Field(IggyStruct kind, int at, int offset) => at + Layout.Offset(kind, offset);

        /// <summary>Null for a null pointer (1 with a fixup) and for an absent one (0, no fixup).</summary>
        public int? Pointer(int slot)
        {
            int? target = RawPointer(slot);

            if (target.HasValue)
                CheckRange(target.Value, 0);

            return target;
        }

        /// <summary>Character ID of the record a pointer slot points to, or null.</summary>
        public int? Reference(int slot)
        {
            int? target = RawPointer(slot);

            if (!target.HasValue)
                return null;

            if (!recordIds.TryGetValue(target.Value, out int id))
                throw new InvalidDataException($"IggyRecord: pointer at 0x{slot:X} should point to a record start (0x{target:X}).");

            return id;
        }

        private int? RawPointer(int slot)
        {
            CheckRange(slot, Layout.PointerSize);

            if (!movie.Fixups.TryGetValue(slot, out FixupField field) || field != FixupField.Pointer)
            {
                if (Layout.ReadWord(Data, slot) != 0)
                    throw new InvalidDataException($"IggyRecord: pointer slot 0x{slot:X} has a value but no fixup.");

                return null;
            }

            return Layout.ReadPointer(Data, slot);
        }

        //Strings that several slots point to are returned as the same instance
        public string String(int slot)
        {
            int? at = Pointer(slot);
            return at.HasValue ? Shared(at.Value, ReadString) : null;
        }

        private string ReadString(int at)
        {
            string text = Data.ReadStringUTF16(at) ?? "";
            CheckRange(at, 2 * text.Length + 2);
            return text;
        }

        public T Shared<T>(int at, Func<int, T> read) where T : class
        {
            if (!shared.TryGetValue(at, out object item))
            {
                item = read(at);
                shared[at] = item;
            }

            return (T)item;
        }
    }
}
