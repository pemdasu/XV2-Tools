using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Xv2CoreLib.ABC;
using Xv2CoreLib.BCS;
using YAXLib;

namespace Xv2CoreLib.Iggy
{
    public class Deserializer
    {
        public IggyFile iggyFile { get; private set; }
        public byte[] bytes { get; private set; }

        public Deserializer(string location)
        {
            string saveLocation = string.Format("{0}/{1}", Path.GetDirectoryName(location), Path.GetFileNameWithoutExtension(location));
            iggyFile = ReadXml(location);
            Write();
            File.WriteAllBytes(saveLocation, bytes);
        }

        public Deserializer(IggyFile file)
        {
            iggyFile = file;
            Write();
        }

        //Sections are written back to back after the section table, as in every vanilla file.
        private void Write()
        {
            if (iggyFile.Platform == null || iggyFile.HeaderReserved?.Length != 12)
                throw new InvalidDataException("Iggy.Deserializer.Write: Platform must be set and HeaderReserved must be 12 bytes.");

            //Fails on a platform with no layout
            _ = iggyFile.Layout;

            var output = new List<byte>(IggyFile.HEADER_SIZE + IggyFile.SECTION_ENTRY_SIZE * iggyFile.Sections.Count + iggyFile.Sections.Sum(section => section.Data.Length));
            output.AddRange(BitConverter.GetBytes(IggyFile.SIGNATURE));
            output.AddRange(BitConverter.GetBytes(iggyFile.Version));
            output.AddRange(iggyFile.Platform);
            output.AddRange(BitConverter.GetBytes(iggyFile.SwfVersion));
            output.AddRange(iggyFile.HeaderReserved);
            output.AddRange(BitConverter.GetBytes(iggyFile.Sections.Count));

            int position = IggyFile.HEADER_SIZE + IggyFile.SECTION_ENTRY_SIZE * iggyFile.Sections.Count;

            foreach (IggySection section in iggyFile.Sections)
            {
                output.AddRange(new byte[] { section.Kind, section.Flags, section.Target, section.Extra });
                output.AddRange(BitConverter.GetBytes(section.Data.Length));
                output.AddRange(BitConverter.GetBytes(section.Data.Length));
                output.AddRange(BitConverter.GetBytes(position));
                position += section.Data.Length;
            }

            foreach (IggySection section in iggyFile.Sections)
                output.AddRange(section.Data);

            bytes = iggyFile.FontLibrary ? Parser.CryptFontLibrary(output.ToArray()) : output.ToArray();
        }

        #region Fixups
        //The exporter starts a new stream once one is longer than this. Every later stream repeats the descriptor table.
        private const int STREAM_LIMIT = 16320;
        private const int MAX_REPEAT = 64;
        private const int MAX_POINTER_ARRAY = 256;

        /// <summary>
        /// Encode like the vanilla exporter. Each struct that holds fixups uses a table descriptor (repeat ops for runs of
        /// the same descriptor) or, when the table has no match, an inline descriptor. Pointers outside every struct
        /// (the dictionary) become pointer arrays. With no table, the table holds every descriptor used two or more times,
        /// as the exporter does, in first-use order (the exporter's own order is not known).
        /// </summary>
        internal static List<byte[]> WriteFixups(SortedDictionary<int, FixupField> fixups, List<(int At, int Size)> structs, List<FixupDescriptor> table, int pointerSize)
        {
            var units = new List<(int At, FixupDescriptor Descriptor, int PointerCount)>();
            var uncovered = new List<KeyValuePair<int, FixupField>>();
            var sorted = fixups.ToList();
            int next = 0;
            int lastEnd = 0;

            //Structs and fixups are both in offset order, so one forward pass splits the fixups
            foreach (var item in structs.OrderBy(item => item.At))
            {
                if (item.At < lastEnd)
                    throw new InvalidDataException($"Iggy.Deserializer.WriteFixups: struct at 0x{item.At:X} overlaps the struct before it.");

                lastEnd = item.At + item.Size;
                var descriptor = new FixupDescriptor() { Size = item.Size };

                for (; next < sorted.Count && sorted[next].Key < item.At; next++)
                    uncovered.Add(sorted[next]);

                for (; next < sorted.Count && sorted[next].Key < lastEnd; next++)
                    descriptor.Fields.Add(new KeyValuePair<int, FixupField>(sorted[next].Key - item.At, sorted[next].Value));

                if (descriptor.Fields.Count > 0)
                    units.Add((item.At, descriptor, 0));
            }

            uncovered.AddRange(sorted.Skip(next));

            foreach (var fixup in uncovered)
            {
                if (fixup.Value != FixupField.Pointer)
                    throw new InvalidDataException($"Iggy.Deserializer.WriteFixups: fixup {fixup.Value} at 0x{fixup.Key:X} is not inside a struct.");

                var last = units.Count > 0 ? units[units.Count - 1] : default;

                if (last.PointerCount > 0 && last.PointerCount < MAX_POINTER_ARRAY && last.At + pointerSize * last.PointerCount == fixup.Key)
                    units[units.Count - 1] = (last.At, null, last.PointerCount + 1);
                else
                    units.Add((fixup.Key, null, 1));
            }

            units.Sort((a, b) => a.At.CompareTo(b.At));
            table ??= BuildDescriptorTable(units.Where(unit => unit.Descriptor != null).Select(unit => unit.Descriptor));

            if (table.Count >= 0x80)
                throw new InvalidDataException($"Iggy.Deserializer.WriteFixups: the descriptor table has {table.Count} entries, the format allows 127.");

            var head = new List<byte>() { (byte)table.Count };

            foreach (FixupDescriptor descriptor in table)
                head.AddRange(DescriptorBytes(descriptor));

            var streams = new List<byte[]>();
            var output = new List<byte>(head);
            int cursor = 0;

            for (int index = 0; index < units.Count;)
            {
                var unit = units[index];
                WriteSkip(output, unit.At - cursor);

                if (unit.Descriptor == null)
                {
                    output.Add(0xD0 | (byte)FixupField.Pointer);
                    output.Add((byte)(unit.PointerCount - 1));
                    cursor = unit.At + pointerSize * unit.PointerCount;
                    index++;
                }
                else
                {
                    int tableIndex = table.FindIndex(descriptor => descriptor.SameAs(unit.Descriptor));
                    int run = 1;

                    while (tableIndex >= 0 && run < MAX_REPEAT && index + run < units.Count && units[index + run].Descriptor != null &&
                           units[index + run].At == unit.At + unit.Descriptor.Size * run && units[index + run].Descriptor.SameAs(unit.Descriptor))
                    {
                        run++;
                    }

                    if (tableIndex < 0)
                    {
                        output.Add(0xFD);
                        output.AddRange(DescriptorBytes(unit.Descriptor));
                    }
                    else if (run == 1)
                    {
                        output.Add((byte)tableIndex);
                    }
                    else
                    {
                        output.Add((byte)(0x7F + run));
                        output.Add((byte)tableIndex);
                    }

                    cursor = unit.At + unit.Descriptor.Size * run;
                    index += run;
                }

                if (output.Count > STREAM_LIMIT && index < units.Count)
                {
                    streams.Add(output.ToArray());
                    output = new List<byte>(head);
                    cursor = 0;
                }
            }

            streams.Add(output.ToArray());
            return streams;
        }

        //The format allows 127 table entries. Descriptors past that are written inline.
        private static List<FixupDescriptor> BuildDescriptorTable(IEnumerable<FixupDescriptor> used)
        {
            var uses = new List<(FixupDescriptor Descriptor, int Count)>();

            foreach (FixupDescriptor descriptor in used)
            {
                int index = uses.FindIndex(use => use.Descriptor.SameAs(descriptor));

                if (index < 0)
                    uses.Add((descriptor, 1));
                else
                    uses[index] = (uses[index].Descriptor, uses[index].Count + 1);
            }

            return uses.Where(use => use.Count >= 2).Select(use => use.Descriptor).Take(0x7F).ToList();
        }

        private static byte[] DescriptorBytes(FixupDescriptor descriptor)
        {
            if (descriptor.Size > byte.MaxValue || descriptor.Fields.Count > byte.MaxValue || descriptor.Fields.Any(field => field.Key > byte.MaxValue))
                throw new InvalidDataException($"FixupDescriptor: a struct of 0x{descriptor.Size:X} bytes with {descriptor.Fields.Count} fields does not fit in a descriptor.");

            return new[] { (byte)descriptor.Size, (byte)descriptor.Fields.Count }.Concat(descriptor.Fields.SelectMany(field => new[] { (byte)field.Key, (byte)field.Value })).ToArray();
        }

        private static void WriteSkip(List<byte> output, int gap)
        {
            switch (gap)
            {
                case < 0:
                    throw new InvalidDataException("Iggy.Deserializer.WriteFixups: fixups overlap.");
                case 0:
                    break;
                case <= 32 when gap % 2 == 0:
                    output.Add((byte)(0xBF + gap / 2));
                    break;
                case <= 256:
                    output.Add(0xFE);
                    output.Add((byte)(gap - 1));
                    break;
                default:
                    output.Add(0xFF);
                    output.AddRange(BitConverter.GetBytes(gap));
                    break;
            }
        }
        #endregion

        #region Movie
        /// <summary>
        /// Section order: header, dictionary, records in ID order, root timeline and its label table, scenes, the +0x08 string,
        /// exports, the ABC block, imports and the import fixup table. This is the vanilla exporter order.
        /// </summary>
        internal static IggyFile WriteMovie(IggyMovieParts parts)
        {
            int headerSize = IggyLayout.Bits64.Size(IggyStruct.MovieHeader);

            if (parts.Header?.Length != headerSize)
                throw new InvalidDataException($"Iggy.Deserializer.WriteMovie: the movie header must be 0x{headerSize:X} bytes.");

            if (parts.Records.Any(record => record.CharacterId >= parts.DictionarySize) || parts.Records.Select(record => record.CharacterId).Distinct().Count() != parts.Records.Count)
                throw new InvalidDataException("Iggy.Deserializer.WriteMovie: character IDs must be unique and smaller than the dictionary size.");

            if (parts.RootTimeline.Count == 0)
                throw new InvalidDataException("Iggy.Deserializer.WriteMovie: the root timeline needs at least one command.");

            IggyLayout layout = parts.Layout;
            int HeaderField(int field) => layout.Offset(IggyStruct.MovieHeader, field);
            int Field(IggyStruct kind, int at, int field) => at + layout.Offset(kind, field);

            //A movie without ActionScript has no ABC block and no export table
            if (parts.Abc != null || parts.Exports.Count > 0)
                IggyMovie.CheckExports(parts.Abc, parts.Exports.Select(export => export.Name));

            if (parts.Abc != null)
            {
                IggyMovie.CheckAbcVersion(parts.Abc);

                if ((layout.Size(IggyStruct.AbcBlock) + parts.Abc.Length + parts.AbcPadding.Length) % layout.Alignment != 0)
                    throw new InvalidDataException("Iggy.Deserializer.WriteMovie: AbcPadding does not end on a block boundary for this pointer size.");
            }

            var writer = new RecordWriter(layout);
            byte[] header = (byte[])parts.Header.Clone();

            foreach (int slot in IggyMovieParts.HeaderPointers)
                Utils.ReplaceRange(header, BitConverter.GetBytes(IggyLayout.NULL_POINTER), slot);

            writer.AddStruct(IggyStruct.MovieHeader, header);
            writer.Struct(0, layout.Size(IggyStruct.MovieHeader));

            int dictionary = writer.Add(Enumerable.Repeat(layout.WordBytes(IggyLayout.NULL_POINTER), parts.DictionarySize).SelectMany(bytes => bytes).ToArray());
            writer.Pointer(HeaderField(IggyMovie.HEADER_DICTIONARY), dictionary);
            Utils.ReplaceRange(header, BitConverter.GetBytes(parts.DictionarySize), IggyMovie.HEADER_DICTIONARY_COUNT);
            var recordStarts = new Dictionary<int, int>();

            //One writer per record, as IggyMovie.WriteRecord does, so records never share strings
            foreach (IggyRecord record in parts.Records.OrderBy(record => record.CharacterId))
                recordStarts[record.CharacterId] = writer.AddWritten(WriteRecord(record, layout, layout.Align(writer.Length)));

            for (int id = 0; id < parts.DictionarySize; id++)
                writer.Pointer(dictionary + layout.PointerSize * id, recordStarts.TryGetValue(id, out int start) ? (object)start : null);

            var rootWriter = new RecordWriter(layout, layout.Align(writer.Length));
            int labelTable = WriteRootCommands(rootWriter, parts.RootTimeline);
            rootWriter.Finish();
            int root = writer.AddWritten(rootWriter);
            writer.Pointer(HeaderField(IggyMovie.HEADER_ROOT), root);
            writer.Pointer(HeaderField(IggyMovie.HEADER_ROOT_LAST), root + rootWriter.OffsetOf(parts.RootTimeline[parts.RootTimeline.Count - 1]));
            writer.Pointer(HeaderField(IggyMovie.HEADER_ROOT_LABELS), labelTable > 0 ? (object)(root + labelTable) : null);
            int labelCount = IggyTimeline.GetLabels(parts.RootTimeline).Count;

            int sceneSize = layout.Size(IggyStruct.Scene);
            int scenes = writer.Add(new byte[sceneSize * parts.Scenes.Count], IggyLayout.TABLE_ALIGNMENT);
            writer.Pointer(HeaderField(IggyMovie.HEADER_SCENES), scenes);

            for (int i = 0; i < parts.Scenes.Count; i++)
            {
                int entry = scenes + sceneSize * i;
                writer.Struct(entry, sceneSize);
                writer.Overwrite(Field(IggyStruct.Scene, entry, 8), layout.WordBytes(parts.Scenes[i].Frame));
                writer.Pointer(entry, writer.Add(Utf16Text(parts.Scenes[i].Name), 2));
            }

            writer.Pointer(HeaderField(IggyMovie.HEADER_STRING), writer.Add(parts.HeaderString.Concat(new byte[] { 0 }).ToArray(), 1));

            if (parts.Abc != null)
            {
                int exportSize = layout.Size(IggyStruct.Export);
                int exports = writer.Add(new byte[exportSize * parts.Exports.Count], IggyLayout.TABLE_ALIGNMENT);
                writer.Pointer(HeaderField(IggyMovie.HEADER_EXPORTS), exports);

                for (int i = 0; i < parts.Exports.Count; i++)
                {
                    int entry = exports + exportSize * i;
                    byte[] raw = new byte[IggyLayout.Bits64.Size(IggyStruct.Export)];
                    Utils.ReplaceRange(raw, BitConverter.GetBytes(parts.Exports[i].CharacterId), 0x10);
                    Utils.ReplaceRange(raw, BitConverter.GetBytes(parts.Exports[i].Unknown14), 0x14);
                    writer.Struct(entry, exportSize);
                    writer.Overwrite(entry, layout.FromCanonical(IggyStruct.Export, raw));
                    writer.Pointer(Field(IggyStruct.Export, entry, 8), writer.Add(Utf16Text(parts.Exports[i].Name), 2));
                }

                int abc = writer.Add(layout.WordBytes(IggyLayout.NULL_POINTER).Concat(BitConverter.GetBytes(parts.Abc.Length)).Concat(parts.Abc).ToArray());
                //The exporter struct covers the block head and the first 3 bytes of the ABC
                writer.Struct(abc, layout.Size(IggyStruct.AbcBlock) + 3);
                writer.Pointer(abc, null);
                writer.Pointer(HeaderField(IggyMovie.HEADER_ABC), abc);
                writer.Add(parts.AbcPadding, 1);
            }

            if (parts.Imports.Count > 0)
            {
                int importSize = layout.Size(IggyStruct.Import);
                int imports = writer.Add(new byte[importSize * parts.Imports.Count], IggyLayout.TABLE_ALIGNMENT);
                writer.Pointer(HeaderField(IggyMovie.HEADER_IMPORTS), imports);

                for (int i = 0; i < parts.Imports.Count; i++)
                {
                    int entry = imports + importSize * i;
                    int symbols = Field(IggyStruct.Import, entry, 8);
                    writer.Struct(entry, importSize);
                    writer.Overwrite(symbols, layout.WordBytes(IggyLayout.NULL_POINTER));
                    writer.Pointer(symbols, null);
                    writer.Pointer(entry, writer.Add(Utf16Text(parts.Imports[i]), 2));
                }
            }

            //The exporter always writes the empty import fixup table. The header only points to it when there are imports.
            byte[] emptyTable = new byte[layout.Size(IggyStruct.ImportFixups)];
            Utils.ReplaceRange(emptyTable, layout.WordBytes(IggyLayout.NULL_POINTER), 0);
            int importFixups = writer.Add(emptyTable);
            writer.Struct(importFixups, emptyTable.Length);
            writer.Pointer(importFixups, null);

            if (parts.Imports.Count > 0)
                writer.Pointer(HeaderField(IggyMovie.HEADER_IMPORT_FIXUPS), importFixups);

            foreach (int slot in IggyMovieParts.HeaderPointers)
            {
                if (!writer.Fixups.ContainsKey(HeaderField(slot)))
                    writer.Pointer(HeaderField(slot), null);
            }

            Utils.ReplaceRange(header, BitConverter.GetBytes(IggyTimeline.GetDepthCount(parts.RootTimeline)), IggyMovie.HEADER_ROOT_DEPTH_COUNT);
            Utils.ReplaceRange(header, BitConverter.GetBytes(labelCount), IggyMovie.HEADER_ROOT_LABEL_COUNT);
            Utils.ReplaceRange(header, BitConverter.GetBytes(parts.Scenes.Count), IggyMovie.HEADER_SCENE_COUNT);
            Utils.ReplaceRange(header, BitConverter.GetBytes(parts.Imports.Count), IggyMovie.HEADER_IMPORT_COUNT);
            Utils.ReplaceRange(header, BitConverter.GetBytes(parts.Exports.Count), IggyMovie.HEADER_EXPORT_COUNT);
            //Pointer slots in header still hold the null value, Finish links them
            writer.Overwrite(0, layout.FromCanonical(IggyStruct.MovieHeader, header));
            writer.Finish();

            byte[] data = writer.Data;

            foreach (var reference in writer.References)
            {
                if (!recordStarts.TryGetValue(reference.CharacterId, out int target))
                    throw new InvalidDataException($"Iggy.Deserializer.WriteMovie: a record refers to missing record {reference.CharacterId}.");

                layout.WritePointer(data, reference.Slot, target);
            }

            var file = new IggyFile() { Version = parts.Version, Platform = layout.Platform, SwfVersion = parts.SwfVersion, HeaderReserved = parts.HeaderReserved, FontLibrary = parts.FontLibrary };
            file.Sections.Add(new IggySection() { Kind = IggySection.KIND_MOVIE, Data = data });

            foreach (byte[] stream in WriteFixups(writer.Fixups, writer.Structs, parts.FixupDescriptors, layout.PointerSize))
                file.Sections.Add(new IggySection() { Kind = IggySection.KIND_FIXUPS, Data = stream });

            return file;
        }

        /// <summary>
        /// Lay out the root commands, then the label table: {pointer to the label, u64 frame} per root label and copies of
        /// the label strings. Returns the label table offset (0 when there are no labels).
        /// </summary>
        internal static int WriteRootCommands(RecordWriter writer, List<IggyTimelineCommand> commands)
        {
            IggyTimeline.UpdateEndFrames(commands);
            WriteTimeline(writer, commands);
            var labels = IggyTimeline.GetLabels(commands);

            if (labels.Count == 0)
                return 0;

            int size = writer.Layout.Size(IggyStruct.RootLabel);
            int labelTable = writer.Add(new byte[size * labels.Count], IggyLayout.TABLE_ALIGNMENT);

            for (int i = 0; i < labels.Count; i++)
            {
                //Own copies of the strings, not shared with the label commands as AddString would
                int entry = labelTable + size * i;
                writer.Struct(entry, size);
                writer.Overwrite(writer.Field(IggyStruct.RootLabel, entry, 8), writer.Layout.WordBytes(labels[i].Frame));
                writer.Pointer(entry, writer.Add(Utf16Text(labels[i].Name), 2));
            }

            return labelTable;
        }

        //Iggy strings are UTF-16 with a terminating 0
        internal static byte[] Utf16Text(string text) => Encoding.Unicode.GetBytes(text + "\0");
        #endregion

        #region Records
        /// <summary>The character IDs a record points at, as the writer finds them: sprite places and shape bitmap fills.</summary>
        public static IEnumerable<int> GetReferencedIds(IggyRecord record) => WriteRecord(record, IggyLayout.Bits64, 0).References.Select(reference => reference.CharacterId);

        /// <summary>Lay out the record at section offset start. Offsets in the result are relative to the record start.</summary>
        internal static RecordWriter WriteRecord(IggyRecord record, IggyLayout layout, int start)
        {
            var writer = new RecordWriter(layout, start);

            switch (record)
            {
                case IggyShape shape:
                    WriteShape(writer, shape);
                    break;
                case IggySprite sprite:
                    WriteSprite(writer, sprite);
                    break;
                case IggyBitmap bitmap:
                    int bitmapAt = WriteHead(writer, bitmap, IggyStruct.Bitmap);
                    writer.Pointer(writer.Field(IggyStruct.Bitmap, bitmapAt, 0x48), null);
                    break;
                case IggyEditText text:
                    WriteEditText(writer, text);
                    break;
                case IggyFont font:
                    WriteFont(writer, font);
                    break;
                default:
                    throw new InvalidDataException($"IggyRecord: unknown record type {record.Type}.");
            }

            writer.Finish();
            return writer;
        }

        private static int WriteHead(RecordWriter writer, IggyRecord record, IggyStruct kind)
        {
            int at = writer.AddStruct(kind, record.Raw);
            writer.Fixups[at + 1] = FixupField.OwnerIndex;
            writer.Pointer(writer.Field(kind, at, 0x10), null);

            if (kind == IggyStruct.Font)
            {
                //The exporter writes the font head as two structs
                int split = writer.Field(kind, at, 0x70);
                writer.Struct(at, split - at);
                writer.Struct(split, at + writer.Layout.Size(kind) - split);
            }
            else
            {
                writer.Struct(at, writer.Layout.Size(kind));
            }

            return at;
        }

        private static void WriteEditText(RecordWriter writer, IggyEditText text)
        {
            int at = WriteHead(writer, text, IggyStruct.EditText);
            writer.Pointer(writer.Field(IggyStruct.EditText, at, 0x38), text.FontClass);
            writer.Pointer(writer.Field(IggyStruct.EditText, at, 0x58), text.VariableName);
            writer.Pointer(writer.Field(IggyStruct.EditText, at, 0x60), text.Text);
            writer.AddString(text.Text);
            writer.AddString(text.FontClass);
            writer.AddString(text.VariableName);
        }

        private static void WriteFont(RecordWriter writer, IggyFont font)
        {
            if (font.Glyphs.Count != font.Codes.Count || font.Glyphs.Count != font.Advances.Count)
                throw new InvalidDataException("IggyFont: Glyphs, Codes and Advances must have the same count.");

            Utils.ReplaceRange(font.Raw, BitConverter.GetBytes((ushort)font.Glyphs.Count), 0x20);
            Utils.ReplaceRange(font.Raw, BitConverter.GetBytes(font.Kerning.Count), 0x48);
            int at = WriteHead(writer, font, IggyStruct.Font);
            int Field(int offset) => writer.Field(IggyStruct.Font, at, offset);
            writer.Pointer(Field(0x80), font.Name);
            writer.AddString(font.Name);

            if (font.Glyphs.Count == 0)
            {
                if (font.Kerning.Count > 0)
                    throw new InvalidDataException("IggyFont: a font without glyphs cannot have kerning pairs.");

                writer.Pointer(Field(0x30), null);
                writer.Pointer(Field(0x38), null);
                writer.Pointer(Field(0x40), null);
                writer.Pointer(Field(0x60), null);
                return;
            }

            int glyphSize = writer.Layout.Size(IggyStruct.ShapeContainer);
            int glyphs = writer.Add(new byte[glyphSize * font.Glyphs.Count], IggyLayout.TABLE_ALIGNMENT);
            writer.Pointer(Field(0x30), glyphs);

            for (int i = 0; i < font.Glyphs.Count; i++)
            {
                int container = glyphs + glyphSize * i;
                IggyGlyph glyph = font.Glyphs[i];
                writer.Struct(container, glyphSize);
                Utils.ReplaceRange(glyph.Raw, BitConverter.GetBytes((short)glyph.SubShapes.Count), 8);
                writer.Overwrite(container, writer.Layout.FromCanonical(IggyStruct.ShapeContainer, glyph.Raw));
                writer.Fixups[writer.Field(IggyStruct.ShapeContainer, container, 0x10)] = FixupField.PlayerPointer;
                writer.Pointer(writer.Field(IggyStruct.ShapeContainer, container, 0x18), WriteSubShapes(writer, glyph.SubShapes));
            }

            writer.Pointer(Field(0x38), writer.Add(BitConverter_Ex.GetBytes(font.Codes.ToArray()), 2));
            writer.Pointer(Field(0x40), writer.Add(BitConverter_Ex.GetBytes(font.Advances.ToArray()), 4));
            writer.Pointer(Field(0x60), font.Kerning.Count > 0 ? (object)writer.Add(font.Kerning.SelectMany(pair => pair.ToBytes()).ToArray(), IggyLayout.TABLE_ALIGNMENT) : null);
        }

        private static void WriteShape(RecordWriter writer, IggyShape shape)
        {
            bool morph = shape.Type == RecordType.MorphShape;
            IggyStruct kind = morph ? IggyStruct.MorphShape : IggyStruct.Shape;

            if (morph != (shape.EndSubShapes != null))
                throw new InvalidDataException("IggyShape: a morph shape needs EndSubShapes and a shape must not have them.");

            Utils.ReplaceRange(shape.Raw, BitConverter.GetBytes((short)shape.SubShapes.Count), 0x38);

            if (morph)
                Utils.ReplaceRange(shape.Raw, BitConverter.GetBytes((short)shape.EndSubShapes.Count), 0x50);

            int at = WriteHead(writer, shape, kind);
            writer.Fixups[writer.Field(kind, at, 0x40)] = FixupField.PlayerPointer;
            writer.Pointer(writer.Field(kind, at, 0x48), WriteSubShapes(writer, shape.SubShapes));

            if (morph)
                writer.Pointer(writer.Field(kind, at, 0x58), WriteSubShapes(writer, shape.EndSubShapes));
        }

        /// <summary>Exporter order: the sub-shape array, then per sub-shape its vertices, fill bounds, fill list (and gradients), line list (and gradients).</summary>
        private static object WriteSubShapes(RecordWriter writer, List<IggySubShape> subShapes)
        {
            if (subShapes.Count == 0)
                return null;

            foreach (IggySubShape sub in subShapes)
            {
                if (sub.FillBounds != null && sub.FillBounds.Count != (sub.Fills?.Count ?? 0))
                    throw new InvalidDataException("IggySubShape: FillBounds needs one rectangle per fill style.");

                Utils.ReplaceRange(sub.Raw, BitConverter.GetBytes(sub.Vertices.Count), 0x18);
            }

            int size = writer.Layout.Size(IggyStruct.SubShape);
            int array = writer.Add(subShapes.SelectMany(sub => writer.Layout.FromCanonical(IggyStruct.SubShape, sub.Raw)).ToArray(), IggyLayout.TABLE_ALIGNMENT);

            for (int i = 0; i < subShapes.Count; i++)
            {
                IggySubShape sub = subShapes[i];
                int at = array + size * i;
                int Field(int offset) => writer.Field(IggyStruct.SubShape, at, offset);

                writer.Struct(at, size);
                writer.Pointer(Field(0x10), sub.Vertices.Count > 0 ? (object)writer.Add(sub.Vertices.SelectMany(vertex => vertex.ToBytes()).ToArray(), IggyLayout.TABLE_ALIGNMENT) : null);
                writer.Pointer(Field(0x30), sub.FillBounds != null ? (object)writer.Add(sub.FillBounds.SelectMany(rect => rect.ToBytes()).ToArray(), IggyLayout.TABLE_ALIGNMENT) : null);
                writer.Pointer(Field(0x20), sub.Fills != null ? (object)WriteStyles(writer, sub.Fills, sub.FillListPad, IggyLayout.TABLE_ALIGNMENT) : null);
                writer.Pointer(Field(0x28), sub.Lines != null ? (object)WriteStyles(writer, sub.Lines, sub.LineListPad, 0) : null);
            }

            return array;
        }

        private static int WriteStyles(RecordWriter writer, IReadOnlyList<IggyFillStyle> styles, uint pad, int alignment)
        {
            IggyLayout layout = writer.Layout;
            IggyStruct Kind(IggyFillStyle style) => style is IggyLineStyle ? IggyStruct.LineStyle : IggyStruct.FillStyle;
            byte[] head = layout.FromCanonical(IggyStruct.StyleListHead, BitConverter.GetBytes(styles.Count).Concat(BitConverter.GetBytes(pad)).ToArray());
            int list = writer.Add(head.Concat(styles.SelectMany(style => layout.FromCanonical(Kind(style), style.Raw))).ToArray(), alignment);
            int at = list + head.Length;

            foreach (IggyFillStyle style in styles)
            {
                int size = layout.Size(Kind(style));
                int slot = writer.Field(Kind(style), at, 0x40);
                writer.Struct(at, size);

                if (style.IsGradient)
                {
                    writer.Pointer(slot, style.Gradient);
                    writer.AddOnce(style.Gradient, () => style.Gradient.Raw, 4);
                }
                else
                {
                    //Solid fills have no BitmapId, so this keeps their null or absent slot.
                    writer.Reference(slot, style.BitmapId);
                }

                at += size;
            }

            return list;
        }

        private static void WriteSprite(RecordWriter writer, IggySprite sprite)
        {
            Utils.ReplaceRange(sprite.Raw, BitConverter.GetBytes((ushort)IggyTimeline.GetFrameCount(sprite.Commands)), 0x28);
            Utils.ReplaceRange(sprite.Raw, BitConverter.GetBytes((ushort)IggyTimeline.GetDepthCount(sprite.Commands)), 0x2A);
            IggyTimeline.UpdateEndFrames(sprite.Commands);

            int at = WriteHead(writer, sprite, IggyStruct.Sprite);
            writer.Pointer(writer.Field(IggyStruct.Sprite, at, 0x20), sprite.ScalingGrid.HasValue ? (object)writer.Add(sprite.ScalingGrid.Value.ToBytes()) : null);
            writer.Pointer(writer.Field(IggyStruct.Sprite, at, 0x38), sprite.Commands.FirstOrDefault());
            writer.Pointer(writer.Field(IggyStruct.Sprite, at, 0x40), sprite.Commands.LastOrDefault());
            WriteTimeline(writer, sprite.Commands);
        }

        //Each command is followed by the data it points to, unless an earlier command already placed that data
        private static void WriteTimeline(RecordWriter writer, List<IggyTimelineCommand> commands)
        {
            for (int i = 0; i < commands.Count; i++)
            {
                IggyTimelineCommand command = commands[i];

                if (command is IggyPlace prepared)
                    PreparePlace(prepared);

                IggyStruct kind = command switch
                {
                    IggyShowFrame => IggyStruct.ShowFrame,
                    IggyRemove => IggyStruct.Remove,
                    IggyFrameLabel => IggyStruct.FrameLabel,
                    IggyPlace => IggyStruct.Place,
                    _ => throw new InvalidDataException($"IggyTimeline: unknown command {command.GetType().Name}.")
                };

                //The exporter struct only covers the remove's character slot when that slot has a fixup (null in vanilla files)
                int structSize = command is IggyRemove && BitConverter.ToInt64(command.Raw, 0x10) == 0 ? 0x10 : command.Raw.Length;

                int at = writer.AddOnce(command, () => writer.Layout.FromCanonical(kind, command.Raw));
                writer.Struct(at, writer.Layout.Offset(kind, structSize));
                writer.Pointer(at, i + 1 < commands.Count ? commands[i + 1] : null);

                switch (command)
                {
                    case IggyRemove:
                        writer.Pointer(writer.Field(kind, at, 0x10), null);
                        break;
                    case IggyFrameLabel label:
                        writer.Pointer(writer.Field(kind, at, 0x10), label.Name);
                        writer.AddString(label.Name);
                        break;
                    case IggyPlace place:
                        WritePlaceData(writer, place, at);
                        break;
                }
            }
        }

        //A flag, character or filter change can change the file size, so Raw is fitted to it. New bytes are zero.
        private static void PreparePlace(IggyPlace place)
        {
            place.CheckFlags();

            if (place.Filters != null)
                place.Raw[0xA] = (byte)place.Filters.Count;
            else if (place.Raw[0xA] != IggyPlace.FILTERS_UNCHANGED)
                place.Raw[0xA] = 0;

            byte[] raw = place.Raw;
            Array.Resize(ref raw, place.FileSize);
            place.Raw = raw;
        }

        private static void WritePlaceData(RecordWriter writer, IggyPlace place, int at)
        {
            int size = place.LogicalSize;
            int Field(int offset) => writer.Field(IggyStruct.Place, at, offset);
            writer.Reference(Field(0x30), place.Character);

            if (size > 0x40)
                writer.Pointer(Field(0x40), place.Name);
            if (size > 0x48)
                writer.Pointer(Field(0x48), place.ColorTransform);
            if (size > 0x50)
                writer.Pointer(Field(0x50), place.ClassName);
            if (size > 0x58)
                writer.Pointer(Field(0x58), place.Filters);

            writer.AddString(place.Name);

            if (place.ColorTransform != null)
                writer.AddOnce(place.ColorTransform, () => place.ColorTransform.Raw, 4);

            writer.AddString(place.ClassName);

            if (place.Filters != null && !writer.IsPlaced(place.Filters))
                WriteFilters(writer, place.Filters);
        }

        private static void WriteFilters(RecordWriter writer, List<IggyFilter> filters)
        {
            int size = writer.Layout.Size(IggyStruct.Filter);
            IggyStruct Kind(IggyFilter filter) => filter.FilterId == IggyFilter.COLOR_MATRIX ? IggyStruct.ColorMatrixFilter : IggyStruct.Filter;
            int list = writer.AddOnce(filters, () => filters.SelectMany(filter => writer.Layout.FromCanonical(Kind(filter), filter.Raw)).ToArray(), IggyLayout.TABLE_ALIGNMENT);

            for (int i = 0; i < filters.Count; i++)
            {
                writer.Struct(list + size * i, size);

                if (filters[i].FilterId == IggyFilter.COLOR_MATRIX)
                    writer.Pointer(writer.Field(IggyStruct.ColorMatrixFilter, list + size * i, 8), writer.Add(BitConverter_Ex.GetBytes(filters[i].ColorMatrix), 4));
            }
        }
        #endregion

        #region Xml
        private static readonly BcsFloatSerializer FloatText = new BcsFloatSerializer();

        /// <summary>
        /// Read name.iggy.xml and the .swf it names. The ABC comes from the .swf, so a compiled AS3 project replaces all of the movie's code.
        /// The Version attribute picks the pointer size, so changing it converts the movie between XV1 and XV2.
        /// </summary>
        internal static IggyFile ReadXml(string xmlPath)
        {
            var xml = (IggyXmlFile)new YAXSerializer(typeof(IggyXmlFile), YAXSerializationOptions.DontSerializeNullObjects).DeserializeFromFile(xmlPath);

            if (xml.Header == null)
                throw new InvalidDataException("IggyXml: the XML needs a <Header> element.");

            var parts = new IggyMovieParts()
            {
                Version = xml.IggyVersion,
                Layout = IggyLayout.FromGame(xml.Version),
                SwfVersion = xml.SwfVersion,
                FontLibrary = xml.FontLibrary,
                HeaderReserved = ReadRaw(xml.Unknown, new byte[12], "Iggy"),
                Scenes = Items(xml.Scenes).Select(scene => (Own(scene.Name), scene.Frame)).ToList(),
                Exports = Items(xml.Exports).Select(ReadExport).ToList(),
                Imports = Items(xml.Imports).Select(import => Own(import.Path)).ToList(),
                RootTimeline = Items(xml.RootTimeline).Select(ReadCommand).ToList(),
                Records = Items(xml.Records).Select(ReadRecord).ToList()
            };

            ReadHeader(xml.Header, parts);

            if (xml.Abc != null)
                ReadAbc(xml.Abc, parts, Path.GetDirectoryName(Path.GetFullPath(xmlPath)));

            return Deserializer.WriteMovie(parts);
        }

        private static void ReadHeader(IggyXmlHeader xml, IggyMovieParts parts)
        {
            byte[] header = ReadRaw(xml.Unknown, new byte[IggyLayout.Bits64.Size(IggyStruct.MovieHeader)], "Header");
            Utils.ReplaceRange(header, BitConverter.GetBytes(xml.StageXMin), IggyMovie.HEADER_STAGE);
            Utils.ReplaceRange(header, BitConverter.GetBytes(xml.StageYMin), IggyMovie.HEADER_STAGE + 4);
            Utils.ReplaceRange(header, BitConverter.GetBytes(xml.StageXMax), IggyMovie.HEADER_STAGE + 8);
            Utils.ReplaceRange(header, BitConverter.GetBytes(xml.StageYMax), IggyMovie.HEADER_STAGE + 12);
            Utils.ReplaceRange(header, BitConverter.GetBytes(xml.FrameRate), IggyMovie.HEADER_FRAME_RATE);
            Utils.ReplaceRange(header, BitConverter.GetBytes(xml.BackgroundColor), IggyMovie.HEADER_BACKGROUND);
            parts.Header = header;
            parts.DictionarySize = xml.DictionarySize;
            parts.HeaderString = xml.HeaderString != null ? ParseHex(xml.HeaderString) : new byte[0];
        }

        private static IggyExport ReadExport(IggyXmlExport xml)
        {
            return new IggyExport()
            {
                Name = Own(xml.Name),
                CharacterId = xml.Character,
                Unknown14 = BitConverter.ToUInt32(ReadRaw(xml.Unknown, new byte[IggyLayout.Bits64.Size(IggyStruct.Export)], "Export"), 0x14)
            };
        }

        private static void ReadAbc(IggyXmlAbc xml, IggyMovieParts parts, string folder)
        {
            string swf = Path.Combine(folder, xml.Swf ?? "");

            if (xml.Swf == null || !File.Exists(swf))
                throw new FileNotFoundException($"IggyXml: the .swf with the ActionScript code was not found: {swf}");

            parts.Abc = Abc.FromSwf(swf);
            int alignment = IggyMovieParts.GetAbcAlignment(parts.Layout, parts.Abc.Length);
            int extra = xml.ExtraPadding ?? 0;

            //The extra bytes reach the next 8-aligned table. XV1 movies have 4 or 8, XV2 movies 8. After a Version change a value
            //that breaks the block alignment is not needed, because the writer aligns that table itself.
            if (extra % parts.Layout.Alignment != 0)
                extra = 0;

            parts.AbcPadding = xml.Padding != null ? ParseHex(xml.Padding) : new byte[alignment + extra];
        }

        private static IggyTimelineCommand ReadCommand(IggyXmlCommand xml)
        {
            switch (xml)
            {
                case IggyXmlShowFrame:
                    return new IggyShowFrame() { Raw = ReadRaw(xml.Unknown, IggyTimelineCommand.Baseline(IggyLayout.Bits64.Size(IggyStruct.ShowFrame), IggyShowFrame.OP), "ShowFrame") };
                case IggyXmlRemove remove:
                    return new IggyRemove() { Raw = ReadRaw(xml.Unknown, IggyTimelineCommand.Baseline(IggyLayout.Bits64.Size(IggyStruct.Remove), IggyRemove.OP), "Remove"), Depth = remove.Depth };
                case IggyXmlFrameLabel label:
                    var command = new IggyFrameLabel() { Raw = ReadRaw(xml.Unknown, IggyTimelineCommand.Baseline(IggyLayout.Bits64.Size(IggyStruct.FrameLabel), IggyFrameLabel.OP), "FrameLabel"), Name = Own(label.Name) };
                    command.Raw[9] = (byte)(label.NamedAnchor == true ? 1 : 0);
                    return command;
                case IggyXmlPlace place:
                    return ReadPlace(place);
                default:
                    throw new InvalidDataException($"IggyXml: unknown timeline command {xml?.GetType().Name}.");
            }
        }

        private static IggyPlace ReadPlace(IggyXmlPlace xml)
        {
            byte flags = 0;

            void SetFlag(bool value, byte flag) => flags |= value ? flag : (byte)0;

            SetFlag(xml.Matrix != null, IggyPlace.FLAG_MATRIX);
            SetFlag(xml.ColorTransform != null, IggyPlace.FLAG_COLOR_TRANSFORM);
            SetFlag(xml.Move == true, IggyPlace.FLAG_MOVE);
            SetFlag(xml.HasImage == true, IggyPlace.FLAG_HAS_IMAGE);
            SetFlag(xml.CacheAsBitmap == true, IggyPlace.FLAG_CACHE_AS_BITMAP);
            SetFlag(xml.ClassName != null, IggyPlace.FLAG_CLASS_NAME);
            SetFlag(xml.Name != null, IggyPlace.FLAG_NAME);
            SetFlag(xml.ClipDepth.HasValue, IggyPlace.FLAG_CLIP_DEPTH);

            var place = new IggyPlace()
            {
                Raw = ReadRaw(xml.Unknown, IggyPlace.Baseline(IggyLayout.Bits64.Size(IggyStruct.Place)), "Place"),
                Character = xml.Character,
                Name = Own(xml.Name),
                ClassName = Own(xml.ClassName),
                ColorTransform = xml.ColorTransform != null ? ReadColorTransform(xml.ColorTransform) : null,
                Filters = xml.Filters?.Count > 0 ? xml.Filters.Select(ReadFilter).ToList() : null
            };

            place.Flags = flags;
            place.Raw[0xA] = xml.KeepFilters == true ? IggyPlace.FILTERS_UNCHANGED : (byte)0;
            place.BlendMode = (byte)(xml.Blend ?? IggyBlendMode.Keep);
            place.Depth = xml.Depth;
            place.Ratio = xml.Ratio ?? 0;

            if (xml.Matrix != null)
                place.Matrix = ReadMatrix(xml.Matrix);
            if (xml.ClipDepth.HasValue)
                place.ClipDepth = xml.ClipDepth.Value;

            //Raw is read at the largest size. Cut it to the file size of these flags.
            if (place.FileSize < place.Raw.Length)
                place.Raw = place.Raw.GetRange(0, place.FileSize);

            return place;
        }

        private static IggyColorTransform ReadColorTransform(IggyXmlColorTransform xml)
        {
            var transform = new IggyColorTransform() { Raw = ReadRaw(xml.Unknown, new byte[IggyColorTransform.SIZE], "ColorTransform") };
            transform.UseAlpha = xml.UseAlpha;
            transform.HasAdd = xml.HasAdd;
            transform.HasMultiply = xml.HasMultiply;
            float[] multiply = { xml.MultiplyR, xml.MultiplyG, xml.MultiplyB, xml.MultiplyA };
            short[] add = { xml.AddR, xml.AddG, xml.AddB, xml.AddA };

            for (int i = 0; i < 4; i++)
            {
                transform.SetMultiply(i, multiply[i]);
                transform.SetAdd(i, add[i]);
            }

            return transform;
        }

        private static IggyFilter ReadFilter(IggyXmlFilter xml)
        {
            var filter = new IggyFilter() { Raw = ReadRaw(xml.Unknown, new byte[IggyLayout.Bits64.Size(IggyStruct.Filter)], "Filter") };
            filter.FilterId = IggyXmlTypes.GetKey(IggyXmlTypes.Filters, xml);

            switch (xml)
            {
                case IggyXmlShadowFilter shadow:
                    filter.Color = shadow.Color;
                    filter.BlurX = shadow.BlurX;
                    filter.BlurY = shadow.BlurY;
                    filter.Strength = shadow.Strength;
                    filter.Passes = shadow.Passes;
                    filter.Flags |= (byte)((shadow.Inner == true ? IggyFilter.FLAG_INNER : 0) | (shadow.Knockout == true ? IggyFilter.FLAG_KNOCKOUT : 0));

                    if (shadow is IggyXmlDropShadow dropShadow)
                    {
                        filter.Angle = dropShadow.Angle;
                        filter.Distance = dropShadow.Distance;
                    }
                    break;
                case IggyXmlColorMatrix matrix:
                    filter.ColorMatrix = ParseFloats(matrix.Values ?? "", 20);
                    break;
            }

            return filter;
        }

        /// <summary>A deep copy under another character ID. It goes through the XML model, which keeps every byte the XML keeps.</summary>
        public static IggyRecord CopyRecord(IggyRecord record, ushort characterId)
        {
            IggyXmlRecord xml = Parser.WriteRecord(record);
            xml.ID = characterId;
            return ReadRecord(xml);
        }

        private static IggyRecord ReadRecord(IggyXmlRecord xml)
        {
            IggyRecord record;

            switch (xml)
            {
                case IggyXmlShape shape:
                    record = ReadShape(shape);
                    break;
                case IggyXmlSprite sprite:
                    record = ReadSprite(sprite);
                    break;
                case IggyXmlBitmap bitmap:
                    record = ReadBitmap(bitmap);
                    break;
                case IggyXmlEditText text:
                    record = ReadEditText(text);
                    break;
                case IggyXmlFont font:
                    record = ReadFont(font);
                    break;
                default:
                    throw new InvalidDataException($"IggyXml: unknown record {xml?.GetType().Name}.");
            }

            Utils.ReplaceRange(record.Raw, BitConverter.GetBytes(xml.ID), 2);
            return record;
        }

        //The writer sets the frame and depth counts from the timeline. FrameCount is checked so an edit cannot leave it wrong.
        private static IggySprite ReadSprite(IggyXmlSprite xml)
        {
            var sprite = new IggySprite()
            {
                Raw = ReadRaw(xml.Unknown, IggySprite.Baseline(), "Sprite"),
                ScalingGrid = xml.ScalingGrid != null ? ReadRect(xml.ScalingGrid, "ScalingGrid") : (IggyRect?)null,
                Commands = Items(xml.Timeline).Select(ReadCommand).ToList()
            };

            int frames = IggyTimeline.GetFrameCount(sprite.Commands);

            if (xml.FrameCount != frames)
                throw new InvalidDataException($"IggyXml: sprite {xml.ID} has FrameCount {xml.FrameCount} but {frames} ShowFrame commands.");

            return sprite;
        }

        private static IggyBitmap ReadBitmap(IggyXmlBitmap xml)
        {
            var bitmap = new IggyBitmap() { Raw = ReadRaw(xml.Unknown, IggyRecord.Baseline(IggyLayout.Bits64.Size(IggyStruct.Bitmap), RecordType.Bitmap), "Bitmap") };
            bitmap.Width = xml.Width;
            bitmap.Height = xml.Height;
            bitmap.Channels = xml.Channels;
            bitmap.SourceTag = xml.SourceTag;
            bitmap.UScale = xml.UScale;
            bitmap.VScale = xml.VScale;
            return bitmap;
        }

        private static IggyEditText ReadEditText(IggyXmlEditText xml)
        {
            return new IggyEditText()
            {
                Raw = ReadRaw(xml.Unknown, IggyRecord.Baseline(IggyLayout.Bits64.Size(IggyStruct.EditText), RecordType.EditText), "EditText"),
                FontClass = Own(xml.Font),
                VariableName = Own(xml.Variable),
                Text = Own(xml.Text),
                Bounds = ReadRect(xml.Bounds, "EditText"),
                Flags = xml.Flags,
                FontId = xml.FontId,
                FontHeight = xml.FontHeight,
                ColorRgba = xml.Color,
                Align = (byte)xml.Align,
                LeftMargin = xml.LeftMargin,
                RightMargin = xml.RightMargin,
                Indent = xml.Indent,
                Leading = xml.Leading,
                MaxLength = xml.MaxLength
            };
        }

        private static IggyFont ReadFont(IggyXmlFont xml)
        {
            var font = new IggyFont() { Raw = ReadRaw(xml.Unknown, IggyRecord.Baseline(IggyLayout.Bits64.Size(IggyStruct.Font), RecordType.Font), "Font"), Name = Own(xml.Name) };
            font.Ascent = xml.Ascent;
            font.Descent = xml.Descent;
            font.Leading = xml.Leading;
            font.Version = xml.Version;
            font.LanguageCode = xml.LanguageCode;

            foreach (IggyXmlGlyph glyphXml in Items(xml.Glyphs))
            {
                var glyph = new IggyGlyph() { Raw = ReadRaw(glyphXml.Unknown, new byte[IggyLayout.Bits64.Size(IggyStruct.ShapeContainer)], "Glyph") };
                glyph.HasCurves = glyphXml.HasCurves;
                glyph.SubShapes = Items(glyphXml.SubShapes).Select(sub => ReadSubShape(sub)).ToList();
                font.Glyphs.Add(glyph);
                font.Codes.Add(glyphXml.Code);
                font.Advances.Add(glyphXml.Advance);
            }

            font.Kerning = Items(xml.KerningPairs).Select(pair => new IggyKerning() { Code1 = pair.Code1, Code2 = pair.Code2, Adjustment = pair.Adjustment }).ToList();
            return font;
        }

        private static IggyShape ReadShape(IggyXmlShape xml)
        {
            var morph = xml as IggyXmlMorphShape;
            RecordType type = morph != null ? RecordType.MorphShape : RecordType.Shape;
            var shape = new IggyShape()
            {
                Raw = ReadRaw(xml.Unknown, IggyRecord.Baseline(IggyLayout.Bits64.Size(morph != null ? IggyStruct.MorphShape : IggyStruct.Shape), type), "Shape"),
                SubShapes = Items(xml.SubShapes).Select(sub => ReadSubShape(sub)).ToList(),
                EndSubShapes = morph != null ? Items(morph.EndSubShapes).Select(sub => ReadSubShape(sub)).ToList() : null
            };

            shape.HasCurves = xml.HasCurves;
            shape.Bounds = ReadRect(xml.Bounds, "Shape");

            if (morph != null)
            {
                shape.EndBounds = ReadRect(morph.EndBounds, "EndBounds");
                shape.UnionBounds = ReadRect(morph.UnionBounds, "UnionBounds");
            }

            return shape;
        }

        private static IggySubShape ReadSubShape(IggyXmlSubShape xml)
        {
            //Styles of one sub-shape share gradients with the same bytes. XV1 VS has equal gradients in two sub-shapes as two copies.
            var gradients = new Dictionary<string, IggyGradient>();
            var sub = new IggySubShape()
            {
                Raw = ReadRaw(xml.Unknown, new byte[IggyLayout.Bits64.Size(IggyStruct.SubShape)], "SubShape"),
                Fills = xml.FillStyles?.Select(fill => ReadFillStyle(fill, gradients)).ToList(),
                Lines = xml.LineStyles?.Select(line => ReadLineStyle(line, gradients)).ToList(),
                FillListPad = ReadStyleListPad(xml.FillStylesUnknown),
                LineListPad = ReadStyleListPad(xml.LineStylesUnknown),
                FillBounds = xml.FillBounds?.Select(rect => ReadRect(rect, "FillBounds")).ToList(),
                Vertices = Items(xml.Vertices).Select(ReadVertex).ToList()
            };

            sub.Bounds = ReadRect(xml.Bounds, "SubShape");
            sub.NoLines = xml.NoLines == true;
            return sub;
        }

        private static uint ReadStyleListPad(string unknown) => BitConverter.ToUInt32(ReadRaw(unknown, new byte[8], "style list"), 4);

        private static IggyVertex ReadVertex(IggyXmlVertex xml)
        {
            return new IggyVertex()
            {
                Type = IggyXmlTypes.GetKey(IggyXmlTypes.Vertices, xml),
                X = xml.X,
                Y = xml.Y,
                ControlX = xml.ControlX ?? 0,
                ControlY = xml.ControlY ?? 0,
                Fill0 = xml.FillStyle0 ?? 0,
                Fill1 = xml.FillStyle1 ?? 0,
                Line = xml.LineStyle ?? 0,
                Unknown11 = xml.Unknown != null ? ReadRaw(xml.Unknown, new byte[IggyVertex.SIZE], "Vertex")[0x11] : (byte)0
            };
        }

        private static IggyFillStyle ReadFillStyle(IggyXmlFill xml, Dictionary<string, IggyGradient> gradients)
        {
            var style = new IggyFillStyle() { Raw = ReadRaw(xml.Unknown, new byte[IggyLayout.Bits64.Size(IggyStruct.FillStyle)], "FillStyle") };
            ReadFill(xml, style, gradients);
            return style;
        }

        private static IggyLineStyle ReadLineStyle(IggyXmlLineStyle xml, Dictionary<string, IggyGradient> gradients)
        {
            if (xml.Fill?.Count != 1)
                throw new InvalidDataException("IggyXml: a <LineStyle> needs one fill in <Fill>, for example <Solid>.");

            var line = new IggyLineStyle() { Raw = ReadRaw(xml.Unknown, new byte[IggyLayout.Bits64.Size(IggyStruct.LineStyle)], "LineStyle") };
            ReadFill(xml.Fill[0], line, gradients);
            line.Width = xml.Width;
            line.EndWidth = xml.EndWidth ?? 0;
            line.MiterLimit = xml.MiterLimit;
            line.StartCap = xml.StartCap;
            line.Join = xml.Join;
            line.EndCap = xml.EndCap;
            line.Flags = xml.Flags;
            return line;
        }

        private static void ReadFill(IggyXmlFill xml, IggyFillStyle style, Dictionary<string, IggyGradient> gradients)
        {
            style.Type = IggyXmlTypes.GetKey(IggyXmlTypes.Fills, xml);

            switch (xml)
            {
                case IggyXmlSolidFill solid:
                    style.ColorRgba = solid.Color;
                    style.EndColorRgba = solid.EndColor ?? 0;
                    break;
                case IggyXmlGradientFill gradientFill:
                    style.Matrix = ReadMatrix(gradientFill.Matrix ?? throw new InvalidDataException("IggyXml: a gradient fill needs a <Matrix>."));
                    style.EndMatrix = gradientFill.EndMatrix != null ? ReadMatrix(gradientFill.EndMatrix) : new IggyMatrix();

                    IggyGradient gradient = ReadGradient(gradientFill.Gradient ?? throw new InvalidDataException("IggyXml: a gradient fill needs a <Gradient>."));
                    string key = Parser.HexText(gradient.Raw);

                    if (!gradients.TryGetValue(key, out IggyGradient shared))
                        gradients[key] = shared = gradient;

                    style.Gradient = shared;
                    break;
                case IggyXmlBitmapFill bitmap:
                    style.Matrix = ReadMatrix(bitmap.Matrix ?? throw new InvalidDataException("IggyXml: a bitmap fill needs a <Matrix>."));
                    style.EndMatrix = bitmap.EndMatrix != null ? ReadMatrix(bitmap.EndMatrix) : new IggyMatrix();
                    style.BitmapId = bitmap.Bitmap;
                    break;
            }
        }

        private static IggyGradient ReadGradient(IggyXmlGradient xml)
        {
            var stops = Items(xml.Stops);

            if (stops.Count > byte.MaxValue)
                throw new InvalidDataException($"IggyXml: a gradient can have 255 stops, found {stops.Count}.");

            var gradient = new IggyGradient() { Raw = ReadRaw(xml.Unknown, new byte[IggyGradient.HEAD_SIZE + IggyGradient.STOP_SIZE * stops.Count + IggyGradient.TAIL_SIZE], "Gradient") };
            gradient.Spread = xml.Spread;
            gradient.Interpolation = xml.Interpolation;
            gradient.StopCount = (byte)stops.Count;
            gradient.FocalPoint = xml.FocalPoint;
            gradient.EndFocalPoint = xml.EndFocalPoint;

            for (int stop = 0; stop < stops.Count; stop++)
            {
                gradient.SetColorRgba(stop, stops[stop].Color);
                gradient.SetEndColorRgba(stop, stops[stop].EndColor ?? 0);
                gradient.SetRatio(stop, stops[stop].Ratio);
                gradient.SetEndRatio(stop, stops[stop].EndRatio ?? 0);
            }

            return gradient;
        }

        internal static byte[] ReadRaw(string unknown, byte[] baseline, string owner)
        {
            byte[] raw = (byte[])baseline.Clone();

            foreach (string run in (unknown ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] values = run.Split(':');
                int at = values.Length == 2 ? int.Parse(values[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture) : -1;
                byte[] bytes = values.Length == 2 ? ParseHex(values[1]) : null;

                if (at < 0 || at + bytes.Length > raw.Length)
                    throw new InvalidDataException($"IggyXml: Unknown run \"{run}\" on <{owner}> does not fit its 0x{raw.Length:X} bytes.");

                Array.Copy(bytes, 0, raw, at, bytes.Length);
            }

            return raw;
        }

        private static IggyMatrix ReadMatrix(IggyXmlMatrix xml)
        {
            return new IggyMatrix() { A = xml.A, B = xml.B, C = xml.C, D = xml.D, Tx = xml.Tx, Ty = xml.Ty };
        }

        private static IggyRect ReadRect(IggyXmlRect xml, string owner)
        {
            if (xml == null)
                throw new InvalidDataException($"IggyXml: <{owner}> needs its rectangle element.");

            return new IggyRect() { XMin = xml.XMin, YMin = xml.YMin, XMax = xml.XMax, YMax = xml.YMax };
        }

        private static float[] ParseFloats(string text, int count)
        {
            float[] values = text.Split(',').Select(value => FloatText.DeserializeFromValue(value.Trim(), null)).ToArray();

            if (values.Length != count)
                throw new InvalidDataException($"IggyXml: expected {count} values, found {values.Length}: {text}");

            return values;
        }

        internal static byte[] ParseHex(string text)
        {
            if (text.Length % 2 != 0)
                throw new InvalidDataException($"IggyXml: hex bytes need an even number of digits: {text}");

            return Enumerable.Range(0, text.Length / 2).Select(i => byte.Parse(text.Substring(2 * i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray();
        }

        //YAX reads an empty list without a containing element as null
        private static List<T> Items<T>(List<T> list) => list ?? new List<T>();

        //A new instance for every value, so the writer never shares a string between two slots
        private static string Own(string text) => text != null ? new string(text.ToCharArray()) : null;
        #endregion
    }

    /// <summary>
    /// Lays out one record. Blocks are appended in the vanilla exporter order. Pointer slots are linked to the object
    /// they point to and resolved in Finish. An object that is already placed is shared, as in vanilla files.
    /// Offsets are file offsets in the writer's layout. <see cref="Field"/> converts a 64-bit struct offset.
    /// </summary>
    internal class RecordWriter
    {
        public IggyLayout Layout { get; }

        private readonly List<byte> data = new List<byte>();
        private readonly List<(int Slot, object Target)> links = new List<(int Slot, object Target)>();
        private readonly Dictionary<object, int> placed = new Dictionary<object, int>(new ReferenceComparer());

        public byte[] Data { get; private set; }
        public SortedDictionary<int, FixupField> Fixups { get; } = new SortedDictionary<int, FixupField>();
        public List<(int Slot, int CharacterId)> References { get; } = new List<(int Slot, int CharacterId)>();
        //The fixup stream encoder gives each struct that holds fixups one descriptor
        public List<(int At, int Size)> Structs { get; } = new List<(int At, int Size)>();

        //Section offset of the block's first byte, so alignments larger than the block alignment hold in the section
        public int Start { get; }

        public RecordWriter(IggyLayout layout, int start = 0)
        {
            if (start % layout.Alignment != 0)
                throw new ArgumentException("RecordWriter: the block must start on the layout's block alignment.");

            Layout = layout;
            Start = start;
        }

        public int Length => data.Count;

        public void Struct(int at, int size) => Structs.Add((at, size));

        public int Field(IggyStruct kind, int at, int offset) => at + Layout.Offset(kind, offset);

        public int AddStruct(IggyStruct kind, byte[] raw) => Add(Layout.FromCanonical(kind, raw));

        /// <summary>Alignment 0 is the layout's block alignment.</summary>
        public int Add(byte[] bytes, int alignment = 0)
        {
            if (alignment == 0)
                alignment = Layout.Alignment;

            data.AddRange(new byte[Utils.CalculatePadding(Start + data.Count, alignment)]);

            int at = data.Count;
            data.AddRange(bytes);
            return at;
        }

        public void Overwrite(int at, byte[] bytes) => Utils.ReplaceRange(data, bytes, at);

        //Its own pointers are self-relative, so they stay right
        public int AddWritten(RecordWriter written)
        {
            int at = Add(written.Data);

            if (Start + at != written.Start)
                throw new InvalidOperationException($"RecordWriter: the block was laid out for 0x{written.Start:X} but lands at 0x{Start + at:X}.");

            foreach (var fixup in written.Fixups)
                Fixups[at + fixup.Key] = fixup.Value;

            foreach (var item in written.Structs)
                Structs.Add((at + item.At, item.Size));

            foreach (var reference in written.References)
                References.Add((at + reference.Slot, reference.CharacterId));

            return at;
        }

        public bool IsPlaced(object item) => placed.ContainsKey(item);

        public int OffsetOf(object item) => placed.TryGetValue(item, out int at) ? at : throw new ArgumentException("RecordWriter.OffsetOf: the object was never added.");

        public int AddOnce(object item, Func<byte[]> bytes, int alignment = 0)
        {
            if (!placed.TryGetValue(item, out int at))
            {
                at = Add(bytes(), alignment);
                placed[item] = at;
            }

            return at;
        }

        public void AddString(string text)
        {
            if (text != null)
                AddOnce(text, () => Deserializer.Utf16Text(text), 2);
        }

        /// <summary>
        /// Link a pointer slot of a block that is already added. The target is an object placed with AddOnce (before or later)
        /// or a boxed int offset. With no target, a slot that stores 0 stays absent (no fixup, as the exporter writes unused
        /// slots). Any other stored value becomes a null pointer (1 with a fixup).
        /// </summary>
        public void Pointer(int slot, object target)
        {
            if (target == null)
            {
                if (!IsZero(slot))
                {
                    Overwrite(slot, Layout.WordBytes(IggyLayout.NULL_POINTER));
                    Fixups[slot] = FixupField.Pointer;
                }

                return;
            }

            Fixups[slot] = FixupField.Pointer;
            links.Add((slot, target));
        }

        //Null keeps the stored value like Pointer
        public void Reference(int slot, int? characterId)
        {
            if (!characterId.HasValue)
            {
                Pointer(slot, null);
                return;
            }

            Fixups[slot] = FixupField.Pointer;
            References.Add((slot, characterId.Value));
        }

        public void Finish()
        {
            data.AddRange(new byte[Utils.CalculatePadding(data.Count, Layout.Alignment)]);

            Data = data.ToArray();

            //IggyMovie.WriteRecord fills these once the record has its place in the movie.
            foreach (var reference in References)
                Array.Clear(Data, reference.Slot, Layout.PointerSize);

            foreach (var link in links)
            {
                int target = link.Target is int offset ? offset : placed.TryGetValue(link.Target, out int at) ? at :
                    throw new InvalidDataException($"RecordWriter: the target of the pointer at 0x{link.Slot:X} was never added.");
                Layout.WritePointer(Data, link.Slot, target);
            }
        }

        private bool IsZero(int at)
        {
            for (int i = 0; i < Layout.PointerSize; i++)
            {
                if (data[at + i] != 0)
                    return false;
            }

            return true;
        }

        private class ReferenceComparer : IEqualityComparer<object>
        {
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }
}
