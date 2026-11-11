using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xv2CoreLib.EMB_CLASS;
using YAXLib;

namespace Xv2CoreLib.IggyTexture
{
    //Each entry is a complete DDS file
    [YAXSerializeAs("IggyTexture")]
    public class IggyTextureFile
    {
        internal const string SIGNATURE = "oggytex";
        internal const int TABLE_OFFSET = 0x10;
        internal const int ENTRY_SIZE = 0x10;
        internal const int DATA_BYTE_ALIGNMENT = 0x80;

        [YAXCollection(YAXCollectionSerializationTypes.RecursiveWithNoContainingElement, EachElementName = "Texture")]
        public List<IggyTextureEntry> Entries { get; set; } = new List<IggyTextureEntry>();

        #region LoadSave
        public static IggyTextureFile Load(string path)
        {
            return Load(File.ReadAllBytes(path));
        }

        [FileLoad]
        public static IggyTextureFile Load(byte[] rawBytes)
        {
            return new Parser(rawBytes).iggyTextureFile;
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
        #endregion

        /// <summary>
        /// Add a DDS under a texture ID. The paired .iggy needs a bitmap record with the same character ID.
        /// Any DDS that the game loads works. To check one, load it with an <see cref="EMB_TextureEntry"/>.
        /// </summary>
        public void AddTexture(ushort textureId, byte[] dds)
        {
            if (!IsGameReadyDds(dds))
                throw new ArgumentException("IggyTextureFile.AddTexture: texture data must be a DDS file the game loads, see IsGameReadyDds.");

            if (Entries.Any(entry => entry.TextureId == textureId))
                throw new ArgumentException($"IggyTextureFile.AddTexture: texture ID {textureId} already exists.");

            Entries.Add(new IggyTextureEntry() { TextureId = textureId, Data = dds });
            Entries.Sort((a, b) => a.TextureId.CompareTo(b.TextureId));
        }

        public const int DDS_HEADER_SIZE = 128;
        internal const int DX10_HEADER_SIZE = 20;
        //The FourCC of a DDS with uncompressed pixels
        public const string UNCOMPRESSED_FOURCC = "\0\0\0\0";
        public const string VANILLA_FORMATS = "Vanilla textures of both games are DXT1, DXT5, 32-bit or 8-bit uncompressed.";

        /// <summary>Null when the bytes are not a DDS file. Bits is the bits per pixel of uncompressed pixels.</summary>
        public static (int Width, int Height, string FourCC, int Bits)? ReadDdsHeader(byte[] dds)
        {
            if (dds == null || dds.Length < DDS_HEADER_SIZE || BitConverter.ToInt32(dds, 0) != EMB_TextureEntry.DDS_SIGNATURE)
                return null;

            return (BitConverter.ToInt32(dds, 0x10), BitConverter.ToInt32(dds, 0x0C), Encoding.ASCII.GetString(dds, 0x54, 4), BitConverter.ToInt32(dds, 0x58));
        }

        public static string GetFormatName((int Width, int Height, string FourCC, int Bits)? header)
        {
            if (header == null)
                return "Not DDS";

            return header.Value.FourCC != UNCOMPRESSED_FOURCC ? header.Value.FourCC : $"Uncompressed {header.Value.Bits}-bit";
        }

        /// <summary>
        /// A DDS in a format the game loads (DXT1, DXT3, DXT5, BC4, BC5, DX10 BC1 to BC7 or 8 to 32-bit uncompressed) with data
        /// for its whole top level. Block-compressed sides must be multiples of 4, or D3D11 rejects the texture.
        /// </summary>
        public static bool IsGameReadyDds(byte[] dds)
        {
            var header = ReadDdsHeader(dds);

            if (header == null)
                return false;

            var (width, height, fourCC, bitsPerPixel) = header.Value;
            int dataStart = DDS_HEADER_SIZE, blockBytes;

            if (width <= 0 || height <= 0)
                return false;

            switch (fourCC)
            {
                case "DXT1": case "ATI1": case "BC4U":
                    blockBytes = 8;
                    break;
                case "DXT3": case "DXT5": case "ATI2": case "BC5U":
                    blockBytes = 16;
                    break;
                case "DX10" when dds.Length >= DDS_HEADER_SIZE + DX10_HEADER_SIZE:
                    dataStart += DX10_HEADER_SIZE;
                    blockBytes = GetDx10BlockBytes(BitConverter.ToInt32(dds, DDS_HEADER_SIZE));

                    if (blockBytes == 0)
                        return false;
                    break;
                case UNCOMPRESSED_FOURCC:
                    return bitsPerPixel > 0 && bitsPerPixel % 8 == 0 && dds.Length >= dataStart + (long)width * height * bitsPerPixel / 8;
                default:
                    return false;
            }

            return width % 4 == 0 && height % 4 == 0 && dds.Length >= dataStart + (long)width / 4 * (height / 4) * blockBytes;
        }

        //0 for formats that are not block-compressed
        private static int GetDx10BlockBytes(int dxgiFormat)
        {
            switch (dxgiFormat)
            {
                case >= 70 and <= 72: //BC1
                case >= 79 and <= 81: //BC4
                    return 8;
                case >= 73 and <= 78: //BC2, BC3
                case >= 82 and <= 84: //BC5
                case >= 94 and <= 99: //BC6H, BC7
                    return 16;
                default:
                    return 0;
            }
        }
    }

    [YAXSerializeAs("Texture")]
    public class IggyTextureEntry : EmbEntry
    {
        //The character ID of the bitmap record in the paired .iggy
        [YAXAttributeForClass]
        [YAXSerializeAs("ID")]
        public ushort TextureId { get => (ushort)ID; set => ID = value; }
        //0 in .iggytex. In .iggyted: 0xFFFF = this entry has its own data, otherwise the ID of a .iggytex texture.
        [YAXAttributeForClass]
        public ushort SourceId { get; set; }
        [YAXAttributeForClass]
        public uint Reserved { get; set; }

        //XML only: the DDS file, relative to the XML folder. No DDS means an entry without data.
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Dds { get; set; }
        //XML only and for information: the DDS file decides them when the XML is read
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public int? Width { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public int? Height { get; set; }
        [YAXAttributeForClass]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string Format { get; set; }

        //Stale exporter bytes before the data (28 vanilla textures). The game never reads them.
        [YAXDontSerialize]
        public byte[] Padding { get; set; }

        [YAXAttributeForClass]
        [YAXSerializeAs("Padding")]
        [YAXErrorIfMissed(YAXExceptionTypes.Ignore)]
        public string PaddingHex
        {
            get => Padding != null ? Iggy.Parser.HexText(Padding) : null;
            set => Padding = value != null ? Iggy.Deserializer.ParseHex(value) : null;
        }

        internal void ReadDdsInfo()
        {
            var header = IggyTextureFile.ReadDdsHeader(Data);
            Width = header?.Width;
            Height = header?.Height;
            Format = IggyTextureFile.GetFormatName(header);
        }
    }
}
