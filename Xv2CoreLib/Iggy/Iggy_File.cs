using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xv2CoreLib.ABC;
using Xv2CoreLib.BCS;
using Xv2CoreLib.IggyTexture;
using YAXLib;
using YAXLib.Attributes;
using YAXLib.Customization;
using Version = Xv2CoreLib.BCS.Version;

namespace Xv2CoreLib.Iggy
{
    #region Enums
    public enum RecordType : byte
    {
        Shape = 1,
        MorphShape = 2,
        Sprite = 3,
        Bitmap = 4,
        EditText = 6,
        Font = 0x16
    }

    //The SWF tag the bitmap came from. It does not limit the DDS format of the texture.
    public enum SwfBitmapTag : byte
    {
        DefineBits = 6,
        DefineBitsLossless = 20,
        DefineBitsJpeg3 = 35,
        DefineBitsLossless2 = 36
    }

    public enum FixupField : byte
    {
        Pointer = 2,
        Bitfield = 3,
        Swap16 = 4,
        Swap32 = 5,
        Swap64 = 6,
        PlayerPointer = 8,
        RuntimePointer1 = 9,
        RuntimePointer2 = 10,
        RuntimePointer3 = 11,
        OwnerIndex = 12,
        RuntimeByte1 = 13,
        RuntimeByte2 = 14,
        RuntimeByte3 = 15
    }

    public enum IggyStruct
    {
        MovieHeader,
        Bitmap,
        Shape,
        MorphShape,
        ShapeContainer,
        SubShape,
        FillStyle,
        LineStyle,
        Sprite,
        ShowFrame,
        Remove,
        FrameLabel,
        Place,
        Filter,
        ColorMatrixFilter,
        EditText,
        Font,
        Scene,
        RootLabel,
        Export,
        Import,
        ImportFixups,
        AbcBlock,
        StyleListHead
    }

    public enum IggyVertexType : byte
    {
        MoveTo = 1,
        LineTo = 2,
        CurveTo = 3
    }

    public enum IggyFillType : byte
    {
        Solid = 0,
        LinearGradient = 0x10,
        RadialGradient = 0x12,
        FocalGradient = 0x13,
        RepeatingBitmap = 0x40,
        ClippedBitmap = 0x41,
        RepeatingBitmapNoSmoothing = 0x42,
        ClippedBitmapNoSmoothing = 0x43
    }

    //Keep leaves the blend mode of the object as it is
    public enum IggyBlendMode : byte
    {
        Normal = 1, Layer, Multiply, Screen, Lighten, Darken, Add, Subtract, Difference, Invert, Alpha, Erase, Overlay, HardLight,
        Keep = IggyPlace.BLEND_UNCHANGED
    }

    public enum IggyTextAlign : byte
    {
        Left, Right, Center, Justify
    }

    [Flags]
    public enum IggyEditTextFlags : ushort
    {
        WordWrap = 0x1,
        Multiline = 0x2,
        Password = 0x4,
        ReadOnly = 0x8,
        AutoSize = 0x10,
        NoSelect = 0x20,
        Border = 0x40,
        WasStatic = 0x80,
        Html = 0x100,
        UseOutlines = 0x200
    }
    #endregion

    public class IggyFile
    {
        public const uint SIGNATURE = 0xED0A6749;
        public const int HEADER_SIZE = 0x20;
        public const int SECTION_ENTRY_SIZE = 0x10;

        public uint Version { get; set; }
        public byte[] Platform { get; set; }
        public uint SwfVersion { get; set; }
        public byte[] HeaderReserved { get; set; }
        //The game only loads font libraries encrypted, so saving encrypts them again.
        public bool FontLibrary { get; set; }

        public List<IggySection> Sections { get; set; } = new List<IggySection>();

        public IggyLayout Layout => IggyLayout.FromPlatform(Platform);

        #region LoadSave
        [FileLoad]
        public static IggyFile Load(byte[] bytes)
        {
            return new Parser(bytes).iggyFile;
        }

        public static IggyFile Load(string path)
        {
            return Load(File.ReadAllBytes(path));
        }

        [FileSave]
        public byte[] SaveToBytes()
        {
            return new Deserializer(this).bytes;
        }

        public void Save(string path)
        {
            File.WriteAllBytes(path, SaveToBytes());
        }

        public static bool IsIggy(byte[] bytes) => bytes.Length >= 4 && BitConverter.ToUInt32(bytes, 0) == SIGNATURE;
        #endregion

        /// <summary>
        /// The same movie with another pointer size: Bits32 for XV1, Bits64 for XV2. Stale exporter bytes that have no
        /// place in the other layout are dropped. Check the movie with IggyGameSupport.FindProblems first when converting to XV1.
        /// </summary>
        public IggyFile ConvertTo(IggyLayout layout)
        {
            IggyMovieParts parts = Parser.ReadMovie(this, new IggyMovie(this));
            parts.SetLayout(layout);
            return Deserializer.WriteMovie(parts);
        }

        public IggySection MovieSection()
        {
            return Sections.First(section => section.Kind != IggySection.KIND_FIXUPS);
        }

        //Loaded sections are numbered in file order, skipping fixup streams
        public List<IggySection> FixupSections(int loadedIndex)
        {
            return Sections.Where(section => section.Kind == IggySection.KIND_FIXUPS && section.Target == loadedIndex).ToList();
        }
    }

    public class IggySection
    {
        public const byte KIND_FIXUPS = 0;

        public const byte KIND_MOVIE = 1;

        public byte Kind { get; set; }
        public byte Flags { get; set; }
        public byte Target { get; set; }
        public byte Extra { get; set; }

        public byte[] Data { get; set; }
    }

    public class FixupDescriptor
    {
        public int Size { get; set; }
        public List<KeyValuePair<int, FixupField>> Fields { get; set; } = new List<KeyValuePair<int, FixupField>>();

        public bool SameAs(FixupDescriptor other) => Size == other.Size && Fields.SequenceEqual(other.Fields);
    }

    /// <summary>
    /// Struct layout for one pointer size. XV2 uses 64-bit Iggy files, XV1 32-bit ones. The structs are the same C structs,
    /// so each one is described once as a field list and the offsets come from the pointer size and natural alignment.
    /// The model always keeps struct bytes (Raw) in the 64-bit layout. Readers and writers convert with
    /// <see cref="ToCanonical"/> and <see cref="FromCanonical"/>, so every byte of a 32-bit struct, padding included, survives.
    /// </summary>
    public sealed class IggyLayout
    {
        public const long NULL_POINTER = 1;

        //WORD is pointer-sized but not a self-relative pointer, so it has no fixup
        private const int POINTER = -1, WORD = -2;

        private static readonly int[] RecordHead = { 1, 1, 2, WORD, POINTER, WORD };
        private static readonly int[] ShapeHead = Concat(RecordHead, new[] { 16 }, Container());

        private static readonly Dictionary<IggyStruct, int[]> Definitions = new Dictionary<IggyStruct, int[]>()
        {
            { IggyStruct.MovieHeader, new[] { POINTER, POINTER, POINTER, POINTER, POINTER, POINTER, 16, 4, 4, 4, 4, 4, 4, 4, 4, WORD, WORD, POINTER, POINTER, 4, 4, POINTER, POINTER, POINTER, POINTER, 4, 4, 4, 4 } },
            { IggyStruct.Bitmap, Concat(RecordHead, new[] { 2, 2, 1, 1, 2, WORD, 4, 4, 4, 4, WORD, POINTER, 4 }) },
            { IggyStruct.Shape, ShapeHead },
            { IggyStruct.MorphShape, Concat(ShapeHead, new[] { 2, POINTER, 16, 16 }) },
            { IggyStruct.ShapeContainer, Container() },
            { IggyStruct.SubShape, new[] { 16, POINTER, 4, POINTER, POINTER, POINTER, 1 } },
            { IggyStruct.FillStyle, FillStyle() },
            { IggyStruct.LineStyle, Concat(FillStyle(), new[] { 4, 4, 4, 1, 1, 1, 1 }) },
            { IggyStruct.Sprite, Concat(RecordHead, new[] { POINTER, 2, 2, WORD, POINTER, POINTER }) },
            { IggyStruct.ShowFrame, new[] { POINTER, 1 } },
            { IggyStruct.Remove, new[] { POINTER, 1, 1, 2, POINTER } },
            { IggyStruct.FrameLabel, new[] { POINTER, 1, 1, POINTER } },
            { IggyStruct.Place, new[] { POINTER, 1, 1, 1, 1, 4, 24, 2, POINTER, 2, 2, POINTER, POINTER, POINTER, POINTER } },
            { IggyStruct.Filter, new[] { 4, 4, 4, 4, 4, 4, 4 } },
            { IggyStruct.ColorMatrixFilter, new[] { 1, POINTER } },
            { IggyStruct.EditText, Concat(RecordHead, new[] { 16, 2, 2, POINTER, 4, 2, 2, 2, 2, 2, 2, 1, POINTER, POINTER }) },
            { IggyStruct.Font, Concat(RecordHead, new[] { 2, 2, 2, 2, 1, 1, 1, 1, POINTER, POINTER, POINTER, 4, 16, POINTER, WORD, WORD, WORD, POINTER }) },
            { IggyStruct.Scene, new[] { POINTER, WORD } },
            { IggyStruct.RootLabel, new[] { POINTER, WORD } },
            { IggyStruct.Export, new[] { WORD, POINTER, 4 } },
            { IggyStruct.Import, new[] { POINTER, POINTER, 4 } },
            { IggyStruct.ImportFixups, new[] { POINTER, 4 } },
            { IggyStruct.AbcBlock, new[] { POINTER, 4 } },
            { IggyStruct.StyleListHead, new[] { 4 } }
        };

        private static readonly Dictionary<IggyStruct, (int Size64, int Size32)> SizeOverrides = new Dictionary<IggyStruct, (int, int)>()
        {
            //Filters are a union of SWF filter structs. Drop shadow and glow hold no pointers, so their bytes do not move.
            { IggyStruct.Filter, (0x38, 0x2C) },
            { IggyStruct.ColorMatrixFilter, (0x38, 0x2C) },
            //The bytes after the font name are stale, so only the total sizes are known
            { IggyStruct.Font, (0x160, 0xD8) },
            //The bytecode follows the size field right away
            { IggyStruct.AbcBlock, (0xC, 0x8) },
            //The styles after the count start at the pointer alignment
            { IggyStruct.StyleListHead, (8, 4) }
        };

        //Built from Definitions, so they are declared after it
        public static readonly IggyLayout Bits64 = new IggyLayout(8);
        public static readonly IggyLayout Bits32 = new IggyLayout(4);

        private static int[] Container() => new[] { WORD, 2, 1, WORD, POINTER };

        private static int[] FillStyle() => new[] { 1, WORD, 24, 24, POINTER };

        private static int[] Concat(params int[][] parts) => parts.SelectMany(part => part).ToArray();

        //The exporter starts some blocks on 8 bytes even in 32-bit files
        public const int TABLE_ALIGNMENT = 8;

        public int PointerSize { get; }
        public int Alignment => PointerSize;
        public byte[] Platform => new byte[] { 1, (byte)(PointerSize * 8), 1, 0 };
        public Version Game => this == Bits32 ? Version.XV1 : Version.XV2;

        //Indexed by IggyStruct. offsets[kind][canonical offset] is the file offset, for every offset up to the 64-bit size.
        private readonly int[] sizes;
        private readonly int[][] offsets;
        private readonly List<(int Canonical, int File, int Length)>[] segments;

        private IggyLayout(int pointerSize)
        {
            PointerSize = pointerSize;
            int count = Definitions.Count;
            sizes = new int[count];
            offsets = new int[count][];
            segments = new List<(int, int, int)>[count];

            foreach (var definition in Definitions)
            {
                SizeOverrides.TryGetValue(definition.Key, out var size);
                var canonical = Place(definition.Value, 8, size.Size64);
                var file = Place(definition.Value, pointerSize, pointerSize == 8 ? size.Size64 : size.Size32);
                int kind = (int)definition.Key;
                sizes[kind] = file.Size;
                segments[kind] = MatchFields(canonical, file);
                offsets[kind] = Enumerable.Range(0, canonical.Size + 1).Select(offset => FindOffset(segments[kind], file.Size, offset)).ToArray();
            }
        }

        public static IggyLayout FromPlatform(byte[] platform)
        {
            foreach (IggyLayout layout in new[] { Bits64, Bits32 })
            {
                if (platform.SequenceEqual(layout.Platform))
                    return layout;
            }

            throw new InvalidDataException($"IggyLayout: only little endian 64-bit (XV2) and 32-bit (XV1) .iggy files are supported (platform {string.Join(", ", platform)}).");
        }

        public static IggyLayout FromGame(Version game)
        {
            switch (game)
            {
                case Version.XV1:
                    return Bits32;
                case Version.XV2:
                    return Bits64;
                default:
                    throw new InvalidDataException($"IggyXml: unknown game version {game}.");
            }
        }

        public int Size(IggyStruct kind) => sizes[(int)kind];

        /// <summary>64-bit layout offsets of the self-relative pointers of a struct.</summary>
        public static int[] PointerSlots(IggyStruct kind)
        {
            int[] definition = Definitions[kind];
            var fields = Place(definition, 8, 0).Fields;
            return Enumerable.Range(0, definition.Length).Where(index => definition[index] == POINTER).Select(index => fields[index].Start).ToArray();
        }

        /// <summary>
        /// File offset of a 64-bit struct offset. An offset that has no bytes in this layout (the high half of a pointer,
        /// padding, the struct end) gives the start of the next field, so struct ends and variable sizes map too.
        /// </summary>
        public int Offset(IggyStruct kind, int canonical) => offsets[(int)kind][canonical];

        private static int FindOffset(List<(int Canonical, int File, int Length)> segments, int size, int canonical)
        {
            foreach (var segment in segments)
            {
                if (canonical < segment.Canonical)
                    return segment.File;

                if (canonical < segment.Canonical + segment.Length)
                    return segment.File + canonical - segment.Canonical;
            }

            return canonical == 0 ? 0 : size;
        }

        public byte[] ToCanonical(IggyStruct kind, byte[] data, int at, int canonicalLength)
        {
            int fileLength = Offset(kind, canonicalLength);

            if (at < 0 || at + fileLength > data.Length)
                throw new InvalidDataException($"IggyLayout: {kind} at 0x{at:X} ends outside the section.");

            if (PointerSize == 8)
                return data.GetRange(at, canonicalLength);

            byte[] result = new byte[canonicalLength];

            foreach (var segment in segments[(int)kind])
            {
                int length = Math.Min(segment.Length, canonicalLength - segment.Canonical);

                if (length > 0)
                    Array.Copy(data, at + segment.File, result, segment.Canonical, length);
            }

            return result;
        }

        //A shorter raw (a place command) gives the matching file size
        public byte[] FromCanonical(IggyStruct kind, byte[] raw)
        {
            if (PointerSize == 8)
                return raw;

            byte[] result = new byte[Offset(kind, raw.Length)];

            foreach (var segment in segments[(int)kind])
            {
                int length = Math.Min(segment.Length, Math.Min(raw.Length - segment.Canonical, result.Length - segment.File));

                if (length > 0)
                    Array.Copy(raw, segment.Canonical, result, segment.File, length);
            }

            return result;
        }

        public int? ReadPointer(byte[] data, int slot)
        {
            long value = ReadWord(data, slot);
            return value == NULL_POINTER ? (int?)null : (int)(slot + value);
        }

        public void WritePointer(byte[] data, int slot, int? target)
        {
            Utils.ReplaceRange(data, WordBytes(target.HasValue ? target.Value - (long)slot : NULL_POINTER), slot);
        }

        public long ReadWord(byte[] data, int at) => PointerSize == 8 ? BitConverter.ToInt64(data, at) : BitConverter.ToInt32(data, at);

        public byte[] WordBytes(long value) => PointerSize == 8 ? BitConverter.GetBytes(value) : BitConverter.GetBytes(checked((int)value));

        public int Align(int value) => value + Utils.CalculatePadding(value, Alignment);

        private static (int Size, List<(int Start, int Length)> Fields) Place(int[] fields, int pointerSize, int size)
        {
            var result = new List<(int Start, int Length)>();
            int offset = 0;
            int structAlignment = 1;

            foreach (int field in fields)
            {
                int length = field < 0 ? pointerSize : field;
                int alignment = field < 0 ? pointerSize : field <= 8 ? field : 4;
                offset += Utils.CalculatePadding(offset, alignment);
                result.Add((offset, length));
                offset += length;
                structAlignment = Math.Max(structAlignment, alignment);
            }

            return (size > 0 ? size : offset + Utils.CalculatePadding(offset, structAlignment), result);
        }

        //Each field maps to the same field. The padding before a field, and the tail after the last field, map to the padding
        //at the same place in the other layout, as far as both have bytes. Pointer slots map their low 4 bytes.
        private static List<(int, int, int)> MatchFields((int Size, List<(int Start, int Length)> Fields) canonical, (int Size, List<(int Start, int Length)> Fields) file)
        {
            var segments = new List<(int, int, int)>();
            int canonicalEnd = 0, fileEnd = 0;

            for (int i = 0; i <= canonical.Fields.Count; i++)
            {
                int canonicalStart = i < canonical.Fields.Count ? canonical.Fields[i].Start : canonical.Size;
                int fileStart = i < file.Fields.Count ? file.Fields[i].Start : file.Size;
                int gap = Math.Min(canonicalStart - canonicalEnd, fileStart - fileEnd);

                if (gap > 0)
                    segments.Add((canonicalEnd, fileEnd, gap));

                if (i == canonical.Fields.Count)
                    break;

                segments.Add((canonicalStart, fileStart, Math.Min(canonical.Fields[i].Length, file.Fields[i].Length)));
                canonicalEnd = canonicalStart + canonical.Fields[i].Length;
                fileEnd = fileStart + file.Fields[i].Length;
            }

            return segments;
        }
    }

    /// <summary>
    /// What a movie uses that the other game does not provide. Both games use the same .iggy format (0x900), so the
    /// differences are in what each game gives the movie: the libraries it opens, the ExternalInterface functions it
    /// answers and the fonts it maps.
    /// </summary>
    public static class IggyGameSupport
    {
        private static readonly string[] Xv1Libraries =
        {
            "../../../MENU/COMMON/swf/CMN_MENU_BATTLE.swf", "../../../msg/sysfont01.swf", "../../../msg/sysfont02.swf", "../../../msg/sysfont03.swf",
            "../../COMMON/swf/CMN_CHART.swf", "../../COMMON/swf/CMN_MENU.swf", "../../COMMON/swf/CMN_PRESET_PLT.swf", "../../TENKAICHI_ICON/swf/TENKAICHI_ICON.swf"
        };

        private static readonly string[] Xv2Libraries =
        {
            "../../../MENU/COMMON/swf/CMN_MENU_BATTLE.swf", "../../../TTL_MENU/COMMON_TTL/swf/COMMON_TTL.swf", "../../../TTL_MENU/COMMON_TTL/swf/COMMON_TTL_MENU.swf",
            "../../../msg/sysfont01.swf", "../../../msg/sysfont03.swf", "../../COMMON/swf/CMN_CHART.swf", "../../COMMON/swf/CMN_CMNWIN.swf",
            "../../COMMON/swf/CMN_PRESET_PLT.swf", "../../COMMON/swf/CMN_QUEST.swf", "../../COMMON/swf/CMN_RANKING.swf", "../../COMMON/swf/CMN_XVS.swf",
            "../../TENKAICHI_ICON/swf/TENKAICHI_ICON.swf"
        };

        private static readonly string[] Xv2OnlyCalls =
        {
            "dialog_close_nodecide", "dialog_restore_controller_defaults", "dialog_restore_graphics_defaults", "entering_name_input_mode",
            "EnvironmentGetLanguageType", "EnvironmentGetPlatformType", "EnvironmentGetRegionType", "EnvironmentIsFreemium", "option_accessibility",
            "option_floats", "request_menu_apply", "request_menu_quit", "resolution_select_change", "update_navbar"
        };

        private static readonly string[] Xv1OnlyCalls = { "option_controller", "send_guide_info_for_controllers" };

        //The XV1 game loads textures with its own DDS reader, so only the formats of vanilla textures are known to work
        private static bool IsVanillaFormat((int Width, int Height, string FourCC, int Bits) header)
        {
            switch (header.FourCC)
            {
                case "DXT1":
                case "DXT5":
                    return true;
                case IggyTextureFile.UNCOMPRESSED_FOURCC:
                    return header.Bits == 32 || header.Bits == 8;
                default:
                    return false;
            }
        }

        public static string GetGameName(Version game) => game == Version.XV1 ? "Xenoverse 1" : "Xenoverse 2";

        /// <summary>Plain text lines, one per problem. Empty when the movie uses nothing the target game lacks.</summary>
        public static List<string> FindProblems(IggyFile file, IEnumerable<IggyTextureFile> textures, Version game)
        {
            bool toXv1 = game == Version.XV1;
            string[] libraries = toXv1 ? Xv1Libraries : Xv2Libraries;
            string[] otherCalls = toXv1 ? Xv2OnlyCalls : Xv1OnlyCalls;
            string gameName = GetGameName(game);
            var problems = new List<string>();
            var movie = new IggyMovie(file);
            var records = movie.ReadRecords();

            foreach (var import in movie.GetImports().Where(import => !libraries.Contains(import.Path, StringComparer.OrdinalIgnoreCase)))
                problems.Add($"Imports the library {import.Path}. {gameName} does not open it, so the movie does not load.");

            var fontClasses = libraries.Where(path => path.Contains("/msg/")).Select(System.IO.Path.GetFileNameWithoutExtension).ToList();

            foreach (string fontClass in records.OfType<IggyEditText>().Select(text => text.FontClass).Where(name => name != null && name.StartsWith("sysfont")).Distinct())
            {
                if (!fontClasses.Contains(fontClass))
                    problems.Add($"Edit texts use the font {fontClass}. {gameName} has no font library with that name.");
            }

            byte[] abc = movie.GetAbc();

            if (abc != null)
            {
                foreach (string name in Abc.Read(abc).Strings.Where(otherCalls.Contains).Distinct())
                    problems.Add($"The code names the ExternalInterface function \"{name}\". Only the other game answers it.");
            }

            if (toXv1)
            {
                //XV2 maps placeholder fonts such as "Noto Mono" to the language font. XV1 has no such mapping.
                foreach (IggyFont font in records.OfType<IggyFont>().Where(font => font.Glyphs.Count == 0))
                    problems.Add($"Font {font.CharacterId} \"{font.Name}\" has no glyphs. Xenoverse 2 maps it to a game font, Xenoverse 1 does not, so its text is not drawn.");

                int gradients = records.OfType<IggyShape>().SelectMany(shape => shape.SubShapes.Concat(shape.EndSubShapes ?? new List<IggySubShape>()))
                    .SelectMany(sub => (sub.Fills ?? new List<IggyFillStyle>()).Concat(sub.Lines ?? new List<IggyLineStyle>()))
                    .Count(style => style.Type == IggyFillType.RadialGradient || style.Type == IggyFillType.FocalGradient);

                if (gradients > 0)
                    problems.Add($"{gradients} radial gradient fills. Iggy 1.2.33 has the code, but no Xenoverse 1 movie uses one, so they are not tested.");
            }

            foreach (IggyTextureEntry entry in textures.Where(texture => texture != null).SelectMany(texture => texture.Entries).Where(entry => entry.Data?.Length > 0))
            {
                var header = IggyTextureFile.ReadDdsHeader(entry.Data);

                if (header == null || !IsVanillaFormat(header.Value))
                    problems.Add($"Texture {entry.TextureId} is {IggyTextureFile.GetFormatName(header)}. {IggyTextureFile.VANILLA_FORMATS}");
            }

            return problems;
        }
    }

    /// <summary>
    /// The movie section (loaded section 0) with its fixups. All pointers are self-relative and listed in the fixup stream.
    /// To edit the movie, change the parts from <see cref="ReadParts"/> and write them back with <see cref="Save"/>.
    /// </summary>
    public class IggyMovie
    {
        //64-bit layout offsets. IggyLayout maps them for 32-bit files.
        public const int HEADER_DICTIONARY = 0x00;
        //8-bit string, empty in vanilla files
        public const int HEADER_STRING = 0x08;
        public const int HEADER_ROOT = 0x10;
        public const int HEADER_ROOT_LAST = 0x18;
        public const int HEADER_ROOT_LABELS = 0x20;
        public const int HEADER_SCENES = 0x28;
        //Stage rectangle as 4 int32 in pixels
        public const int HEADER_STAGE = 0x30;
        public const int HEADER_DICTIONARY_COUNT = 0x40;
        public const int HEADER_ROOT_DEPTH_COUNT = 0x48;
        public const int HEADER_ROOT_LABEL_COUNT = 0x4C;
        public const int HEADER_SCENE_COUNT = 0x50;
        public const int HEADER_BACKGROUND = 0x54;
        public const int HEADER_FRAME_RATE = 0x58;
        public const int HEADER_IMPORTS = 0x70;
        //Null in all vanilla files
        public const int HEADER_NULL_SLOT_78 = 0x78;
        public const int HEADER_IMPORT_COUNT = 0x80;
        public const int HEADER_IMPORT_FIXUPS = 0x88;
        public const int HEADER_NULL_SLOT_90 = 0x90;
        public const int HEADER_ABC = 0x98;
        public const int HEADER_EXPORTS = 0xA0;
        public const int HEADER_EXPORT_COUNT = 0xB0;

        private readonly IggyFile iggyFile;

        //Data is in this layout. Header constants above and record Raw bytes are 64-bit layout offsets.
        public IggyLayout Layout { get; }
        public byte[] Data { get; private set; }
        public SortedDictionary<int, FixupField> Fixups { get; private set; }

        public IggyMovie(IggyFile file)
        {
            iggyFile = file;
            Layout = file.Layout;
            LoadSection();
        }

        private void LoadSection()
        {
            Data = (byte[])iggyFile.MovieSection().Data.Clone();
            Fixups = new SortedDictionary<int, FixupField>();

            foreach (IggySection section in iggyFile.FixupSections(0))
            {
                foreach (var fixup in Parser.ReadFixups(section.Data, Layout.PointerSize))
                    Fixups[fixup.Key] = fixup.Value;
            }
        }

        private int HeaderOffset(int field) => Layout.Offset(IggyStruct.MovieHeader, field);

        private int Field(IggyStruct kind, int at, int field) => at + Layout.Offset(kind, field);

        #region Read
        /// <summary>The movie header in the 64-bit layout, so the HEADER_ offsets work for both games.</summary>
        public byte[] ReadHeader() => Layout.ToCanonical(IggyStruct.MovieHeader, Data, 0, IggyLayout.Bits64.Size(IggyStruct.MovieHeader));

        public IggyRect Stage => IggyMovieParts.ReadStage(ReadHeader());

        public float FrameRate => BitConverter.ToSingle(ReadHeader(), HEADER_FRAME_RATE);

        /// <summary>Record offsets by character ID (null for a free slot).</summary>
        public int?[] GetDictionary()
        {
            int start = Layout.ReadPointer(Data, HeaderOffset(HEADER_DICTIONARY)).Value;
            var result = new int?[BitConverter.ToInt32(Data, HeaderOffset(HEADER_DICTIONARY_COUNT))];

            for (int i = 0; i < result.Length; i++)
                result[i] = Layout.ReadPointer(Data, start + Layout.PointerSize * i);

            return result;
        }

        /// <summary>Record offset -> character ID.</summary>
        public Dictionary<int, int> GetRecordIds()
        {
            var result = new Dictionary<int, int>();
            int?[] dictionary = GetDictionary();

            for (int i = 0; i < dictionary.Length; i++)
            {
                if (dictionary[i].HasValue)
                    result[dictionary[i].Value] = i;
            }

            return result;
        }

        public List<int> GetRecordsOfType(RecordType recordType)
        {
            return GetRecordIds().Where(record => (RecordType)Data[record.Key] == recordType).Select(record => record.Value).OrderBy(id => id).ToList();
        }

        /// <summary>Character ID -> byte range. A record owns the bytes up to the next record.</summary>
        public Dictionary<int, (int Start, int End)> GetRecordRegions() => GetRecordRegions(GetRecordIds());

        private Dictionary<int, (int Start, int End)> GetRecordRegions(Dictionary<int, int> recordIds)
        {
            var records = recordIds.OrderBy(record => record.Key).ToList();
            var result = new Dictionary<int, (int Start, int End)>();

            for (int i = 0; i < records.Count; i++)
                result[records[i].Value] = (records[i].Key, i + 1 < records.Count ? records[i + 1].Key : Layout.ReadPointer(Data, HeaderOffset(HEADER_ROOT)).Value);

            return result;
        }

        /// <summary>AS3 linkage: (class name, character ID). ID 0 is the main timeline.</summary>
        public List<(string Name, int CharacterId)> GetExports()
        {
            //Null in movies without ActionScript (XV1 TENKAICHI_NAME)
            int? start = Layout.ReadPointer(Data, HeaderOffset(HEADER_EXPORTS));
            var result = new List<(string Name, int CharacterId)>();

            for (int i = 0; start.HasValue && i < BitConverter.ToInt32(Data, HeaderOffset(HEADER_EXPORT_COUNT)); i++)
            {
                int entry = start.Value + Layout.Size(IggyStruct.Export) * i;
                result.Add((Data.ReadStringUTF16(Layout.ReadPointer(Data, Field(IggyStruct.Export, entry, 8)).Value), BitConverter.ToInt32(Data, Field(IggyStruct.Export, entry, 0x10))));
            }

            return result;
        }

        public List<(string Path, int SymbolCount)> GetImports()
        {
            int? start = Layout.ReadPointer(Data, HeaderOffset(HEADER_IMPORTS));
            var result = new List<(string Path, int SymbolCount)>();

            for (int i = 0; start.HasValue && i < BitConverter.ToInt32(Data, HeaderOffset(HEADER_IMPORT_COUNT)); i++)
            {
                int entry = start.Value + Layout.Size(IggyStruct.Import) * i;
                result.Add((Data.ReadStringUTF16(Layout.ReadPointer(Data, entry).Value), BitConverter.ToInt32(Data, Field(IggyStruct.Import, entry, 0x10))));
            }

            return result;
        }

        public IggyRecord ReadRecord(int characterId)
        {
            var ids = GetRecordIds();
            var region = GetRecordRegions(ids)[characterId];
            return Parser.ReadRecord(new RecordReader(this, region.Start, region.End, ids));
        }

        /// <summary>Every record in ID order. Reads the dictionary once.</summary>
        public List<IggyRecord> ReadRecords()
        {
            var ids = GetRecordIds();
            return GetRecordRegions(ids).OrderBy(region => region.Key)
                .Select(region => Parser.ReadRecord(new RecordReader(this, region.Value.Start, region.Value.End, ids))).ToList();
        }

        public List<IggyTimelineCommand> ReadRootTimeline()
        {
            int start = Layout.ReadPointer(Data, HeaderOffset(HEADER_ROOT)).Value;
            return Parser.ReadTimeline(new RecordReader(this, start, Data.Length, GetRecordIds()), start);
        }

        /// <summary>Null for a movie without ActionScript.</summary>
        public byte[] GetAbc()
        {
            int? start = Layout.ReadPointer(Data, HeaderOffset(HEADER_ABC));
            return start.HasValue ? Data.GetRange(start.Value + Layout.Size(IggyStruct.AbcBlock), BitConverter.ToInt32(Data, Field(IggyStruct.AbcBlock, start.Value, 8))) : null;
        }
        #endregion

        #region Write
        /// <summary>The movie as typed parts. Change them and write them back with <see cref="Save"/>.</summary>
        public IggyMovieParts ReadParts() => Parser.ReadMovie(iggyFile, this);

        /// <summary>Write the parts into the IggyFile. Data and Fixups then hold the written section.</summary>
        public void Save(IggyMovieParts parts)
        {
            iggyFile.Sections = Deserializer.WriteMovie(parts).Sections;
            LoadSection();
        }

        //Startup exceptions are fatal in DBXV2, so every export must name a class in the ABC, as in all vanilla movies
        internal static void CheckExports(byte[] abc, IEnumerable<string> names)
        {
            if (abc == null)
                throw new InvalidDataException("IggyMovie: exports need ActionScript, but the movie has none.");

            var classes = new HashSet<string>(Abc.GetClassNames(abc));
            var missing = names.Where(name => !classes.Contains(name)).ToList();

            if (missing.Count > 0)
                throw new InvalidDataException($"IggyMovie: exports without an ABC class: {string.Join(", ", missing)}");
        }

        internal static void CheckAbcVersion(byte[] abc)
        {
            if (abc.Length < 4 || abc[0] != 0x10 || abc[1] != 0 || abc[2] != 0x2E || abc[3] != 0)
                throw new ArgumentException("IggyMovie: ABC must start with minor 16, major 46.");
        }
        #endregion
    }

    /// <summary>
    /// The whole movie section as typed parts. <see cref="Parser.ReadMovie"/> follows the pointers, so it reads any valid layout.
    /// <see cref="Deserializer.WriteMovie"/> lays the section out in the vanilla exporter order and encodes the fixups like the
    /// exporter, so a vanilla movie is written back byte-identical. Header and records are kept in the 64-bit layout.
    /// </summary>
    public class IggyMovieParts
    {
        internal static readonly int[] HeaderPointers = IggyLayout.PointerSlots(IggyStruct.MovieHeader);

        public uint Version { get; set; }
        public IggyLayout Layout { get; set; } = IggyLayout.Bits64;
        public uint SwfVersion { get; set; }
        public byte[] HeaderReserved { get; set; }
        public bool FontLibrary { get; set; }

        public byte[] Header { get; set; }
        public int DictionarySize { get; set; }
        public List<IggyRecord> Records { get; set; } = new List<IggyRecord>();
        public List<IggyTimelineCommand> RootTimeline { get; set; } = new List<IggyTimelineCommand>();
        public List<(string Name, long Frame)> Scenes { get; set; } = new List<(string Name, long Frame)>();
        public byte[] HeaderString { get; set; } = new byte[0];
        public List<IggyExport> Exports { get; set; } = new List<IggyExport>();
        public byte[] Abc { get; set; }
        //Bytes from the ABC end to the next table: the block alignment, sometimes one more block of zero bytes, and in two
        //vanilla font libraries stale exporter bytes
        public byte[] AbcPadding { get; set; } = new byte[0];
        public List<string> Imports { get; set; } = new List<string>();
        //The exporter's table order cannot be derived, so it is kept. Null makes the writer build one.
        public List<FixupDescriptor> FixupDescriptors { get; set; }

        /// <summary>
        /// Write the movie with another pointer size. The exporter's descriptor table and the
        /// padding after the ABC belong to the old layout, so the writer builds them again.
        /// </summary>
        public void SetLayout(IggyLayout layout)
        {
            if (layout == Layout)
                return;

            Layout = layout;
            FixupDescriptors = null;
            AbcPadding = Abc != null ? new byte[GetAbcAlignment(layout, Abc.Length)] : new byte[0];
        }

        public static int GetAbcAlignment(IggyLayout layout, int abcLength) => Utils.CalculatePadding(layout.Size(IggyStruct.AbcBlock) + abcLength, layout.Alignment);

        /// <summary>
        /// Replace the ActionScript 3 bytecode. The bytes after the alignment stay. Two vanilla font libraries have stale
        /// bytes in the alignment padding, so they stay too when the alignment keeps its size.
        /// </summary>
        public void SetAbc(byte[] abc)
        {
            int oldAlignment = Abc != null ? GetAbcAlignment(Layout, Abc.Length) : 0;
            int newAlignment = GetAbcAlignment(Layout, abc.Length);
            byte[] alignment = oldAlignment == newAlignment ? AbcPadding.GetRange(0, oldAlignment) : new byte[newAlignment];
            AbcPadding = alignment.Concat(AbcPadding.Skip(oldAlignment)).ToArray();
            Abc = abc;
        }

        internal static IggyRect ReadStage(byte[] header)
        {
            return new IggyRect()
            {
                XMin = BitConverter.ToInt32(header, IggyMovie.HEADER_STAGE),
                YMin = BitConverter.ToInt32(header, IggyMovie.HEADER_STAGE + 4),
                XMax = BitConverter.ToInt32(header, IggyMovie.HEADER_STAGE + 8),
                YMax = BitConverter.ToInt32(header, IggyMovie.HEADER_STAGE + 12)
            };
        }
    }

    public class IggyExport
    {
        public string Name { get; set; }
        public int CharacterId { get; set; }
        //Stale exporter bytes in one vanilla font library, 0 in the others
        public uint Unknown14 { get; set; }
    }

    #region Records
    /// <summary>
    /// Each fixed-size part keeps its file bytes in Raw, so fields that are not decoded (and stale exporter bytes)
    /// are written back as they were. Pointers are rebuilt by the writer.
    /// </summary>
    public abstract class IggyRecord
    {
        public byte[] Raw { get; set; }

        public RecordType Type => (RecordType)Raw[0];

        //IggyMovie.WriteRecord finds the record to replace by this ID, so it is read-only.
        public ushort CharacterId => BitConverter.ToUInt16(Raw, 2);

        //The usual head bytes that the XML Unknown runs are relative to. +1 is the owner library index, 0xFF in a player.
        internal static byte[] Baseline(int size, RecordType type)
        {
            byte[] baseline = new byte[size];
            baseline[0] = (byte)type;
            baseline[1] = 0xFF;
            Utils.ReplaceRange(baseline, BitConverter.GetBytes(IggyLayout.NULL_POINTER), 0x10);
            return baseline;
        }
    }

    public class IggyBitmap : IggyRecord
    {
        //Authored (stage) size in pixels, not the DDS size
        public short Width { get => BitConverter.ToInt16(Raw, 0x20); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x20); }
        public short Height { get => BitConverter.ToInt16(Raw, 0x22); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x22); }
        public byte Channels { get => Raw[0x24]; set => Raw[0x24] = value; }
        public SwfBitmapTag SourceTag { get => (SwfBitmapTag)Raw[0x25]; set => Raw[0x25] = (byte)value; }
        public float UScale { get => BitConverter.ToSingle(Raw, 0x30); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x30); }
        public float VScale { get => BitConverter.ToSingle(Raw, 0x34); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x34); }

        /// <param name="ordinal">Index of this bitmap among the bitmap records of the movie.</param>
        public static IggyBitmap Create(ushort characterId, ushort width, ushort height, SwfBitmapTag sourceTag, int ordinal)
        {
            if (!Enum.IsDefined(typeof(SwfBitmapTag), sourceTag))
                throw new ArgumentException($"IggyBitmap.Create: unknown source tag {sourceTag}.");

            var bitmap = new IggyBitmap() { Raw = new byte[IggyLayout.Bits64.Size(IggyStruct.Bitmap)] };
            byte[] record = bitmap.Raw;
            record[0] = (byte)RecordType.Bitmap;
            Utils.ReplaceRange(record, BitConverter.GetBytes(characterId), 2);
            Utils.ReplaceRange(record, BitConverter.GetBytes(IggyLayout.NULL_POINTER), 0x10);
            bitmap.Width = (short)width;
            bitmap.Height = (short)height;
            //Vanilla files have 3 for DefineBitsLossless and 4 for the other source tags. The runtime only tests it for 4 (alpha).
            bitmap.Channels = sourceTag == SwfBitmapTag.DefineBitsLossless ? (byte)3 : (byte)4;
            bitmap.SourceTag = sourceTag;
            //It is not a texture ID
            Utils.ReplaceRange(record, BitConverter.GetBytes((ushort)(((ordinal & 0xF) << 12) | 5)), 0x26);
            bitmap.UScale = 1;
            bitmap.VScale = 1;
            Utils.ReplaceRange(record, BitConverter.GetBytes(IggyLayout.NULL_POINTER), 0x48);
            return bitmap;
        }
    }

    /// <summary>Sizes and margins are in twips.</summary>
    public class IggyEditText : IggyRecord
    {
        public IggyRect Bounds { get => IggyRect.Read(Raw, 0x20); set => value.Write(Raw, 0x20); }
        public IggyEditTextFlags Flags { get => (IggyEditTextFlags)BitConverter.ToUInt16(Raw, 0x30); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes((ushort)value), 0x30); }
        //0 in DBXV2, which names the font with FontClass instead
        public ushort FontId { get => BitConverter.ToUInt16(Raw, 0x32); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x32); }
        public uint ColorRgba { get => BitConverter.ToUInt32(Raw, 0x40); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x40); }
        public ushort FontHeight { get => BitConverter.ToUInt16(Raw, 0x44); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x44); }
        public ushort MaxLength { get => BitConverter.ToUInt16(Raw, 0x46); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x46); }
        public ushort LeftMargin { get => BitConverter.ToUInt16(Raw, 0x48); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x48); }
        public ushort RightMargin { get => BitConverter.ToUInt16(Raw, 0x4A); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x4A); }
        public ushort Indent { get => BitConverter.ToUInt16(Raw, 0x4C); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x4C); }
        public short Leading { get => BitConverter.ToInt16(Raw, 0x4E); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x4E); }
        public byte Align { get => Raw[0x50]; set => Raw[0x50] = value; }

        public string FontClass { get; set; }
        //AS1/2 variable name. Never set in vanilla files.
        public string VariableName { get; set; }
        //HTML when the Html flag is set
        public string Text { get; set; }

        /// <summary>
        /// A new edit text with the flags DBXV2 movies use (HTML, read only, no select, use outlines), a 20 px font and the
        /// text as HTML. fontClass names a font exported by an imported library, for example sysfont01.
        /// </summary>
        public static IggyEditText Create(ushort characterId, string fontClass, IggyRect bounds, string html)
        {
            var text = new IggyEditText() { Raw = new byte[IggyLayout.Bits64.Size(IggyStruct.EditText)], FontClass = fontClass, Text = html };
            text.Raw[0] = (byte)RecordType.EditText;
            Utils.ReplaceRange(text.Raw, BitConverter.GetBytes(characterId), 2);
            Utils.ReplaceRange(text.Raw, BitConverter.GetBytes(IggyLayout.NULL_POINTER), 0x10);
            text.Bounds = bounds;
            text.Flags = IggyEditTextFlags.Html | IggyEditTextFlags.ReadOnly | IggyEditTextFlags.NoSelect | IggyEditTextFlags.UseOutlines;
            text.ColorRgba = 0xFFFFFFFF;
            text.FontHeight = 0x190;
            return text;
        }
    }

    /// <summary>
    /// Fonts in ui\iggy movies are named placeholders. The real glyphs are in the font libraries
    /// data\system\iggy\sysfont01_ab*.iggy and sysfont03*.iggy. Glyph outlines, advances and kerning are in em units.
    /// </summary>
    public class IggyFont : IggyRecord
    {
        public ushort GlyphCount => BitConverter.ToUInt16(Raw, 0x20);
        public ushort Ascent { get => BitConverter.ToUInt16(Raw, 0x22); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x22); }
        public ushort Descent { get => BitConverter.ToUInt16(Raw, 0x24); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x24); }
        public ushort Leading { get => BitConverter.ToUInt16(Raw, 0x26); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x26); }
        //SWF tag version: 1 DefineFont, 2 DefineFont2, 3 DefineFont3
        public byte Version { get => Raw[0x28]; set => Raw[0x28] = value; }
        public byte LanguageCode { get => Raw[0x29]; set => Raw[0x29] = value; }
        public IggyRect Bounds { get => IggyRect.Read(Raw, 0x4C); set => value.Write(Raw, 0x4C); }

        public string Name { get; set; }
        public List<IggyGlyph> Glyphs { get; set; } = new List<IggyGlyph>();
        public List<ushort> Codes { get; set; } = new List<ushort>();
        public List<float> Advances { get; set; } = new List<float>();
        public List<IggyKerning> Kerning { get; set; } = new List<IggyKerning>();
    }

    /// <summary>The advance between Code1 and Code2 changes by Adjustment (SWF KERNINGRECORD, raw value).</summary>
    public struct IggyKerning
    {
        public const int SIZE = 6;

        public ushort Code1, Code2;
        public short Adjustment;

        public static IggyKerning Read(byte[] bytes, int at)
        {
            return new IggyKerning() { Code1 = BitConverter.ToUInt16(bytes, at), Code2 = BitConverter.ToUInt16(bytes, at + 2), Adjustment = BitConverter.ToInt16(bytes, at + 4) };
        }

        public byte[] ToBytes()
        {
            return BitConverter.GetBytes(Code1).Concat(BitConverter.GetBytes(Code2)).Concat(BitConverter.GetBytes(Adjustment)).ToArray();
        }
    }

    public struct IggyRect
    {
        public float XMin, YMin, XMax, YMax;

        public static IggyRect Read(byte[] bytes, int at)
        {
            return new IggyRect()
            {
                XMin = BitConverter.ToSingle(bytes, at),
                YMin = BitConverter.ToSingle(bytes, at + 4),
                XMax = BitConverter.ToSingle(bytes, at + 8),
                YMax = BitConverter.ToSingle(bytes, at + 12)
            };
        }

        public void Write(byte[] bytes, int at)
        {
            Utils.ReplaceRange(bytes, BitConverter.GetBytes(XMin), at);
            Utils.ReplaceRange(bytes, BitConverter.GetBytes(YMin), at + 4);
            Utils.ReplaceRange(bytes, BitConverter.GetBytes(XMax), at + 8);
            Utils.ReplaceRange(bytes, BitConverter.GetBytes(YMax), at + 12);
        }

        public byte[] ToBytes()
        {
            byte[] bytes = new byte[16];
            Write(bytes, 0);
            return bytes;
        }
    }

    /// <summary>x' = A*x + C*y + Tx, y' = B*x + D*y + Ty. Iggy stores A, C, B, D, Tx, Ty (Tx/Ty in pixels).</summary>
    public struct IggyMatrix
    {
        public float A, B, C, D, Tx, Ty;

        public static IggyMatrix Identity => new IggyMatrix() { A = 1, D = 1 };

        public static IggyMatrix Read(byte[] bytes, int at)
        {
            return new IggyMatrix()
            {
                A = BitConverter.ToSingle(bytes, at),
                C = BitConverter.ToSingle(bytes, at + 4),
                B = BitConverter.ToSingle(bytes, at + 8),
                D = BitConverter.ToSingle(bytes, at + 12),
                Tx = BitConverter.ToSingle(bytes, at + 16),
                Ty = BitConverter.ToSingle(bytes, at + 20)
            };
        }

        public void Write(byte[] bytes, int at)
        {
            Utils.ReplaceRange(bytes, BitConverter.GetBytes(A), at);
            Utils.ReplaceRange(bytes, BitConverter.GetBytes(C), at + 4);
            Utils.ReplaceRange(bytes, BitConverter.GetBytes(B), at + 8);
            Utils.ReplaceRange(bytes, BitConverter.GetBytes(D), at + 12);
            Utils.ReplaceRange(bytes, BitConverter.GetBytes(Tx), at + 16);
            Utils.ReplaceRange(bytes, BitConverter.GetBytes(Ty), at + 20);
        }
    }

    /// <summary>
    /// Shapes are stored as SWF edge paths in pixels, not as triangles. Iggy tessellates them at run time,
    /// so an editor can change vertices and styles freely.
    /// </summary>
    public class IggyShape : IggyRecord
    {
        //Start bounds for a morph
        public IggyRect Bounds { get => IggyRect.Read(Raw, 0x20); set => value.Write(Raw, 0x20); }
        public bool HasCurves { get => Raw[0x3A] != 0; set => Raw[0x3A] = (byte)(value ? 1 : 0); }
        public IggyRect UnionBounds { get => IggyRect.Read(Raw, 0x60); set => value.Write(Raw, 0x60); }
        public IggyRect EndBounds { get => IggyRect.Read(Raw, 0x70); set => value.Write(Raw, 0x70); }

        public List<IggySubShape> SubShapes { get; set; } = new List<IggySubShape>();
        //Morph only. End paths have the same edge count as the start paths and no styles.
        public List<IggySubShape> EndSubShapes { get; set; }
    }

    public class IggyGlyph
    {
        public byte[] Raw { get; set; }
        public bool HasCurves { get => Raw[0xA] != 0; set => Raw[0xA] = (byte)(value ? 1 : 0); }
        public List<IggySubShape> SubShapes { get; set; } = new List<IggySubShape>();
    }

    /// <summary>
    /// One path group. A new group starts when an SWF style change record brings new fill and line style lists.
    /// Vertices refer to the fill and line styles of their own group, 1-based (0 = none).
    /// </summary>
    public class IggySubShape
    {
        public byte[] Raw { get; set; }
        public IggyRect Bounds { get => IggyRect.Read(Raw, 0); set => value.Write(Raw, 0); }
        public bool NoLines { get => Raw[0x38] != 0; set => Raw[0x38] = (byte)(value ? 1 : 0); }

        public List<IggyVertex> Vertices { get; set; } = new List<IggyVertex>();
        //Null when the slot is null or absent
        public List<IggyFillStyle> Fills { get; set; }
        public List<IggyLineStyle> Lines { get; set; }
        public List<IggyRect> FillBounds { get; set; }
        //Bytes +4..+7 of the style list heads. Stale exporter data in 3 vanilla shapes.
        public uint FillListPad { get; set; }
        public uint LineListPad { get; set; }
    }

    /// <summary>
    /// For shapes Fill0/Fill1 are SWF FillStyle0/FillStyle1. The morph decoder (and so the exporter) stores them the
    /// other way round. A MoveTo keeps the styles that were active before its style change.
    /// </summary>
    public struct IggyVertex
    {
        public const int SIZE = 0x18;

        public float X, Y, ControlX, ControlY;
        public IggyVertexType Type;
        //Not read by the decoder. Stale exporter byte, kept for round trips.
        public byte Unknown11;
        public ushort Fill0, Fill1, Line;

        public static IggyVertex Read(byte[] bytes)
        {
            return new IggyVertex()
            {
                X = BitConverter.ToSingle(bytes, 0),
                Y = BitConverter.ToSingle(bytes, 4),
                ControlX = BitConverter.ToSingle(bytes, 8),
                ControlY = BitConverter.ToSingle(bytes, 12),
                Type = (IggyVertexType)bytes[0x10],
                Unknown11 = bytes[0x11],
                Fill0 = BitConverter.ToUInt16(bytes, 0x12),
                Fill1 = BitConverter.ToUInt16(bytes, 0x14),
                Line = BitConverter.ToUInt16(bytes, 0x16)
            };
        }

        public byte[] ToBytes()
        {
            byte[] bytes = new byte[SIZE];
            Utils.ReplaceRange(bytes, BitConverter.GetBytes(X), 0);
            Utils.ReplaceRange(bytes, BitConverter.GetBytes(Y), 4);
            Utils.ReplaceRange(bytes, BitConverter.GetBytes(ControlX), 8);
            Utils.ReplaceRange(bytes, BitConverter.GetBytes(ControlY), 12);
            bytes[0x10] = (byte)Type;
            bytes[0x11] = Unknown11;
            Utils.ReplaceRange(bytes, BitConverter.GetBytes(Fill0), 0x12);
            Utils.ReplaceRange(bytes, BitConverter.GetBytes(Fill1), 0x14);
            Utils.ReplaceRange(bytes, BitConverter.GetBytes(Line), 0x16);
            return bytes;
        }
    }

    /// <summary>Bitmap matrices map bitmap pixels to shape pixels. Gradient matrices map the SWF gradient square (-819.2 to 819.2).</summary>
    public class IggyFillStyle
    {
        public byte[] Raw { get; set; }
        public IggyFillType Type { get => (IggyFillType)Raw[0]; set => Raw[0] = (byte)value; }
        public uint ColorRgba { get => BitConverter.ToUInt32(Raw, 0x10); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x10); }
        public uint EndColorRgba { get => BitConverter.ToUInt32(Raw, 0x14); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x14); }
        public IggyMatrix Matrix { get => IggyMatrix.Read(Raw, 0x10); set => value.Write(Raw, 0x10); }
        public IggyMatrix EndMatrix { get => IggyMatrix.Read(Raw, 0x28); set => value.Write(Raw, 0x28); }

        public bool IsGradient => Type == IggyFillType.LinearGradient || Type == IggyFillType.RadialGradient || Type == IggyFillType.FocalGradient;
        public bool IsBitmap => Raw[0] >= (byte)IggyFillType.RepeatingBitmap;

        public int? BitmapId { get; set; }
        public IggyGradient Gradient { get; set; }
    }

    /// <summary>Line widths are in pixels.</summary>
    public class IggyLineStyle : IggyFillStyle
    {
        public float MiterLimit { get => BitConverter.ToSingle(Raw, 0x48); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x48); }
        public float Width { get => BitConverter.ToSingle(Raw, 0x4C); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x4C); }
        public float EndWidth { get => BitConverter.ToSingle(Raw, 0x50); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x50); }
        public byte StartCap { get => Raw[0x54]; set => Raw[0x54] = value; }
        public byte Join { get => Raw[0x55]; set => Raw[0x55] = value; }
        public byte EndCap { get => Raw[0x56]; set => Raw[0x56] = value; }
        public byte Flags { get => Raw[0x57]; set => Raw[0x57] = value; }
    }

    public class IggyGradient
    {
        public const int HEAD_SIZE = 0xC;
        //Unused bytes after the stops: the decoder allocates 0xE + 10 * count
        public const int TAIL_SIZE = 2;
        public const int STOP_SIZE = 10;

        public byte[] Raw { get; set; }
        public byte Spread { get => Raw[0]; set => Raw[0] = value; }
        public byte Interpolation { get => Raw[1]; set => Raw[1] = value; }
        public byte StopCount { get => Raw[2]; set => Raw[2] = value; }
        public float FocalPoint { get => BitConverter.ToSingle(Raw, 4); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 4); }
        public float EndFocalPoint { get => BitConverter.ToSingle(Raw, 8); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 8); }

        public static int StopOffset(int stop) => HEAD_SIZE + STOP_SIZE * stop;

        public uint GetColorRgba(int stop) => BitConverter.ToUInt32(Raw, StopOffset(stop));
        public void SetColorRgba(int stop, uint value) => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), StopOffset(stop));
        public uint GetEndColorRgba(int stop) => BitConverter.ToUInt32(Raw, StopOffset(stop) + 4);
        public void SetEndColorRgba(int stop, uint value) => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), StopOffset(stop) + 4);
        public byte GetRatio(int stop) => Raw[StopOffset(stop) + 8];
        public void SetRatio(int stop, byte value) => Raw[StopOffset(stop) + 8] = value;
        public byte GetEndRatio(int stop) => Raw[StopOffset(stop) + 9];
        public void SetEndRatio(int stop, byte value) => Raw[StopOffset(stop) + 9] = value;
    }

    /// <summary>The timeline is a linked list of commands. The frame player runs the commands of one frame up to the next ShowFrame.</summary>
    public class IggySprite : IggyRecord
    {
        public ushort FrameCount => BitConverter.ToUInt16(Raw, 0x28);
        //Highest placement depth + 1, the size of the depth arrays
        public ushort DepthCount => BitConverter.ToUInt16(Raw, 0x2A);

        //SWF DefineScalingGrid rectangle in pixels
        public IggyRect? ScalingGrid { get; set; }
        public List<IggyTimelineCommand> Commands { get; set; } = new List<IggyTimelineCommand>();

        /// <summary>A new sprite with one empty frame and no scale-9 grid, laid out like the vanilla sprites.</summary>
        public static IggySprite Create(ushort characterId)
        {
            var sprite = new IggySprite() { Raw = new byte[IggyLayout.Bits64.Size(IggyStruct.Sprite)] };
            sprite.Raw[0] = (byte)RecordType.Sprite;
            Utils.ReplaceRange(sprite.Raw, BitConverter.GetBytes(characterId), 2);
            Utils.ReplaceRange(sprite.Raw, BitConverter.GetBytes(IggyLayout.NULL_POINTER), 0x10);
            Utils.ReplaceRange(sprite.Raw, BitConverter.GetBytes(IggyLayout.NULL_POINTER), 0x20);
            sprite.Commands.Add(new IggyShowFrame());
            return sprite;
        }

        //The scale-9 grid pointer is null in most sprites
        internal static byte[] Baseline()
        {
            byte[] baseline = IggyRecord.Baseline(IggyLayout.Bits64.Size(IggyStruct.Sprite), RecordType.Sprite);
            Utils.ReplaceRange(baseline, BitConverter.GetBytes(IggyLayout.NULL_POINTER), 0x20);
            return baseline;
        }
    }

    public static class IggyTimeline
    {
        public const int NEVER_REMOVED = 0x10000;

        public static int GetFrameCount(List<IggyTimelineCommand> commands) => commands.Count(command => command is IggyShowFrame);

        //The decoder starts the highest depth at 0, so a timeline without places gives 1
        public static int GetDepthCount(List<IggyTimelineCommand> commands) => commands.OfType<IggyPlace>().Select(place => (int)place.Depth).DefaultIfEmpty().Max() + 1;

        /// <summary>Depth of a place or remove, 0 for the other commands.</summary>
        public static int GetDepth(IggyTimelineCommand command)
        {
            switch (command)
            {
                case IggyPlace place:
                    return place.Depth;
                case IggyRemove remove:
                    return remove.Depth;
                default:
                    return 0;
            }
        }

        /// <summary>Frame labels in timeline order. A label names the frame its command is in.</summary>
        public static List<(int Frame, string Name)> GetLabels(List<IggyTimelineCommand> commands)
        {
            var result = new List<(int Frame, string Name)>();
            int frame = 0;

            foreach (IggyTimelineCommand command in commands)
            {
                switch (command)
                {
                    case IggyShowFrame:
                        frame++;
                        break;
                    case IggyFrameLabel label:
                        result.Add((frame, label.Name));
                        break;
                }
            }

            return result;
        }

        /// <summary>
        /// Set IggyPlace.EndFrame like the loader does: the frame where the object placed at that depth is
        /// removed or replaced, NEVER_REMOVED when it stays. Moves (no character, no class) take the value of the object they move.
        /// The loader runs this pass only for the root timeline, so the exporter value in a sprite must already be right.
        /// </summary>
        public static void UpdateEndFrames(List<IggyTimelineCommand> commands)
        {
            int depths = commands.Select(GetDepth).DefaultIfEmpty().Max() + 1;
            var active = new IggyPlace[depths];
            int frame = 0;

            foreach (IggyTimelineCommand command in commands)
            {
                switch (command)
                {
                    case IggyShowFrame:
                        frame++;
                        break;
                    case IggyPlace place:
                        place.EndFrame = NEVER_REMOVED;

                        if (place.CreatesObject)
                        {
                            if (active[place.Depth] != null)
                                active[place.Depth].EndFrame = frame;

                            active[place.Depth] = place;
                        }
                        break;
                    case IggyRemove remove when active[remove.Depth] != null:
                        active[remove.Depth].EndFrame = frame;
                        active[remove.Depth] = null;
                        break;
                }
            }

            Array.Clear(active, 0, active.Length);

            foreach (IggyTimelineCommand command in commands)
            {
                switch (command)
                {
                    case IggyPlace place:
                        if (place.CreatesObject)
                            active[place.Depth] = place;
                        else if (active[place.Depth] != null)
                            place.EndFrame = active[place.Depth].EndFrame;
                        break;
                    case IggyRemove remove:
                        active[remove.Depth] = null;
                        break;
                }
            }
        }
    }

    public abstract class IggyTimelineCommand
    {
        public byte[] Raw { get; set; }

        internal static byte[] Baseline(int size, byte op)
        {
            byte[] baseline = new byte[size];
            Utils.ReplaceRange(baseline, BitConverter.GetBytes(IggyLayout.NULL_POINTER), 0);
            baseline[8] = op;
            return baseline;
        }
    }

    public class IggyShowFrame : IggyTimelineCommand
    {
        public const byte OP = 1;

        public IggyShowFrame()
        {
            Raw = new byte[IggyLayout.Bits64.Size(IggyStruct.ShowFrame)];
            Raw[8] = OP;
        }
    }

    public class IggyRemove : IggyTimelineCommand
    {
        public const byte OP = 3;

        public ushort Depth { get => BitConverter.ToUInt16(Raw, 0xA); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0xA); }

        public static IggyRemove Create(ushort depth) => new IggyRemove() { Raw = Baseline(IggyLayout.Bits64.Size(IggyStruct.Remove), OP), Depth = depth };
    }

    //The label is for the frame this command is in
    public class IggyFrameLabel : IggyTimelineCommand
    {
        public const byte OP = 5;

        public string Name { get; set; }

        public static IggyFrameLabel Create(string name) => new IggyFrameLabel() { Raw = Baseline(IggyLayout.Bits64.Size(IggyStruct.FrameLabel), OP), Name = name };
    }

    /// <summary>
    /// SWF PlaceObject2/3. The decoder uses the first 0x40 to 0x60 bytes (LogicalSize). In the file a command with filter
    /// count 0 (from PlaceObject2) is always 0x60 bytes and the bytes after LogicalSize are stale exporter data (sometimes
    /// part of a frame label), not pointer slots. A command with filter count 0x7F or with filters (from PlaceObject3) is
    /// LogicalSize bytes.
    /// </summary>
    public class IggyPlace : IggyTimelineCommand
    {
        public const byte OP = 2;

        public const byte FLAG_MATRIX = 0x1, FLAG_COLOR_TRANSFORM = 0x2, FLAG_MOVE = 0x4, FLAG_HAS_IMAGE = 0x8,
            FLAG_CACHE_AS_BITMAP = 0x10, FLAG_CLASS_NAME = 0x20, FLAG_NAME = 0x40, FLAG_CLIP_DEPTH = 0x80;
        public const byte FILTERS_UNCHANGED = 0x7F, BLEND_UNCHANGED = 0xF;

        public byte Flags { get => Raw[9]; set => Raw[9] = value; }
        //Iggy maps the SWF values: 0/1 normal = 1, 7 = 9, 8 = 7, 9 = 8, others equal
        public byte BlendMode { get => Raw[0xB]; set => Raw[0xB] = value; }
        //Set by IggyTimeline.UpdateEndFrames when the record is written
        public int EndFrame { get => BitConverter.ToInt32(Raw, 0xC); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0xC); }
        public IggyMatrix Matrix { get => IggyMatrix.Read(Raw, 0x10); set => value.Write(Raw, 0x10); }
        public ushort Depth { get => BitConverter.ToUInt16(Raw, 0x28); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x28); }
        //Morph ratio, 0 to 65535
        public ushort Ratio { get => BitConverter.ToUInt16(Raw, 0x38); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x38); }
        //This object clips the depths above it up to ClipDepth
        public ushort ClipDepth { get => BitConverter.ToUInt16(Raw, 0x3A); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x3A); }

        //Null for a move
        public int? Character { get; set; }
        //Moves share these with the command they move
        public string Name { get; set; }
        public IggyColorTransform ColorTransform { get; set; }
        public string ClassName { get; set; }
        public List<IggyFilter> Filters { get; set; }

        public bool CreatesObject => Character.HasValue || (Flags & FLAG_CLASS_NAME) != 0;

        /// <summary>Bytes the decoder allocates for these flags.</summary>
        public int LogicalSize
        {
            get
            {
                if (Character.HasValue || Filters != null)
                    return 0x60;
                if ((Flags & (FLAG_CLASS_NAME | FLAG_HAS_IMAGE)) != 0)
                    return 0x58;
                if ((Flags & FLAG_COLOR_TRANSFORM) != 0)
                    return 0x50;
                return (Flags & FLAG_NAME) != 0 ? 0x48 : 0x40;
            }
        }

        public IggyPlace()
        {
            Raw = new byte[IggyLayout.Bits64.Size(IggyStruct.Place)];
            Raw[8] = OP;
            BlendMode = BLEND_UNCHANGED;
            EndFrame = IggyTimeline.NEVER_REMOVED;
            Utils.ReplaceRange(Raw, BitConverter.GetBytes(IggyLayout.NULL_POINTER), 0x30);
        }

        public int FileSize => Raw[0xA] == 0 ? IggyLayout.Bits64.Size(IggyStruct.Place) : LogicalSize;

        //Moves share the name and color transform of the place they move, so a copy gets its own
        public IggyPlace Clone()
        {
            return new IggyPlace()
            {
                Raw = (byte[])Raw.Clone(),
                Character = Character,
                Name = Name,
                ColorTransform = ColorTransform?.Clone(),
                ClassName = ClassName,
                Filters = Filters?.ConvertAll(filter => new IggyFilter() { Raw = (byte[])filter.Raw.Clone(), ColorMatrix = (float[])filter.ColorMatrix?.Clone() })
            };
        }

        internal static byte[] Baseline(int size)
        {
            byte[] baseline = IggyTimelineCommand.Baseline(size, OP);
            Utils.ReplaceRange(baseline, BitConverter.GetBytes(IggyLayout.NULL_POINTER), 0x30);
            return baseline;
        }

        internal void CheckFlags()
        {
            if ((Name != null) != ((Flags & FLAG_NAME) != 0) || (ColorTransform != null) != ((Flags & FLAG_COLOR_TRANSFORM) != 0) ||
                (ClassName != null) != ((Flags & FLAG_CLASS_NAME) != 0))
                throw new InvalidDataException($"IggyPlace: flags 0x{Flags:X} do not match the name, color transform and class name.");
        }
    }

    /// <summary>Add terms are on the 0 to 255 scale.</summary>
    public class IggyColorTransform
    {
        public const int SIZE = 0x1C;

        public byte[] Raw { get; set; }
        public bool UseAlpha { get => Raw[0] != 0; set => Raw[0] = (byte)(value ? 1 : 0); }
        //The add and multiply terms are only read when their flag is set
        public bool HasAdd { get => Raw[1] != 0; set => Raw[1] = (byte)(value ? 1 : 0); }
        public bool HasMultiply { get => Raw[2] != 0; set => Raw[2] = (byte)(value ? 1 : 0); }

        public void UseAllTerms() => UseAlpha = HasAdd = HasMultiply = true;

        public float GetMultiply(int channel) => BitConverter.ToSingle(Raw, 4 + 4 * channel);
        public void SetMultiply(int channel, float value) => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 4 + 4 * channel);
        public short GetAdd(int channel) => BitConverter.ToInt16(Raw, 0x14 + 2 * channel);
        public void SetAdd(int channel, short value) => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x14 + 2 * channel);

        /// <summary>Multiply 1 and add 0 on every channel, with the alpha, add and multiply terms all used.</summary>
        public static IggyColorTransform CreateIdentity()
        {
            var transform = new IggyColorTransform() { Raw = new byte[SIZE] };
            transform.UseAllTerms();

            for (int channel = 0; channel < 4; channel++)
                transform.SetMultiply(channel, 1);

            return transform;
        }

        //Moves share the color transform of the place they move, so an edit works on a copy
        public IggyColorTransform Clone() => new IggyColorTransform() { Raw = (byte[])Raw.Clone() };
    }

    //Vanilla files only use drop shadow, glow and color matrix
    public class IggyFilter
    {
        public const byte DROP_SHADOW = 0, BLUR = 1, GLOW = 2, BEVEL = 3, GRADIENT_GLOW = 4, CONVOLUTION = 5, COLOR_MATRIX = 6, GRADIENT_BEVEL = 7;
        public const byte FLAG_INNER = 1, FLAG_KNOCKOUT = 2;

        public byte[] Raw { get; set; }
        public byte FilterId { get => Raw[0]; set => Raw[0] = value; }
        //4 rows of R, G, B, A, offset (offsets divided by 255)
        public float[] ColorMatrix { get; set; }

        //Drop shadow and glow
        public byte Passes { get => Raw[1]; set => Raw[1] = value; }
        public byte Flags { get => Raw[2]; set => Raw[2] = value; }
        public uint Color { get => BitConverter.ToUInt32(Raw, 4); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 4); }
        public float BlurX { get => BitConverter.ToSingle(Raw, 8); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 8); }
        public float BlurY { get => BitConverter.ToSingle(Raw, 0xC); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0xC); }
        public float Strength { get => BitConverter.ToSingle(Raw, StrengthOffset); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), StrengthOffset); }
        internal int StrengthOffset => FilterId == DROP_SHADOW ? 0x18 : 0x10;
        //Drop shadow only
        public float Angle { get => BitConverter.ToSingle(Raw, 0x10); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x10); }
        public float Distance { get => BitConverter.ToSingle(Raw, 0x14); set => Utils.ReplaceRange(Raw, BitConverter.GetBytes(value), 0x14); }
    }
    #endregion

    #region Xml
    //name.iggy.xml. The Parser and Deserializer convert it from and to the binary model.
    //The YAXCollectionItemType lists of fills and timeline commands appear twice each and must stay the same.
    //"Unknown" holds undecoded bytes as "offset:hex" runs that differ from the usual value, so nothing is lost.

    //One table per mapping between a model value and an XML element type, read in both directions
    internal static class IggyXmlTypes
    {
        public static readonly Dictionary<IggyFillType, Type> Fills = new Dictionary<IggyFillType, Type>()
        {
            { IggyFillType.Solid, typeof(IggyXmlSolidFill) },
            { IggyFillType.LinearGradient, typeof(IggyXmlLinearGradientFill) },
            { IggyFillType.RadialGradient, typeof(IggyXmlRadialGradientFill) },
            { IggyFillType.FocalGradient, typeof(IggyXmlFocalGradientFill) },
            { IggyFillType.RepeatingBitmap, typeof(IggyXmlRepeatingBitmapFill) },
            { IggyFillType.ClippedBitmap, typeof(IggyXmlClippedBitmapFill) },
            { IggyFillType.RepeatingBitmapNoSmoothing, typeof(IggyXmlRepeatingBitmapNoSmoothingFill) },
            { IggyFillType.ClippedBitmapNoSmoothing, typeof(IggyXmlClippedBitmapNoSmoothingFill) }
        };

        public static readonly Dictionary<byte, Type> Filters = new Dictionary<byte, Type>()
        {
            { IggyFilter.DROP_SHADOW, typeof(IggyXmlDropShadow) },
            { IggyFilter.BLUR, typeof(IggyXmlBlur) },
            { IggyFilter.GLOW, typeof(IggyXmlGlow) },
            { IggyFilter.BEVEL, typeof(IggyXmlBevel) },
            { IggyFilter.GRADIENT_GLOW, typeof(IggyXmlGradientGlow) },
            { IggyFilter.CONVOLUTION, typeof(IggyXmlConvolution) },
            { IggyFilter.COLOR_MATRIX, typeof(IggyXmlColorMatrix) },
            { IggyFilter.GRADIENT_BEVEL, typeof(IggyXmlGradientBevel) }
        };

        public static readonly Dictionary<IggyVertexType, Type> Vertices = new Dictionary<IggyVertexType, Type>()
        {
            { IggyVertexType.MoveTo, typeof(IggyXmlMoveTo) },
            { IggyVertexType.LineTo, typeof(IggyXmlLineTo) },
            { IggyVertexType.CurveTo, typeof(IggyXmlCurveTo) }
        };

        public static TKey GetKey<TKey>(Dictionary<TKey, Type> table, object xml)
        {
            Type type = xml?.GetType();

            foreach (var pair in table)
            {
                if (pair.Value == type)
                    return pair.Key;
            }

            throw new InvalidDataException($"IggyXml: unknown element {xml?.GetType().Name}.");
        }

        public static TXml Create<TKey, TXml>(Dictionary<TKey, Type> table, TKey key, string what)
        {
            if (!table.TryGetValue(key, out Type type))
                throw new InvalidDataException($"IggyXml: unknown {what} {key}.");

            return (TXml)Activator.CreateInstance(type);
        }
    }

    [YAXSerializeAs("Iggy")]
    public class IggyXmlFile
    {
        //It sets the pointer size, so changing it converts the movie
        [YAXAttributeForClass]
        public Version Version { get; set; }
        //The loader compares the whole u32
        [YAXAttributeForClass]
        public uint IggyVersion { get; set; }
        [YAXAttributeForClass]
        public uint SwfVersion { get; set; }
        [YAXAttributeForClass]
        public bool FontLibrary { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Unknown { get; set; }

        public IggyXmlHeader Header { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.Recursive, EachElementName = "Scene")]
        public List<IggyXmlScene> Scenes { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.Recursive, EachElementName = "Export")]
        public List<IggyXmlExport> Exports { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.Recursive, EachElementName = "Import")]
        public List<IggyXmlImport> Imports { get; set; }
        public IggyXmlAbc Abc { get; set; }
        [YAXCollectionItemType(typeof(IggyXmlPlace), Alias = "Place")]
        [YAXCollectionItemType(typeof(IggyXmlRemove), Alias = "Remove")]
        [YAXCollectionItemType(typeof(IggyXmlShowFrame), Alias = "ShowFrame")]
        [YAXCollectionItemType(typeof(IggyXmlFrameLabel), Alias = "FrameLabel")]
        public List<IggyXmlCommand> RootTimeline { get; set; }
        [YAXCollectionItemType(typeof(IggyXmlShape), Alias = "Shape")]
        [YAXCollectionItemType(typeof(IggyXmlMorphShape), Alias = "MorphShape")]
        [YAXCollectionItemType(typeof(IggyXmlSprite), Alias = "Sprite")]
        [YAXCollectionItemType(typeof(IggyXmlBitmap), Alias = "Bitmap")]
        [YAXCollectionItemType(typeof(IggyXmlEditText), Alias = "EditText")]
        [YAXCollectionItemType(typeof(IggyXmlFont), Alias = "Font")]
        public List<IggyXmlRecord> Records { get; set; }
    }

    public class IggyXmlHeader
    {
        [YAXAttributeForClass]
        public int StageXMin { get; set; }
        [YAXAttributeForClass]
        public int StageYMin { get; set; }
        [YAXAttributeForClass]
        public int StageXMax { get; set; }
        [YAXAttributeForClass]
        public int StageYMax { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float FrameRate { get; set; }
        [YAXAttributeForClass]
        [YAXHexValue]
        public uint BackgroundColor { get; set; }
        [YAXAttributeForClass]
        public int DictionarySize { get; set; }
        //8-bit string as hex, empty in vanilla files
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string HeaderString { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Unknown { get; set; }
    }

    public class IggyXmlScene
    {
        [YAXAttributeForClass]
        public string Name { get; set; }
        [YAXAttributeForClass]
        public long Frame { get; set; }
    }

    public class IggyXmlExport
    {
        //The .swf must define the class
        [YAXAttributeForClass]
        public string Name { get; set; }
        [YAXAttributeForClass]
        public int Character { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Unknown { get; set; }
    }

    public class IggyXmlImport
    {
        [YAXAttributeForClass]
        public string Path { get; set; }
    }

    public class IggyXmlAbc
    {
        //Its one DoABC tag replaces all of the movie's code
        [YAXAttributeForClass]
        public string Swf { get; set; }
        //Zero bytes after the 8-byte alignment of the ABC end
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public int? ExtraPadding { get; set; }
        //Only written when the padding bytes are not all zero
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Padding { get; set; }
    }

    public abstract class IggyXmlCommand
    {
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Unknown { get; set; }
    }

    public class IggyXmlShowFrame : IggyXmlCommand { }

    public class IggyXmlRemove : IggyXmlCommand
    {
        [YAXAttributeForClass]
        public ushort Depth { get; set; }
    }

    public class IggyXmlFrameLabel : IggyXmlCommand
    {
        [YAXAttributeForClass]
        public string Name { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public bool? NamedAnchor { get; set; }
    }

    //Matrix, ColorTransform, Name and ClassName set their flags by being present
    public class IggyXmlPlace : IggyXmlCommand
    {
        [YAXAttributeForClass]
        public ushort Depth { get; set; }
        //None for a move
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public int? Character { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Name { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string ClassName { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public bool? Move { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public bool? HasImage { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public bool? CacheAsBitmap { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public ushort? Ratio { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public ushort? ClipDepth { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public IggyBlendMode? Blend { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public bool? KeepFilters { get; set; }

        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public IggyXmlMatrix Matrix { get; set; }
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public IggyXmlColorTransform ColorTransform { get; set; }
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        [YAXCollectionItemType(typeof(IggyXmlDropShadow), Alias = "DropShadow")]
        [YAXCollectionItemType(typeof(IggyXmlBlur), Alias = "Blur")]
        [YAXCollectionItemType(typeof(IggyXmlGlow), Alias = "Glow")]
        [YAXCollectionItemType(typeof(IggyXmlBevel), Alias = "Bevel")]
        [YAXCollectionItemType(typeof(IggyXmlGradientGlow), Alias = "GradientGlow")]
        [YAXCollectionItemType(typeof(IggyXmlConvolution), Alias = "Convolution")]
        [YAXCollectionItemType(typeof(IggyXmlColorMatrix), Alias = "ColorMatrix")]
        [YAXCollectionItemType(typeof(IggyXmlGradientBevel), Alias = "GradientBevel")]
        public List<IggyXmlFilter> Filters { get; set; }
    }

    public class IggyXmlMatrix
    {
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float A { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float B { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float C { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float D { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float Tx { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float Ty { get; set; }
    }

    public class IggyXmlRect
    {
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float XMin { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float YMin { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float XMax { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float YMax { get; set; }
    }

    public class IggyXmlColorTransform
    {
        [YAXAttributeForClass]
        public bool UseAlpha { get; set; }
        [YAXAttributeForClass]
        public bool HasAdd { get; set; }
        [YAXAttributeForClass]
        public bool HasMultiply { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float MultiplyR { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float MultiplyG { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float MultiplyB { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float MultiplyA { get; set; }
        //0 to 255 scale
        [YAXAttributeForClass]
        public short AddR { get; set; }
        [YAXAttributeForClass]
        public short AddG { get; set; }
        [YAXAttributeForClass]
        public short AddB { get; set; }
        [YAXAttributeForClass]
        public short AddA { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Unknown { get; set; }
    }

    public abstract class IggyXmlFilter
    {
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Unknown { get; set; }
    }

    //Inner and Knockout are only written when no other flag bit is set
    public abstract class IggyXmlShadowFilter : IggyXmlFilter
    {
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(IggyColorSerializer))]
        public uint Color { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float BlurX { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float BlurY { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float Strength { get; set; }
        [YAXAttributeForClass]
        public byte Passes { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public bool? Inner { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public bool? Knockout { get; set; }
    }

    public class IggyXmlDropShadow : IggyXmlShadowFilter
    {
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float Angle { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float Distance { get; set; }
    }

    public class IggyXmlGlow : IggyXmlShadowFilter { }

    public class IggyXmlColorMatrix : IggyXmlFilter
    {
        //4 rows of R, G, B, A, offset (offsets divided by 255)
        [YAXAttributeForClass]
        public string Values { get; set; }
    }

    //No decoded fields: no vanilla file uses these filters except blur
    public class IggyXmlBlur : IggyXmlFilter { }
    public class IggyXmlBevel : IggyXmlFilter { }
    public class IggyXmlGradientGlow : IggyXmlFilter { }
    public class IggyXmlConvolution : IggyXmlFilter { }
    public class IggyXmlGradientBevel : IggyXmlFilter { }

    public abstract class IggyXmlRecord
    {
        [YAXAttributeForClass]
        public ushort ID { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Unknown { get; set; }
    }

    public class IggyXmlSprite : IggyXmlRecord
    {
        //Checked against the timeline when the XML is read
        [YAXAttributeForClass]
        public int FrameCount { get; set; }
        //SWF DefineScalingGrid, in pixels
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public IggyXmlRect ScalingGrid { get; set; }
        [YAXCollectionItemType(typeof(IggyXmlPlace), Alias = "Place")]
        [YAXCollectionItemType(typeof(IggyXmlRemove), Alias = "Remove")]
        [YAXCollectionItemType(typeof(IggyXmlShowFrame), Alias = "ShowFrame")]
        [YAXCollectionItemType(typeof(IggyXmlFrameLabel), Alias = "FrameLabel")]
        public List<IggyXmlCommand> Timeline { get; set; }
    }

    //ID is also the texture ID in the .iggytex
    public class IggyXmlBitmap : IggyXmlRecord
    {
        //Authored (stage) size in pixels, not the DDS size
        [YAXAttributeForClass]
        public short Width { get; set; }
        [YAXAttributeForClass]
        public short Height { get; set; }
        [YAXAttributeForClass]
        public byte Channels { get; set; }
        [YAXAttributeForClass]
        public SwfBitmapTag SourceTag { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float UScale { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float VScale { get; set; }
    }

    //Font sizes and margins are in twips (1/20 pixel)
    public class IggyXmlEditText : IggyXmlRecord
    {
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Font { get; set; }
        [YAXAttributeForClass]
        public ushort FontId { get; set; }
        [YAXAttributeForClass]
        public ushort FontHeight { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(IggyColorSerializer))]
        public uint Color { get; set; }
        [YAXAttributeForClass]
        public IggyTextAlign Align { get; set; }
        [YAXAttributeForClass]
        public ushort LeftMargin { get; set; }
        [YAXAttributeForClass]
        public ushort RightMargin { get; set; }
        [YAXAttributeForClass]
        public ushort Indent { get; set; }
        [YAXAttributeForClass]
        public short Leading { get; set; }
        [YAXAttributeForClass]
        public ushort MaxLength { get; set; }
        [YAXAttributeForClass]
        public IggyEditTextFlags Flags { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Variable { get; set; }
        //An attribute keeps \r line breaks
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Text { get; set; }
        public IggyXmlRect Bounds { get; set; }
    }

    //Glyph outlines, advances and kerning are in em units
    public class IggyXmlFont : IggyXmlRecord
    {
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Name { get; set; }
        [YAXAttributeForClass]
        public ushort Ascent { get; set; }
        [YAXAttributeForClass]
        public ushort Descent { get; set; }
        [YAXAttributeForClass]
        public ushort Leading { get; set; }
        //SWF tag version: 1 DefineFont, 2 DefineFont2, 3 DefineFont3
        [YAXAttributeForClass]
        public byte Version { get; set; }
        [YAXAttributeForClass]
        public byte LanguageCode { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "Glyph")]
        public List<IggyXmlGlyph> Glyphs { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "Kerning")]
        public List<IggyXmlKerning> KerningPairs { get; set; }
    }

    public class IggyXmlGlyph
    {
        [YAXAttributeForClass]
        public ushort Code { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float Advance { get; set; }
        [YAXAttributeForClass]
        public bool HasCurves { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Unknown { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "SubShape")]
        public List<IggyXmlSubShape> SubShapes { get; set; }
    }

    public class IggyXmlKerning
    {
        [YAXAttributeForClass]
        public ushort Code1 { get; set; }
        [YAXAttributeForClass]
        public ushort Code2 { get; set; }
        //In 1/20480 em
        [YAXAttributeForClass]
        public short Adjustment { get; set; }
    }

    //SWF edge paths in pixels. The game tessellates them at run time.
    public class IggyXmlShape : IggyXmlRecord
    {
        [YAXAttributeForClass]
        public bool HasCurves { get; set; }
        public IggyXmlRect Bounds { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "SubShape")]
        public List<IggyXmlSubShape> SubShapes { get; set; }
    }

    //End paths have the same edge count as the start paths and no styles
    public class IggyXmlMorphShape : IggyXmlShape
    {
        public IggyXmlRect EndBounds { get; set; }
        public IggyXmlRect UnionBounds { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "EndSubShape")]
        public List<IggyXmlSubShape> EndSubShapes { get; set; }
    }

    //Vertices refer to the fill and line styles of their own group, 1-based (0 = none)
    public class IggyXmlSubShape
    {
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public bool? NoLines { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Unknown { get; set; }
        //Bytes +4..+7 of the style list heads, as Unknown runs
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string FillStylesUnknown { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string LineStylesUnknown { get; set; }
        public IggyXmlRect Bounds { get; set; }
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        [YAXCollectionItemType(typeof(IggyXmlSolidFill), Alias = "Solid")]
        [YAXCollectionItemType(typeof(IggyXmlLinearGradientFill), Alias = "LinearGradient")]
        [YAXCollectionItemType(typeof(IggyXmlRadialGradientFill), Alias = "RadialGradient")]
        [YAXCollectionItemType(typeof(IggyXmlFocalGradientFill), Alias = "FocalGradient")]
        [YAXCollectionItemType(typeof(IggyXmlRepeatingBitmapFill), Alias = "RepeatingBitmap")]
        [YAXCollectionItemType(typeof(IggyXmlClippedBitmapFill), Alias = "ClippedBitmap")]
        [YAXCollectionItemType(typeof(IggyXmlRepeatingBitmapNoSmoothingFill), Alias = "RepeatingBitmapNoSmoothing")]
        [YAXCollectionItemType(typeof(IggyXmlClippedBitmapNoSmoothingFill), Alias = "ClippedBitmapNoSmoothing")]
        public List<IggyXmlFill> FillStyles { get; set; }
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        [YAXCollection(YAXCollectionSerializationTypes.Recursive, EachElementName = "LineStyle")]
        public List<IggyXmlLineStyle> LineStyles { get; set; }
        //One rectangle per fill style
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        [YAXCollection(YAXCollectionSerializationTypes.Recursive, EachElementName = "Bounds")]
        public List<IggyXmlRect> FillBounds { get; set; }
        [YAXCollectionItemType(typeof(IggyXmlMoveTo), Alias = "MoveTo")]
        [YAXCollectionItemType(typeof(IggyXmlLineTo), Alias = "LineTo")]
        [YAXCollectionItemType(typeof(IggyXmlCurveTo), Alias = "CurveTo")]
        public List<IggyXmlVertex> Vertices { get; set; }
    }

    //Control points are written for curves and when a move or line keeps stale ones
    public abstract class IggyXmlVertex
    {
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float X { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float Y { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        [YAXCustomSerializer(typeof(IggyOptionalFloatSerializer))]
        public float? ControlX { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        [YAXCustomSerializer(typeof(IggyOptionalFloatSerializer))]
        public float? ControlY { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public ushort? FillStyle0 { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public ushort? FillStyle1 { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public ushort? LineStyle { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Unknown { get; set; }
    }

    public class IggyXmlMoveTo : IggyXmlVertex { }
    public class IggyXmlLineTo : IggyXmlVertex { }
    //X, Y is the end point and ControlX, ControlY the quadratic control point
    public class IggyXmlCurveTo : IggyXmlVertex { }

    public abstract class IggyXmlFill
    {
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Unknown { get; set; }
    }

    //EndColor and EndMatrix are morph shape values, written when they are not zero
    public class IggyXmlSolidFill : IggyXmlFill
    {
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(IggyColorSerializer))]
        public uint Color { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        [YAXCustomSerializer(typeof(IggyOptionalColorSerializer))]
        public uint? EndColor { get; set; }
    }

    //Gradient matrices map the SWF gradient square (-819.2 to 819.2)
    public abstract class IggyXmlGradientFill : IggyXmlFill
    {
        public IggyXmlMatrix Matrix { get; set; }
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public IggyXmlMatrix EndMatrix { get; set; }
        public IggyXmlGradient Gradient { get; set; }
    }

    public class IggyXmlLinearGradientFill : IggyXmlGradientFill { }
    public class IggyXmlRadialGradientFill : IggyXmlGradientFill { }
    public class IggyXmlFocalGradientFill : IggyXmlGradientFill { }

    //Bitmap matrices map bitmap pixels to shape pixels. Bitmap is the character ID of a bitmap record.
    public abstract class IggyXmlBitmapFill : IggyXmlFill
    {
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public int? Bitmap { get; set; }
        public IggyXmlMatrix Matrix { get; set; }
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public IggyXmlMatrix EndMatrix { get; set; }
    }

    public class IggyXmlRepeatingBitmapFill : IggyXmlBitmapFill { }
    public class IggyXmlClippedBitmapFill : IggyXmlBitmapFill { }
    public class IggyXmlRepeatingBitmapNoSmoothingFill : IggyXmlBitmapFill { }
    public class IggyXmlClippedBitmapNoSmoothingFill : IggyXmlBitmapFill { }

    //Line widths are in pixels. The line is drawn with its one Fill.
    public class IggyXmlLineStyle
    {
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float Width { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        [YAXCustomSerializer(typeof(IggyOptionalFloatSerializer))]
        public float? EndWidth { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float MiterLimit { get; set; }
        [YAXAttributeForClass]
        public byte StartCap { get; set; }
        [YAXAttributeForClass]
        public byte Join { get; set; }
        [YAXAttributeForClass]
        public byte EndCap { get; set; }
        [YAXAttributeForClass]
        public byte Flags { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Unknown { get; set; }
        [YAXCollectionItemType(typeof(IggyXmlSolidFill), Alias = "Solid")]
        [YAXCollectionItemType(typeof(IggyXmlLinearGradientFill), Alias = "LinearGradient")]
        [YAXCollectionItemType(typeof(IggyXmlRadialGradientFill), Alias = "RadialGradient")]
        [YAXCollectionItemType(typeof(IggyXmlFocalGradientFill), Alias = "FocalGradient")]
        [YAXCollectionItemType(typeof(IggyXmlRepeatingBitmapFill), Alias = "RepeatingBitmap")]
        [YAXCollectionItemType(typeof(IggyXmlClippedBitmapFill), Alias = "ClippedBitmap")]
        [YAXCollectionItemType(typeof(IggyXmlRepeatingBitmapNoSmoothingFill), Alias = "RepeatingBitmapNoSmoothing")]
        [YAXCollectionItemType(typeof(IggyXmlClippedBitmapNoSmoothingFill), Alias = "ClippedBitmapNoSmoothing")]
        public List<IggyXmlFill> Fill { get; set; }
    }

    public class IggyXmlGradient
    {
        [YAXAttributeForClass]
        public byte Spread { get; set; }
        [YAXAttributeForClass]
        public byte Interpolation { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float FocalPoint { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(BcsFloatSerializer))]
        public float EndFocalPoint { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Unknown { get; set; }
        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "Stop")]
        public List<IggyXmlGradientStop> Stops { get; set; }
    }

    public class IggyXmlGradientStop
    {
        [YAXAttributeForClass]
        public byte Ratio { get; set; }
        [YAXAttributeForClass]
        [YAXCustomSerializer(typeof(IggyColorSerializer))]
        public uint Color { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public byte? EndRatio { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        [YAXCustomSerializer(typeof(IggyOptionalColorSerializer))]
        public uint? EndColor { get; set; }
    }

    //RGBA as #RRGGBBAA, in file byte order
    public class IggyColorSerializer : ICustomSerializer<uint>
    {
        public string SerializeToValue(uint value, ISerializationContext context) => "#" + Parser.HexText(BitConverter.GetBytes(value));

        public uint DeserializeFromValue(string text, ISerializationContext context)
        {
            if (text.Length != 9 || text[0] != '#')
                throw new FormatException($"IggyXml: colors are #RRGGBBAA, found \"{text}\".");

            return BitConverter.ToUInt32(Deserializer.ParseHex(text.Substring(1)), 0);
        }

        public void SerializeToAttribute(uint value, XAttribute attribute, ISerializationContext context) => attribute.Value = SerializeToValue(value, context);
        public void SerializeToElement(uint value, XElement element, ISerializationContext context) => element.Value = SerializeToValue(value, context);
        public uint DeserializeFromAttribute(XAttribute attribute, ISerializationContext context) => DeserializeFromValue(attribute.Value, context);
        public uint DeserializeFromElement(XElement element, ISerializationContext context) => DeserializeFromValue(element.Value, context);
    }

    public class IggyOptionalColorSerializer : ICustomSerializer<uint?>
    {
        private static readonly IggyColorSerializer Color = new IggyColorSerializer();

        public string SerializeToValue(uint? value, ISerializationContext context) => value.HasValue ? Color.SerializeToValue(value.Value, context) : null;
        public uint? DeserializeFromValue(string text, ISerializationContext context) => string.IsNullOrEmpty(text) ? (uint?)null : Color.DeserializeFromValue(text, context);
        public void SerializeToAttribute(uint? value, XAttribute attribute, ISerializationContext context) => attribute.Value = SerializeToValue(value, context);
        public void SerializeToElement(uint? value, XElement element, ISerializationContext context) => element.Value = SerializeToValue(value, context);
        public uint? DeserializeFromAttribute(XAttribute attribute, ISerializationContext context) => DeserializeFromValue(attribute.Value, context);
        public uint? DeserializeFromElement(XElement element, ISerializationContext context) => DeserializeFromValue(element.Value, context);
    }

    //BcsFloatSerializer (shortest round-trip text, keeps -0) for a value that can be missing
    public class IggyOptionalFloatSerializer : ICustomSerializer<float?>
    {
        private static readonly BcsFloatSerializer Float = new BcsFloatSerializer();

        public string SerializeToValue(float? value, ISerializationContext context) => value.HasValue ? Float.SerializeToValue(value.Value, context) : null;
        public float? DeserializeFromValue(string text, ISerializationContext context) => string.IsNullOrEmpty(text) ? (float?)null : Float.DeserializeFromValue(text, context);
        public void SerializeToAttribute(float? value, XAttribute attribute, ISerializationContext context) => attribute.Value = SerializeToValue(value, context);
        public void SerializeToElement(float? value, XElement element, ISerializationContext context) => element.Value = SerializeToValue(value, context);
        public float? DeserializeFromAttribute(XAttribute attribute, ISerializationContext context) => DeserializeFromValue(attribute.Value, context);
        public float? DeserializeFromElement(XElement element, ISerializationContext context) => DeserializeFromValue(element.Value, context);
    }
    #endregion
}
