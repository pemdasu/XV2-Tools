using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Xv2CoreLib.ABC
{
    internal class Deserializer
    {
        private readonly MemoryStream stream = new MemoryStream();

        public byte[] WriteAbc(Abc abc)
        {
            if (abc.Classes.Count != abc.Instances.Count)
                throw new InvalidDataException($"Abc.Write: {abc.Instances.Count} instances but {abc.Classes.Count} classes.");

            UInt16(abc.MinorVersion);
            UInt16(abc.MajorVersion);

            WritePoolCount(abc, Abc.IntPool, abc.Ints.Count);
            for (int i = 1; i < abc.Ints.Count; i++)
                U32((uint)abc.Ints[i]);

            WritePoolCount(abc, Abc.UIntPool, abc.UInts.Count);
            for (int i = 1; i < abc.UInts.Count; i++)
                U32(abc.UInts[i]);

            WritePoolCount(abc, Abc.DoublePool, abc.Doubles.Count);
            for (int i = 1; i < abc.Doubles.Count; i++)
                Bytes(BitConverter.GetBytes(abc.Doubles[i]));

            WritePoolCount(abc, Abc.StringPool, abc.Strings.Count);
            for (int i = 1; i < abc.Strings.Count; i++)
                String(abc.Strings[i]);

            WritePoolCount(abc, Abc.NamespacePool, abc.Namespaces.Count);
            for (int i = 1; i < abc.Namespaces.Count; i++)
            {
                Byte((byte)abc.Namespaces[i].Kind);
                U30(abc.Namespaces[i].Name);
            }

            WritePoolCount(abc, Abc.NamespaceSetPool, abc.NamespaceSets.Count);
            for (int i = 1; i < abc.NamespaceSets.Count; i++)
                U30ListWithCount(abc.NamespaceSets[i]);

            WritePoolCount(abc, Abc.MultinamePool, abc.Multinames.Count);
            for (int i = 1; i < abc.Multinames.Count; i++)
                WriteMultiname(abc.Multinames[i]);

            U30(abc.Methods.Count);
            foreach (AbcMethod method in abc.Methods)
                WriteMethod(method);

            U30(abc.Metadata.Count);
            foreach (AbcMetadata metadata in abc.Metadata)
            {
                if (metadata.Keys.Count != metadata.Values.Count)
                    throw new InvalidDataException($"Abc.Write: metadata {metadata.Name} has {metadata.Keys.Count} keys but {metadata.Values.Count} values.");

                U30(metadata.Name);
                U30(metadata.Keys.Count);
                U30List(metadata.Keys);
                U30List(metadata.Values);
            }

            U30(abc.Instances.Count);
            foreach (AbcInstance instance in abc.Instances)
            {
                U30(instance.Name);
                U30(instance.SuperName);
                Byte((byte)instance.Flags);

                if (instance.Flags.HasFlag(AbcInstanceFlags.ProtectedNs))
                    U30(instance.ProtectedNs);

                U30ListWithCount(instance.Interfaces);
                U30(instance.Init);
                WriteTraits(instance.Traits);
            }

            foreach (AbcClass abcClass in abc.Classes)
            {
                U30(abcClass.Init);
                WriteTraits(abcClass.Traits);
            }

            U30(abc.Scripts.Count);
            foreach (AbcScript script in abc.Scripts)
            {
                U30(script.Init);
                WriteTraits(script.Traits);
            }

            U30(abc.MethodBodies.Count);
            foreach (AbcMethodBody body in abc.MethodBodies)
                WriteMethodBody(body);

            return ToArray();
        }

        private void WritePoolCount(Abc abc, int pool, int countWithDefault)
        {
            U30(countWithDefault == 1 && abc.EmptyPoolCountIsZero[pool] ? 0 : countWithDefault);
        }

        private void WriteMultiname(AbcMultiname multiname)
        {
            Byte((byte)multiname.Kind);

            switch (multiname.Kind)
            {
                case AbcMultinameKind.QName:
                case AbcMultinameKind.QNameA:
                    U30(multiname.Namespace);
                    U30(multiname.Name);
                    break;
                case AbcMultinameKind.RTQName:
                case AbcMultinameKind.RTQNameA:
                    U30(multiname.Name);
                    break;
                case AbcMultinameKind.RTQNameL:
                case AbcMultinameKind.RTQNameLA:
                    break;
                case AbcMultinameKind.Multiname:
                case AbcMultinameKind.MultinameA:
                    U30(multiname.Name);
                    U30(multiname.NamespaceSet);
                    break;
                case AbcMultinameKind.MultinameL:
                case AbcMultinameKind.MultinameLA:
                    U30(multiname.NamespaceSet);
                    break;
                case AbcMultinameKind.TypeName:
                    U30(multiname.Type);
                    U30ListWithCount(multiname.TypeParameters);
                    break;
                default:
                    throw new InvalidDataException($"Abc.Write: unknown multiname kind 0x{(byte)multiname.Kind:X2}.");
            }
        }

        private void WriteMethod(AbcMethod method)
        {
            bool hasParamNames = method.Flags.HasFlag(AbcMethodFlags.HasParamNames);

            if (hasParamNames && method.ParamNames.Count != method.ParamTypes.Count)
                throw new InvalidDataException($"Abc.Write: method {method.Name} has {method.ParamTypes.Count} params but {method.ParamNames.Count} param names.");

            U30(method.ParamTypes.Count);
            U30(method.ReturnType);
            U30List(method.ParamTypes);
            U30(method.Name);
            Byte((byte)method.Flags);

            if (method.Flags.HasFlag(AbcMethodFlags.HasOptional))
            {
                U30(method.Options.Count);
                foreach (AbcOption option in method.Options)
                {
                    U30(option.Value);
                    Byte((byte)option.Kind);
                }
            }

            if (hasParamNames)
                U30List(method.ParamNames);
        }

        private void WriteTraits(List<AbcTrait> traits)
        {
            U30(traits.Count);

            foreach (AbcTrait trait in traits)
            {
                U30(trait.Name);
                Byte((byte)((byte)trait.Kind | (byte)trait.Attributes));

                switch (trait.Kind)
                {
                    case AbcTraitKind.Slot:
                    case AbcTraitKind.Const:
                        U30(trait.SlotId);
                        U30(trait.TypeName);
                        U30(trait.ValueIndex);

                        if (trait.ValueIndex != 0)
                            Byte((byte)trait.ValueKind);
                        break;
                    case AbcTraitKind.Method:
                    case AbcTraitKind.Getter:
                    case AbcTraitKind.Setter:
                        U30(trait.DispId);
                        U30(trait.Method);
                        break;
                    case AbcTraitKind.Class:
                        U30(trait.SlotId);
                        U30(trait.Class);
                        break;
                    case AbcTraitKind.Function:
                        U30(trait.SlotId);
                        U30(trait.Method);
                        break;
                    default:
                        throw new InvalidDataException($"Abc.Write: unknown trait kind {trait.Kind}.");
                }

                if (trait.Attributes.HasFlag(AbcTraitAttributes.Metadata))
                    U30ListWithCount(trait.Metadata);
            }
        }

        private void WriteMethodBody(AbcMethodBody body)
        {
            U30(body.Method);
            U30(body.MaxStack);
            U30(body.LocalCount);
            U30(body.InitScopeDepth);
            U30(body.MaxScopeDepth);
            U30(body.Code.Length);
            Bytes(body.Code);
            U30(body.Exceptions.Count);

            foreach (AbcException exception in body.Exceptions)
            {
                U30(exception.From);
                U30(exception.To);
                U30(exception.Target);
                U30(exception.Type);
                U30(exception.VarName);
            }

            WriteTraits(body.Traits);
        }

        #region Bytes
        public int Position => (int)stream.Length;

        public void Byte(byte value) => stream.WriteByte(value);

        public void UInt16(ushort value)
        {
            Byte((byte)value);
            Byte((byte)(value >> 8));
        }

        public void S24(int value)
        {
            Byte((byte)value);
            Byte((byte)(value >> 8));
            Byte((byte)(value >> 16));
        }

        public void Bytes(byte[] bytes) => stream.Write(bytes, 0, bytes.Length);

        public void U32(uint value)
        {
            do
            {
                byte next = (byte)(value & 0x7F);
                value >>= 7;
                Byte(value != 0 ? (byte)(next | 0x80) : next);
            }
            while (value != 0);
        }

        public void U30(int value)
        {
            if (value < 0)
                throw new InvalidDataException($"Abc.Write: {value} is not a valid u30.");

            U32((uint)value);
        }

        public void U30List(List<int> values)
        {
            foreach (int value in values)
                U30(value);
        }

        public void U30ListWithCount(List<int> values)
        {
            U30(values.Count);
            U30List(values);
        }

        public void String(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            U30(bytes.Length);
            Bytes(bytes);
        }

        public byte[] ToArray() => stream.ToArray();
        #endregion
    }
}
