using System;
using System.IO;
using System.Linq;
using YAXLib;

namespace Xv2CoreLib.IggyTexture
{
    public class Parser
    {
        byte[] rawBytes;
        public IggyTextureFile iggyTextureFile { get; private set; } = new IggyTextureFile();

        /// <summary>With writeXml, writes location.xml and each texture as a DDS file in the folder location_textures, named by texture ID.</summary>
        public Parser(string location, bool writeXml)
        {
            rawBytes = File.ReadAllBytes(location);
            Parse();

            if (writeXml)
                WriteXml(location);
        }

        public Parser(byte[] bytes)
        {
            rawBytes = bytes;
            Parse();
        }

        private void Parse()
        {
            if (rawBytes.Length < IggyTextureFile.TABLE_OFFSET || rawBytes.ReadFixedStringASCII(0, 8) != IggyTextureFile.SIGNATURE)
                throw new InvalidDataException("IggyTextureFile.Load: oggytex signature not found. This is not a .iggytex file.");

            int count = BitConverter.ToInt32(rawBytes, 8);
            int tableOffset = BitConverter.ToInt32(rawBytes, 12);

            if (tableOffset != IggyTextureFile.TABLE_OFFSET)
                throw new InvalidDataException($"IggyTextureFile.Load: unexpected table offset 0x{tableOffset:X}.");

            if (count < 0 || IggyTextureFile.TABLE_OFFSET + IggyTextureFile.ENTRY_SIZE * (long)count > rawBytes.Length)
                throw new InvalidDataException($"IggyTextureFile.Load: entry count {count} does not fit in the file.");

            int dataEnd = IggyTextureFile.TABLE_OFFSET + IggyTextureFile.ENTRY_SIZE * count;

            for (int i = 0; i < count; i++)
            {
                int tableEntry = IggyTextureFile.TABLE_OFFSET + IggyTextureFile.ENTRY_SIZE * i;
                int dataSize = BitConverter.ToInt32(rawBytes, tableEntry + 4);
                int dataOffset = BitConverter.ToInt32(rawBytes, tableEntry + 8);
                var entry = new IggyTextureEntry()
                {
                    TextureId = BitConverter.ToUInt16(rawBytes, tableEntry),
                    SourceId = BitConverter.ToUInt16(rawBytes, tableEntry + 2),
                    Reserved = BitConverter.ToUInt32(rawBytes, tableEntry + 12)
                };

                if (dataSize > 0)
                {
                    if (dataOffset < 0 || dataOffset + (long)dataSize > rawBytes.Length)
                        throw new InvalidDataException($"IggyTextureFile.Load: texture {entry.TextureId} lies outside the file.");

                    entry.Data = rawBytes.GetRange(dataOffset, dataSize);

                    if (dataOffset > dataEnd && rawBytes.Skip(dataEnd).Take(dataOffset - dataEnd).Any(value => value != 0))
                        entry.Padding = rawBytes.GetRange(dataEnd, dataOffset - dataEnd);

                    dataEnd = dataOffset + dataSize;
                }

                iggyTextureFile.Entries.Add(entry);
            }
        }

        private void WriteXml(string location)
        {
            string folderName = Path.GetFileName(location) + "_textures";
            string folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(location)), folderName);

            Directory.CreateDirectory(folder);

            foreach (IggyTextureEntry entry in iggyTextureFile.Entries.Where(entry => !entry.IsNull()))
            {
                entry.Dds = $"{folderName}/{entry.TextureId}.dds";
                File.WriteAllBytes(Path.Combine(folder, $"{entry.TextureId}.dds"), entry.Data);
                entry.ReadDdsInfo();
            }

            YAXSerializer serializer = new YAXSerializer(typeof(IggyTextureFile), YAXSerializationOptions.DontSerializeNullObjects);
            serializer.SerializeToFile(iggyTextureFile, location + ".xml");
        }
    }
}
