using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Xv2CoreLib.ABC
{
    internal class Parser
    {
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private readonly byte[] data;
        public int Position;

        public Parser(byte[] data)
        {
            this.data = data;
        }

        public Abc ReadAbc()
        {
            var abc = new Abc
            {
                MinorVersion = UInt16(),
                MajorVersion = UInt16()
            };

            for (int i = ReadPoolCount(abc, Abc.IntPool); i > 0; i--)
                abc.Ints.Add((int)U32());

            for (int i = ReadPoolCount(abc, Abc.UIntPool); i > 0; i--)
                abc.UInts.Add(U32());

            for (int i = ReadPoolCount(abc, Abc.DoublePool); i > 0; i--)
                abc.Doubles.Add(BitConverter.ToDouble(Bytes(8), 0));

            for (int i = ReadPoolCount(abc, Abc.StringPool); i > 0; i--)
                abc.Strings.Add(String());

            for (int i = ReadPoolCount(abc, Abc.NamespacePool); i > 0; i--)
                abc.Namespaces.Add(new AbcNamespace() { Kind = (AbcNamespaceKind)Byte(), Name = U30() });

            for (int i = ReadPoolCount(abc, Abc.NamespaceSetPool); i > 0; i--)
                abc.NamespaceSets.Add(U30List(U30()));

            for (int i = ReadPoolCount(abc, Abc.MultinamePool); i > 0; i--)
                abc.Multinames.Add(ReadMultiname());

            for (int i = U30(); i > 0; i--)
                abc.Methods.Add(ReadMethod());

            for (int i = U30(); i > 0; i--)
            {
                var metadata = new AbcMetadata() { Name = U30() };
                int itemCount = U30();
                metadata.Keys = U30List(itemCount);
                metadata.Values = U30List(itemCount);
                abc.Metadata.Add(metadata);
            }

            int classCount = U30();

            for (int i = 0; i < classCount; i++)
            {
                var instance = new AbcInstance()
                {
                    Name = U30(),
                    SuperName = U30(),
                    Flags = (AbcInstanceFlags)Byte()
                };

                if (instance.Flags.HasFlag(AbcInstanceFlags.ProtectedNs))
                    instance.ProtectedNs = U30();

                instance.Interfaces = U30List(U30());
                instance.Init = U30();
                instance.Traits = ReadTraits();
                abc.Instances.Add(instance);
            }

            for (int i = 0; i < classCount; i++)
                abc.Classes.Add(new AbcClass() { Init = U30(), Traits = ReadTraits() });

            for (int i = U30(); i > 0; i--)
                abc.Scripts.Add(new AbcScript() { Init = U30(), Traits = ReadTraits() });

            for (int i = U30(); i > 0; i--)
                abc.MethodBodies.Add(ReadMethodBody());

            if (Position != data.Length)
                throw new InvalidDataException($"Abc.Read: {data.Length - Position} bytes left after the last method body.");

            return abc;
        }

        private int ReadPoolCount(Abc abc, int pool)
        {
            int count = U30();
            abc.EmptyPoolCountIsZero[pool] = count == 0;
            return Math.Max(count - 1, 0);
        }

        private AbcMultiname ReadMultiname()
        {
            var multiname = new AbcMultiname() { Kind = (AbcMultinameKind)Byte() };

            switch (multiname.Kind)
            {
                case AbcMultinameKind.QName:
                case AbcMultinameKind.QNameA:
                    multiname.Namespace = U30();
                    multiname.Name = U30();
                    break;
                case AbcMultinameKind.RTQName:
                case AbcMultinameKind.RTQNameA:
                    multiname.Name = U30();
                    break;
                case AbcMultinameKind.RTQNameL:
                case AbcMultinameKind.RTQNameLA:
                    break;
                case AbcMultinameKind.Multiname:
                case AbcMultinameKind.MultinameA:
                    multiname.Name = U30();
                    multiname.NamespaceSet = U30();
                    break;
                case AbcMultinameKind.MultinameL:
                case AbcMultinameKind.MultinameLA:
                    multiname.NamespaceSet = U30();
                    break;
                case AbcMultinameKind.TypeName:
                    multiname.Type = U30();
                    multiname.TypeParameters = U30List(U30());
                    break;
                default:
                    throw new InvalidDataException($"Abc.Read: unknown multiname kind 0x{(byte)multiname.Kind:X2} at 0x{Position - 1:X}.");
            }

            return multiname;
        }

        private AbcMethod ReadMethod()
        {
            int paramCount = U30();
            var method = new AbcMethod()
            {
                ReturnType = U30(),
                ParamTypes = U30List(paramCount),
                Name = U30(),
                Flags = (AbcMethodFlags)Byte()
            };

            if (method.Flags.HasFlag(AbcMethodFlags.HasOptional))
            {
                for (int i = U30(); i > 0; i--)
                    method.Options.Add(new AbcOption() { Value = U30(), Kind = (AbcConstantKind)Byte() });
            }

            if (method.Flags.HasFlag(AbcMethodFlags.HasParamNames))
                method.ParamNames = U30List(paramCount);

            return method;
        }

        private List<AbcTrait> ReadTraits()
        {
            var traits = new List<AbcTrait>();

            for (int i = U30(); i > 0; i--)
            {
                var trait = new AbcTrait() { Name = U30() };
                byte kind = Byte();
                trait.Kind = (AbcTraitKind)(kind & 0x0F);
                trait.Attributes = (AbcTraitAttributes)(kind & 0xF0);

                switch (trait.Kind)
                {
                    case AbcTraitKind.Slot:
                    case AbcTraitKind.Const:
                        trait.SlotId = U30();
                        trait.TypeName = U30();
                        trait.ValueIndex = U30();

                        if (trait.ValueIndex != 0)
                            trait.ValueKind = (AbcConstantKind)Byte();
                        break;
                    case AbcTraitKind.Method:
                    case AbcTraitKind.Getter:
                    case AbcTraitKind.Setter:
                        trait.DispId = U30();
                        trait.Method = U30();
                        break;
                    case AbcTraitKind.Class:
                        trait.SlotId = U30();
                        trait.Class = U30();
                        break;
                    case AbcTraitKind.Function:
                        trait.SlotId = U30();
                        trait.Method = U30();
                        break;
                    default:
                        throw new InvalidDataException($"Abc.Read: unknown trait kind 0x{kind:X2} at 0x{Position - 1:X}.");
                }

                if (trait.Attributes.HasFlag(AbcTraitAttributes.Metadata))
                    trait.Metadata = U30List(U30());

                traits.Add(trait);
            }

            return traits;
        }

        private AbcMethodBody ReadMethodBody()
        {
            var body = new AbcMethodBody()
            {
                Method = U30(),
                MaxStack = U30(),
                LocalCount = U30(),
                InitScopeDepth = U30(),
                MaxScopeDepth = U30()
            };

            body.Code = Bytes(U30());

            for (int i = U30(); i > 0; i--)
            {
                body.Exceptions.Add(new AbcException()
                {
                    From = U30(),
                    To = U30(),
                    Target = U30(),
                    Type = U30(),
                    VarName = U30()
                });
            }

            body.Traits = ReadTraits();
            return body;
        }

        #region Bytes
        public bool AtEnd => Position >= data.Length;

        public byte Byte()
        {
            if (Position >= data.Length)
                throw new InvalidDataException($"Abc: read past the end of the data (0x{data.Length:X} bytes).");

            return data[Position++];
        }

        public ushort UInt16() => (ushort)(Byte() | Byte() << 8);

        public int S24() => Byte() | Byte() << 8 | (sbyte)Byte() << 16;

        public byte[] Bytes(int length)
        {
            if (length < 0 || Position + length > data.Length)
                throw new InvalidDataException($"Abc: {length} bytes at 0x{Position:X} go past the end of the data.");

            byte[] bytes = data.GetRange(Position, length);
            Position += length;
            return bytes;
        }

        public uint U32()
        {
            uint result = 0;

            for (int shift = 0; shift < 35; shift += 7)
            {
                byte value = Byte();
                result |= (uint)(value & 0x7F) << shift;

                if ((value & 0x80) == 0)
                    break;
            }

            return result;
        }

        public int U30() => (int)U32();

        public List<int> U30List(int count)
        {
            var values = new List<int>(count);

            for (int i = 0; i < count; i++)
                values.Add(U30());

            return values;
        }

        public string String()
        {
            int start = Position;
            int length = U30();

            if (Position + length > data.Length)
                throw new InvalidDataException($"Abc: string at 0x{start:X} goes past the end of the data.");

            try
            {
                return StrictUtf8.GetString(data, Position, length);
            }
            catch (DecoderFallbackException)
            {
                throw new InvalidDataException($"Abc.Read: string at 0x{start:X} is not valid UTF-8.");
            }
            finally
            {
                Position += length;
            }
        }
        #endregion
    }
}
