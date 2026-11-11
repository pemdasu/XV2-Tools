using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using YAXLib;

namespace Xv2CoreLib.IggyTexture
{
    public class Deserializer
    {
        public IggyTextureFile iggyTextureFile { get; private set; }
        public byte[] bytes { get; private set; }

        /// <summary>Read the XML and the DDS files it names, and write the texture file next to it.</summary>
        public Deserializer(string location)
        {
            YAXSerializer serializer = new YAXSerializer(typeof(IggyTextureFile), YAXSerializationOptions.DontSerializeNullObjects);
            iggyTextureFile = (IggyTextureFile)serializer.DeserializeFromFile(location);
            string folder = Path.GetDirectoryName(Path.GetFullPath(location));
            //YAX reads an empty list as null
            iggyTextureFile.Entries ??= new List<IggyTextureEntry>();

            foreach (IggyTextureEntry entry in iggyTextureFile.Entries)
            {
                string dds = entry.Dds != null ? Path.Combine(folder, entry.Dds) : null;

                if (dds != null && !File.Exists(dds))
                    throw new FileNotFoundException($"IggyTexture.Deserializer: the DDS of texture {entry.TextureId} was not found: {dds}");

                entry.Data = dds != null ? File.ReadAllBytes(dds) : Array.Empty<byte>();
            }

            Write();
            File.WriteAllBytes(Path.Combine(folder, Path.GetFileNameWithoutExtension(location)), bytes);
        }

        public Deserializer(IggyTextureFile file)
        {
            iggyTextureFile = file;
            Write();
        }

        //Each texture starts at the next 0x80 boundary in table order. Padding is zero, except an entry's own Padding
        //bytes when they still fill the gap exactly.
        private void Write()
        {
            List<IggyTextureEntry> entries = iggyTextureFile.Entries;
            //The game binds each texture by ID, so IDs must be unique
            HashSet<int> ids = new HashSet<int>();

            foreach (IggyTextureEntry entry in entries)
            {
                if (!ids.Add(entry.TextureId))
                    throw new InvalidOperationException($"IggyTextureFile.SaveToBytes: texture ID {entry.TextureId} is used more than once.");
            }

            int fileSize = IggyTextureFile.TABLE_OFFSET + IggyTextureFile.ENTRY_SIZE * entries.Count;

            foreach (IggyTextureEntry entry in entries.Where(entry => !entry.IsNull()))
                fileSize += Utils.CalculatePadding(fileSize, IggyTextureFile.DATA_BYTE_ALIGNMENT) + entry.Data.Length;

            byte[] buffer = new byte[fileSize];
            Span<byte> span = buffer;

            buffer.WriteStringASCII(0, IggyTextureFile.SIGNATURE);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(8, 4), entries.Count);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(12, 4), IggyTextureFile.TABLE_OFFSET);

            int dataPosition = IggyTextureFile.TABLE_OFFSET + IggyTextureFile.ENTRY_SIZE * entries.Count;

            for (int i = 0; i < entries.Count; i++)
            {
                IggyTextureEntry entry = entries[i];
                int tableEntry = IggyTextureFile.TABLE_OFFSET + IggyTextureFile.ENTRY_SIZE * i;
                int dataOffset = 0;

                if (!entry.IsNull())
                {
                    int padding = Utils.CalculatePadding(dataPosition, IggyTextureFile.DATA_BYTE_ALIGNMENT);

                    if (entry.Padding?.Length == padding)
                        Buffer.BlockCopy(entry.Padding, 0, buffer, dataPosition, padding);

                    dataPosition += padding;
                    dataOffset = dataPosition;
                    Buffer.BlockCopy(entry.Data, 0, buffer, dataPosition, entry.Data.Length);
                    dataPosition += entry.Data.Length;
                }

                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(tableEntry, 2), entry.TextureId);
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(tableEntry + 2, 2), entry.SourceId);
                BinaryPrimitives.WriteInt32LittleEndian(span.Slice(tableEntry + 4, 4), entry.Data?.Length ?? 0);
                BinaryPrimitives.WriteInt32LittleEndian(span.Slice(tableEntry + 8, 4), dataOffset);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(tableEntry + 12, 4), entry.Reserved);
            }

            bytes = buffer;
        }
    }
}
