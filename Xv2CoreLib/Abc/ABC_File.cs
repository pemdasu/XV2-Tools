using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Xv2CoreLib.ABC
{
    public enum AbcMultinameKind : byte
    {
        QName = 0x07,
        QNameA = 0x0D,
        RTQName = 0x0F,
        RTQNameA = 0x10,
        RTQNameL = 0x11,
        RTQNameLA = 0x12,
        Multiname = 0x09,
        MultinameA = 0x0E,
        MultinameL = 0x1B,
        MultinameLA = 0x1C,
        TypeName = 0x1D
    }

    //The names are the kind names of the assembler text
    public enum AbcNamespaceKind : byte
    {
        PrivateNamespace = 0x05,
        Namespace = 0x08,
        PackageNamespace = 0x16,
        PackageInternalNs = 0x17,
        ProtectedNamespace = 0x18,
        ExplicitNamespace = 0x19,
        StaticProtectedNs = 0x1A
    }

    //A constant of an AbcNamespaceKind value holds a namespace index. The names are the kind names of the assembler text.
    public enum AbcConstantKind : byte
    {
        Undefined = 0x00,
        Utf8 = 0x01,
        Int = 0x03,
        UInt = 0x04,
        Double = 0x06,
        False = 0x0A,
        True = 0x0B,
        Null = 0x0C
    }

    [Flags]
    public enum AbcMethodFlags : byte
    {
        NeedArguments = 0x01,
        NeedActivation = 0x02,
        NeedRest = 0x04,
        HasOptional = 0x08,
        SetDxns = 0x40,
        HasParamNames = 0x80
    }

    [Flags]
    public enum AbcInstanceFlags : byte
    {
        Sealed = 0x01,
        Final = 0x02,
        Interface = 0x04,
        ProtectedNs = 0x08
    }

    public enum AbcTraitKind : byte
    {
        Slot = 0,
        Method = 1,
        Getter = 2,
        Setter = 3,
        Class = 4,
        Function = 5,
        Const = 6
    }

    [Flags]
    public enum AbcTraitAttributes : byte
    {
        Final = 0x10,
        Override = 0x20,
        Metadata = 0x40
    }

    public class AbcNamespace
    {
        public AbcNamespaceKind Kind;
        public int Name;
    }

    /// <summary>Only the fields that belong to <see cref="Kind"/> are used.</summary>
    public class AbcMultiname
    {
        public AbcMultinameKind Kind;
        public int Namespace;
        public int Name;
        public int NamespaceSet;
        //TypeName (Vector.<T>): the generic type and its parameters, all multiname indices
        public int Type;
        public List<int> TypeParameters = new List<int>();
    }

    public class AbcOption
    {
        public int Value;
        public AbcConstantKind Kind;
    }

    public class AbcMethod
    {
        public int ReturnType;
        public List<int> ParamTypes = new List<int>();
        public int Name;
        public AbcMethodFlags Flags;
        public List<AbcOption> Options = new List<AbcOption>();
        public List<int> ParamNames = new List<int>();
    }

    /// <summary>The file stores every key and then every value, not key and value pairs as the overview says.</summary>
    public class AbcMetadata
    {
        public int Name;
        public List<int> Keys = new List<int>();
        public List<int> Values = new List<int>();
    }

    public class AbcTrait
    {
        public int Name;
        public AbcTraitKind Kind;
        public AbcTraitAttributes Attributes;
        public int SlotId;
        public int TypeName;
        public int ValueIndex;
        public AbcConstantKind ValueKind;
        public int DispId;
        public int Method;
        public int Class;
        public List<int> Metadata = new List<int>();
    }

    public class AbcInstance
    {
        public int Name;
        public int SuperName;
        public AbcInstanceFlags Flags;
        public int ProtectedNs;
        public List<int> Interfaces = new List<int>();
        public int Init;
        public List<AbcTrait> Traits = new List<AbcTrait>();
    }

    public class AbcClass
    {
        public int Init;
        public List<AbcTrait> Traits = new List<AbcTrait>();
    }

    public class AbcScript
    {
        public int Init;
        public List<AbcTrait> Traits = new List<AbcTrait>();
    }

    /// <summary>From, To and Target are byte offsets in the method body code.</summary>
    public class AbcException
    {
        public int From;
        public int To;
        public int Target;
        public int Type;
        public int VarName;
    }

    public class AbcMethodBody
    {
        public int Method;
        public int MaxStack;
        public int LocalCount;
        public int InitScopeDepth;
        public int MaxScopeDepth;
        public byte[] Code;
        public List<AbcException> Exceptions = new List<AbcException>();
        public List<AbcTrait> Traits = new List<AbcTrait>();
    }

    /// <summary>
    /// ActionScript 3 bytecode (AVM2 overview, chapter 4). Fields hold the raw pool indices.
    /// The pool lists keep entry 0 (the implied default), so pool[index] works for any index.
    /// </summary>
    public class Abc
    {
        public ushort MinorVersion;
        public ushort MajorVersion;
        public List<int> Ints = new List<int>() { 0 };
        public List<uint> UInts = new List<uint>() { 0 };
        public List<double> Doubles = new List<double>() { double.NaN };
        public List<string> Strings = new List<string>() { null };
        public List<AbcNamespace> Namespaces = new List<AbcNamespace>() { null };
        public List<List<int>> NamespaceSets = new List<List<int>>() { null };
        public List<AbcMultiname> Multinames = new List<AbcMultiname>() { null };
        public List<AbcMethod> Methods = new List<AbcMethod>();
        public List<AbcMetadata> Metadata = new List<AbcMetadata>();
        public List<AbcInstance> Instances = new List<AbcInstance>();
        public List<AbcClass> Classes = new List<AbcClass>();
        public List<AbcScript> Scripts = new List<AbcScript>();
        public List<AbcMethodBody> MethodBodies = new List<AbcMethodBody>();

        //Pool numbers, in file order
        internal const int IntPool = 0, UIntPool = 1, DoublePool = 2, StringPool = 3, NamespacePool = 4, NamespaceSetPool = 5, MultinamePool = 6;

        internal const int POOL_COUNT = 7;

        //A pool count of 0 and a count of 1 both mean "no entries". Keep which one the file used, in pool order.
        internal readonly bool[] EmptyPoolCountIsZero = new bool[POOL_COUNT];

        #region Pool keys
        //Per pool: the first index of each value key
        internal static Dictionary<string, int>[] BuildFirstIndex(Abc abc)
        {
            var firstIndex = new Dictionary<string, int>[POOL_COUNT];

            for (int pool = 0; pool < POOL_COUNT; pool++)
            {
                firstIndex[pool] = new Dictionary<string, int>();

                for (int i = PoolCount(abc, pool) - 1; i > 0; i--)
                    firstIndex[pool][PoolKey(abc, pool, i)] = i;
            }

            return firstIndex;
        }

        internal static int PoolCount(Abc abc, int pool)
        {
            switch (pool)
            {
                case IntPool: return abc.Ints.Count;
                case UIntPool: return abc.UInts.Count;
                case DoublePool: return abc.Doubles.Count;
                case StringPool: return abc.Strings.Count;
                case NamespacePool: return abc.Namespaces.Count;
                case NamespaceSetPool: return abc.NamespaceSets.Count;
                default: return abc.Multinames.Count;
            }
        }

        /// <summary>Two entries of one pool with the same key hold the same value.</summary>
        internal static string PoolKey(Abc abc, int pool, int index)
        {
            switch (pool)
            {
                case IntPool: return IntKey(abc.Ints[index]);
                case UIntPool: return UIntKey(abc.UInts[index]);
                case DoublePool: return DoubleKey(abc.Doubles[index]);
                case StringPool: return abc.Strings[index];
                case NamespacePool: return NamespaceKey(abc.Namespaces[index]);
                case NamespaceSetPool: return NamespaceSetKey(abc.NamespaceSets[index]);
                default: return MultinameKey(abc.Multinames[index]);
            }
        }

        internal static string IntKey(int value) => value.ToString(CultureInfo.InvariantCulture);

        internal static string UIntKey(uint value) => value.ToString(CultureInfo.InvariantCulture);

        internal static string DoubleKey(double value) => BitConverter.DoubleToInt64Bits(value).ToString(CultureInfo.InvariantCulture);

        internal static string NamespaceKey(AbcNamespace ns) => $"{(byte)ns.Kind}:{ns.Name}";

        internal static string NamespaceSetKey(List<int> set) => string.Join(",", set);

        internal static string MultinameKey(AbcMultiname multiname)
        {
            return $"{(byte)multiname.Kind}:{multiname.Namespace}:{multiname.Name}:{multiname.NamespaceSet}:{multiname.Type}:{string.Join(",", multiname.TypeParameters)}";
        }
        #endregion

        public static Abc Read(byte[] bytes)
        {
            return new Parser(bytes).ReadAbc();
        }

        public byte[] Write()
        {
            return new Deserializer().WriteAbc(this);
        }

        #region Names
        /// <summary>"package.Name" for a QName, the bare name for other named kinds, "*" for index 0.</summary>
        public string GetMultinameText(int index)
        {
            if (index == 0)
                return "*";

            AbcMultiname multiname = Multinames[index];

            switch (multiname.Kind)
            {
                case AbcMultinameKind.QName:
                case AbcMultinameKind.QNameA:
                    string package = Strings[Namespaces[multiname.Namespace].Name];
                    return string.IsNullOrEmpty(package) ? Strings[multiname.Name] : $"{package}.{Strings[multiname.Name]}";
                case AbcMultinameKind.RTQName:
                case AbcMultinameKind.RTQNameA:
                case AbcMultinameKind.Multiname:
                case AbcMultinameKind.MultinameA:
                    return Strings[multiname.Name];
                case AbcMultinameKind.TypeName:
                    var parameters = multiname.TypeParameters.ConvertAll(GetMultinameText);
                    return $"{GetMultinameText(multiname.Type)}.<{string.Join(", ", parameters)}>";
                default:
                    return $"[{multiname.Kind}]";
            }
        }

        public static List<string> GetClassNames(byte[] abc)
        {
            Abc model = Read(abc);
            return model.Instances.ConvertAll(instance => model.GetMultinameText(instance.Name));
        }

        /// <summary>
        /// Names registered with ExternalInterface.addCallback (the string pushed last before each addCallback call).
        /// The game calls these to start and fill a menu.
        /// </summary>
        public static List<string> GetCallbackNames(byte[] abc)
        {
            Abc model = Read(abc);
            var names = new List<string>();

            foreach (AbcMethodBody body in model.MethodBodies)
            {
                string lastString = null;

                foreach (AbcInstruction instruction in AbcCode.Decode(body.Code))
                {
                    switch (instruction.Opcode.Name)
                    {
                        case "pushstring":
                            lastString = model.Strings[instruction.Operands[0]];
                            break;
                        case "callpropvoid" when lastString != null && model.GetMultinameText(instruction.Operands[0]) == "addCallback":
                            if (!names.Contains(lastString))
                                names.Add(lastString);

                            lastString = null;
                            break;
                    }
                }
            }

            return names;
        }
        #endregion

        #region Swf
        private const int TAG_END = 0, TAG_SHOW_FRAME = 1, TAG_FILE_ATTRIBUTES = 69, TAG_DO_ABC_PLAIN = 72, TAG_DO_ABC = 82;
        private const uint FILE_ATTRIBUTE_AS3 = 0x8;
        private const uint DO_ABC_LAZY_INITIALIZE = 1;
        private const int TWIPS = 20;

        /// <summary>The ABC of the one DoABC tag (72 or 82) of an uncompressed (FWS) or zlib (CWS) SWF.</summary>
        public static byte[] FromSwf(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            string signature = bytes.Length >= 8 ? Encoding.ASCII.GetString(bytes, 0, 3) : "";

            switch (signature)
            {
                case "FWS":
                    break;
                case "CWS":
                    //zlib stream: 2-byte head, deflate data, adler32
                    using (var input = new MemoryStream(bytes, 10, bytes.Length - 10))
                    using (var deflate = new DeflateStream(input, CompressionMode.Decompress))
                    using (var output = new MemoryStream())
                    {
                        output.Write(bytes, 0, 8);
                        deflate.CopyTo(output);
                        bytes = output.ToArray();
                    }
                    break;
                case "ZWS":
                    throw new InvalidDataException($"Abc.FromSwf: {path} is LZMA compressed. Save it uncompressed or with zlib (mxmlc does by default).");
                default:
                    throw new InvalidDataException($"Abc.FromSwf: {path} is not a .swf file.");
            }

            int rectSize = (5 + 4 * (bytes[8] >> 3) + 7) / 8;
            int position = 8 + rectSize + 4;
            var abcs = new List<byte[]>();

            while (position + 2 <= bytes.Length)
            {
                ushort head = BitConverter.ToUInt16(bytes, position);
                int code = head >> 6;
                int length = head & 0x3F;
                position += 2;

                if (length == 0x3F)
                {
                    length = BitConverter.ToInt32(bytes, position);
                    position += 4;
                }

                if (length < 0 || position + length > bytes.Length)
                    throw new InvalidDataException($"Abc.FromSwf: tag {code} at 0x{position:X} runs past the end of {path}.");

                switch (code)
                {
                    case TAG_DO_ABC_PLAIN:
                        abcs.Add(bytes.GetRange(position, length));
                        break;
                    case TAG_DO_ABC:
                        int name = Array.IndexOf(bytes, (byte)0, position + 4);
                        abcs.Add(bytes.GetRange(name + 1, position + length - name - 1));
                        break;
                }

                position += length;

                if (code == TAG_END)
                    break;
            }

            if (abcs.Count != 1)
                throw new InvalidDataException($"Abc.FromSwf: {path} has {abcs.Count} DoABC tags. The movie needs exactly one, with all of its classes.");

            return abcs[0];
        }

        //The smallest SWF that holds a movie's ABC. JPEXS/FFDec opens it.
        internal static void WriteSwf(string path, byte[] abc, byte version, int width, int height, float frameRate)
        {
            var body = new List<byte>();
            body.AddRange(WriteRect(width * TWIPS, height * TWIPS));
            //Frame rate is 8.8 fixed point
            body.AddRange(BitConverter.GetBytes((ushort)Math.Round(frameRate * 256)));
            body.AddRange(BitConverter.GetBytes((ushort)1));
            WriteTag(body, TAG_FILE_ATTRIBUTES, BitConverter.GetBytes(FILE_ATTRIBUTE_AS3));
            WriteTag(body, TAG_DO_ABC, BitConverter.GetBytes(DO_ABC_LAZY_INITIALIZE).Concat(new byte[] { 0 }).Concat(abc).ToArray());
            WriteTag(body, TAG_SHOW_FRAME, new byte[0]);
            WriteTag(body, TAG_END, new byte[0]);

            var file = new List<byte>(Encoding.ASCII.GetBytes("FWS")) { version };
            file.AddRange(BitConverter.GetBytes(8 + body.Count));
            file.AddRange(body);
            File.WriteAllBytes(path, file.ToArray());
        }

        private static byte[] WriteRect(int xMax, int yMax)
        {
            int bits = Math.Max(Bits(xMax), Bits(yMax));
            var values = new[] { 0, xMax, 0, yMax };
            byte[] result = new byte[(5 + 4 * bits + 7) / 8];
            int at = 0;

            void Put(int value, int count)
            {
                for (int i = count - 1; i >= 0; i--, at++)
                {
                    if (((value >> i) & 1) != 0)
                        result[at / 8] |= (byte)(0x80 >> (at % 8));
                }
            }

            Put(bits, 5);

            foreach (int value in values)
                Put(value, bits);

            return result;
        }

        //Signed bit count for a positive value
        private static int Bits(int value)
        {
            int bits = 1;

            while (value >> (bits - 1) != 0)
                bits++;

            return bits;
        }

        private static void WriteTag(List<byte> output, int code, byte[] data)
        {
            if (data.Length < 0x3F)
            {
                output.AddRange(BitConverter.GetBytes((ushort)(code << 6 | data.Length)));
            }
            else
            {
                output.AddRange(BitConverter.GetBytes((ushort)(code << 6 | 0x3F)));
                output.AddRange(BitConverter.GetBytes(data.Length));
            }

            output.AddRange(data);
        }
        #endregion
    }

    /// <summary>What an instruction operand holds. All of them except U8, S8 and S24 are variable-length u30 in the code.</summary>
    public enum AbcOperand
    {
        U8,
        S8,
        U30,
        Int,
        UInt,
        Double,
        String,
        Namespace,
        Multiname,
        Method,
        Class,
        Exception,
        //Branch offset: stored as Targets, not Operands
        S24
    }

    public class AbcOpcode
    {
        public byte Code;
        public string Name;
        public AbcOperand[] Operands;
        //Operand stack values it pops and pushes. AbcDecompiler.StackEffect adds the ones that its operands give.
        public int Pops;
        public int Pushes;
    }

    /// <summary>
    /// One decoded instruction. Branches and lookupswitch keep their targets as instruction references in Targets
    /// (lookupswitch: default first, then every case). Offset is the byte offset in the code, set by Decode and Encode.
    /// A target is null when the stored offset does not land on an instruction start (the end of the code or the middle
    /// of an instruction). Stock movies have this only in unreachable jumps after a return. Encode then writes BranchOffsets as read.
    /// </summary>
    public class AbcInstruction
    {
        public AbcOpcode Opcode;
        public List<int> Operands = new List<int>();
        public List<AbcInstruction> Targets = new List<AbcInstruction>();
        public List<int> BranchOffsets = new List<int>();
        public int Offset;
    }

    /// <summary>AVM2 instruction set (AVM2 overview, chapter 5, plus the Alchemy memory opcodes).</summary>
    public static class AbcCode
    {
        internal const byte LookupSwitch = 0x1B;

        public static readonly AbcOpcode[] Opcodes = BuildOpcodes();

        private static AbcOpcode[] BuildOpcodes()
        {
            var opcodes = new AbcOpcode[256];

            void Add(byte code, string name, int pops, int pushes, params AbcOperand[] operands)
            {
                opcodes[code] = new AbcOpcode() { Code = code, Name = name, Pops = pops, Pushes = pushes, Operands = operands };
            }

            var mn = AbcOperand.Multiname;
            var u30 = AbcOperand.U30;
            var s24 = AbcOperand.S24;

            Add(0x01, "bkpt", 0, 0);
            Add(0x02, "nop", 0, 0);
            Add(0x03, "throw", 1, 0);
            Add(0x04, "getsuper", 1, 1, mn);
            Add(0x05, "setsuper", 2, 0, mn);
            Add(0x06, "dxns", 0, 0, AbcOperand.String);
            Add(0x07, "dxnslate", 1, 0);
            Add(0x08, "kill", 0, 0, u30);
            Add(0x09, "label", 0, 0);
            Add(0x0C, "ifnlt", 2, 0, s24);
            Add(0x0D, "ifnle", 2, 0, s24);
            Add(0x0E, "ifngt", 2, 0, s24);
            Add(0x0F, "ifnge", 2, 0, s24);
            Add(0x10, "jump", 0, 0, s24);
            Add(0x11, "iftrue", 1, 0, s24);
            Add(0x12, "iffalse", 1, 0, s24);
            Add(0x13, "ifeq", 2, 0, s24);
            Add(0x14, "ifne", 2, 0, s24);
            Add(0x15, "iflt", 2, 0, s24);
            Add(0x16, "ifle", 2, 0, s24);
            Add(0x17, "ifgt", 2, 0, s24);
            Add(0x18, "ifge", 2, 0, s24);
            Add(0x19, "ifstricteq", 2, 0, s24);
            Add(0x1A, "ifstrictne", 2, 0, s24);
            Add(LookupSwitch, "lookupswitch", 1, 0);
            Add(0x1C, "pushwith", 1, 0);
            Add(0x1D, "popscope", 0, 0);
            Add(0x1E, "nextname", 2, 1);
            Add(0x1F, "hasnext", 2, 1);
            Add(0x20, "pushnull", 0, 1);
            Add(0x21, "pushundefined", 0, 1);
            Add(0x23, "nextvalue", 2, 1);
            Add(0x24, "pushbyte", 0, 1, AbcOperand.S8);
            Add(0x25, "pushshort", 0, 1, u30);
            Add(0x26, "pushtrue", 0, 1);
            Add(0x27, "pushfalse", 0, 1);
            Add(0x28, "pushnan", 0, 1);
            Add(0x29, "pop", 1, 0);
            Add(0x2A, "dup", 1, 2);
            Add(0x2B, "swap", 2, 2);
            Add(0x2C, "pushstring", 0, 1, AbcOperand.String);
            Add(0x2D, "pushint", 0, 1, AbcOperand.Int);
            Add(0x2E, "pushuint", 0, 1, AbcOperand.UInt);
            Add(0x2F, "pushdouble", 0, 1, AbcOperand.Double);
            Add(0x30, "pushscope", 1, 0);
            Add(0x31, "pushnamespace", 0, 1, AbcOperand.Namespace);
            Add(0x32, "hasnext2", 0, 1, u30, u30);
            Add(0x35, "li8", 1, 1);
            Add(0x36, "li16", 1, 1);
            Add(0x37, "li32", 1, 1);
            Add(0x38, "lf32", 1, 1);
            Add(0x39, "lf64", 1, 1);
            Add(0x3A, "si8", 2, 0);
            Add(0x3B, "si16", 2, 0);
            Add(0x3C, "si32", 2, 0);
            Add(0x3D, "sf32", 2, 0);
            Add(0x3E, "sf64", 2, 0);
            Add(0x40, "newfunction", 0, 1, AbcOperand.Method);
            Add(0x41, "call", 2, 1, u30);
            Add(0x42, "construct", 1, 1, u30);
            Add(0x43, "callmethod", 1, 1, u30, u30);
            Add(0x44, "callstatic", 1, 1, AbcOperand.Method, u30);
            Add(0x45, "callsuper", 1, 1, mn, u30);
            Add(0x46, "callproperty", 1, 1, mn, u30);
            Add(0x47, "returnvoid", 0, 0);
            Add(0x48, "returnvalue", 1, 0);
            Add(0x49, "constructsuper", 1, 0, u30);
            Add(0x4A, "constructprop", 1, 1, mn, u30);
            Add(0x4C, "callproplex", 1, 1, mn, u30);
            Add(0x4E, "callsupervoid", 1, 0, mn, u30);
            Add(0x4F, "callpropvoid", 1, 0, mn, u30);
            Add(0x50, "sxi1", 1, 1);
            Add(0x51, "sxi8", 1, 1);
            Add(0x52, "sxi16", 1, 1);
            Add(0x53, "applytype", 1, 1, u30);
            Add(0x55, "newobject", 0, 1, u30);
            Add(0x56, "newarray", 0, 1, u30);
            Add(0x57, "newactivation", 0, 1);
            Add(0x58, "newclass", 1, 1, AbcOperand.Class);
            Add(0x59, "getdescendants", 1, 1, mn);
            Add(0x5A, "newcatch", 0, 1, AbcOperand.Exception);
            Add(0x5D, "findpropstrict", 0, 1, mn);
            Add(0x5E, "findproperty", 0, 1, mn);
            Add(0x5F, "finddef", 0, 1, mn);
            Add(0x60, "getlex", 0, 1, mn);
            Add(0x61, "setproperty", 2, 0, mn);
            Add(0x62, "getlocal", 0, 1, u30);
            Add(0x63, "setlocal", 1, 0, u30);
            Add(0x64, "getglobalscope", 0, 1);
            Add(0x65, "getscopeobject", 0, 1, AbcOperand.U8);
            Add(0x66, "getproperty", 1, 1, mn);
            Add(0x67, "getouterscope", 0, 1, u30);
            Add(0x68, "initproperty", 2, 0, mn);
            Add(0x6A, "deleteproperty", 1, 1, mn);
            Add(0x6C, "getslot", 1, 1, u30);
            Add(0x6D, "setslot", 2, 0, u30);
            Add(0x6E, "getglobalslot", 0, 1, u30);
            Add(0x6F, "setglobalslot", 1, 0, u30);
            Add(0x70, "convert_s", 1, 1);
            Add(0x71, "esc_xelem", 1, 1);
            Add(0x72, "esc_xattr", 1, 1);
            Add(0x73, "convert_i", 1, 1);
            Add(0x74, "convert_u", 1, 1);
            Add(0x75, "convert_d", 1, 1);
            Add(0x76, "convert_b", 1, 1);
            Add(0x77, "convert_o", 1, 1);
            Add(0x78, "checkfilter", 1, 1);
            Add(0x80, "coerce", 1, 1, mn);
            Add(0x81, "coerce_b", 1, 1);
            Add(0x82, "coerce_a", 1, 1);
            Add(0x83, "coerce_i", 1, 1);
            Add(0x84, "coerce_d", 1, 1);
            Add(0x85, "coerce_s", 1, 1);
            Add(0x86, "astype", 1, 1, mn);
            Add(0x87, "astypelate", 2, 1);
            Add(0x88, "coerce_u", 1, 1);
            Add(0x89, "coerce_o", 1, 1);
            Add(0x90, "negate", 1, 1);
            Add(0x91, "increment", 1, 1);
            Add(0x92, "inclocal", 0, 0, u30);
            Add(0x93, "decrement", 1, 1);
            Add(0x94, "declocal", 0, 0, u30);
            Add(0x95, "typeof", 1, 1);
            Add(0x96, "not", 1, 1);
            Add(0x97, "bitnot", 1, 1);
            Add(0xA0, "add", 2, 1);
            Add(0xA1, "subtract", 2, 1);
            Add(0xA2, "multiply", 2, 1);
            Add(0xA3, "divide", 2, 1);
            Add(0xA4, "modulo", 2, 1);
            Add(0xA5, "lshift", 2, 1);
            Add(0xA6, "rshift", 2, 1);
            Add(0xA7, "urshift", 2, 1);
            Add(0xA8, "bitand", 2, 1);
            Add(0xA9, "bitor", 2, 1);
            Add(0xAA, "bitxor", 2, 1);
            Add(0xAB, "equals", 2, 1);
            Add(0xAC, "strictequals", 2, 1);
            Add(0xAD, "lessthan", 2, 1);
            Add(0xAE, "lessequals", 2, 1);
            Add(0xAF, "greaterthan", 2, 1);
            Add(0xB0, "greaterequals", 2, 1);
            Add(0xB1, "instanceof", 2, 1);
            Add(0xB2, "istype", 1, 1, mn);
            Add(0xB3, "istypelate", 2, 1);
            Add(0xB4, "in", 2, 1);
            Add(0xC0, "increment_i", 1, 1);
            Add(0xC1, "decrement_i", 1, 1);
            Add(0xC2, "inclocal_i", 0, 0, u30);
            Add(0xC3, "declocal_i", 0, 0, u30);
            Add(0xC4, "negate_i", 1, 1);
            Add(0xC5, "add_i", 2, 1);
            Add(0xC6, "subtract_i", 2, 1);
            Add(0xC7, "multiply_i", 2, 1);
            Add(0xD0, "getlocal0", 0, 1);
            Add(0xD1, "getlocal1", 0, 1);
            Add(0xD2, "getlocal2", 0, 1);
            Add(0xD3, "getlocal3", 0, 1);
            Add(0xD4, "setlocal0", 1, 0);
            Add(0xD5, "setlocal1", 1, 0);
            Add(0xD6, "setlocal2", 1, 0);
            Add(0xD7, "setlocal3", 1, 0);
            Add(0xEF, "debug", 0, 0, AbcOperand.U8, AbcOperand.String, AbcOperand.U8, u30);
            Add(0xF0, "debugline", 0, 0, u30);
            Add(0xF1, "debugfile", 0, 0, AbcOperand.String);
            Add(0xF2, "bkptline", 0, 0, u30);
            Add(0xF3, "timestamp", 0, 0);
            return opcodes;
        }

        public static List<AbcInstruction> Decode(byte[] code)
        {
            var reader = new Parser(code);
            var instructions = new List<AbcInstruction>();
            var byOffset = new AbcInstruction[code.Length];

            while (!reader.AtEnd)
            {
                int offset = reader.Position;
                byte code8 = reader.Byte();
                AbcOpcode opcode = Opcodes[code8] ?? throw new InvalidDataException($"AbcCode.Decode: unknown opcode 0x{code8:X2} at 0x{offset:X}.");
                var instruction = new AbcInstruction() { Opcode = opcode, Offset = offset };

                if (code8 == LookupSwitch)
                {
                    instruction.BranchOffsets.Add(reader.S24());
                    int caseCount = reader.U30() + 1;

                    for (int i = 0; i < caseCount; i++)
                        instruction.BranchOffsets.Add(reader.S24());
                }
                else
                {
                    foreach (AbcOperand operand in opcode.Operands)
                    {
                        switch (operand)
                        {
                            case AbcOperand.S24:
                                instruction.BranchOffsets.Add(reader.S24());
                                break;
                            case AbcOperand.U8:
                                instruction.Operands.Add(reader.Byte());
                                break;
                            case AbcOperand.S8:
                                instruction.Operands.Add((sbyte)reader.Byte());
                                break;
                            default:
                                instruction.Operands.Add((int)reader.U32());
                                break;
                        }
                    }
                }

                instructions.Add(instruction);
                byOffset[offset] = instruction;
            }

            foreach (AbcInstruction instruction in instructions)
            {
                int origin = BranchOrigin(instruction);

                foreach (int relative in instruction.BranchOffsets)
                {
                    int target = origin + relative;
                    instruction.Targets.Add(target >= 0 && target < code.Length ? byOffset[target] : null);
                }
            }

            return instructions;
        }

        /// <summary>Sets every Offset and writes the code. Branch fields are filled in after all offsets are known.</summary>
        public static byte[] Encode(List<AbcInstruction> instructions)
        {
            var writer = new Deserializer();
            var branchFields = new List<(AbcInstruction Instruction, int Index, int Position)>();

            foreach (AbcInstruction instruction in instructions)
            {
                AbcOpcode opcode = instruction.Opcode;
                instruction.Offset = writer.Position;
                writer.Byte(opcode.Code);

                if (opcode.Code == LookupSwitch)
                {
                    if (instruction.Targets.Count < 2)
                        throw new InvalidDataException($"AbcCode.Encode: lookupswitch at 0x{instruction.Offset:X} needs a default and at least one case.");

                    branchFields.Add((instruction, 0, writer.Position));
                    writer.S24(0);
                    writer.U30(instruction.Targets.Count - 2);

                    for (int i = 1; i < instruction.Targets.Count; i++)
                    {
                        branchFields.Add((instruction, i, writer.Position));
                        writer.S24(0);
                    }

                    continue;
                }

                int operandIndex = 0;

                foreach (AbcOperand operand in opcode.Operands)
                {
                    if (operand == AbcOperand.S24)
                    {
                        branchFields.Add((instruction, 0, writer.Position));
                        writer.S24(0);
                        continue;
                    }

                    if (operandIndex >= instruction.Operands.Count)
                        throw new InvalidDataException($"AbcCode.Encode: {opcode.Name} at 0x{instruction.Offset:X} has too few operands.");

                    if (operand == AbcOperand.U8 || operand == AbcOperand.S8)
                        writer.Byte((byte)instruction.Operands[operandIndex++]);
                    else
                        writer.U32((uint)instruction.Operands[operandIndex++]);
                }

                if (operandIndex != instruction.Operands.Count)
                    throw new InvalidDataException($"AbcCode.Encode: {opcode.Name} at 0x{instruction.Offset:X} has too many operands.");
            }

            byte[] code = writer.ToArray();

            foreach (var (instruction, index, position) in branchFields)
                WriteS24(code, position, BranchOffset(instruction, index, BranchOrigin(instruction)));

            return code;
        }

        //lookupswitch offsets count from the instruction start, other branches from the next instruction (all are 4 bytes)
        private static int BranchOrigin(AbcInstruction instruction)
        {
            return instruction.Opcode.Code == LookupSwitch ? instruction.Offset : instruction.Offset + 4;
        }

        /// <summary>Offset from <paramref name="origin"/> to the target, or the stored offset when the target is null.</summary>
        private static int BranchOffset(AbcInstruction instruction, int index, int origin)
        {
            if (instruction.Targets[index] != null)
                return instruction.Targets[index].Offset - origin;

            if (index >= instruction.BranchOffsets.Count)
                throw new InvalidDataException($"AbcCode.Encode: {instruction.Opcode.Name} at 0x{instruction.Offset:X} has no target {index}.");

            return instruction.BranchOffsets[index];
        }

        private static void WriteS24(byte[] code, int position, int value)
        {
            if (value < -0x800000 || value > 0x7FFFFF)
                throw new InvalidDataException($"AbcCode.Encode: branch offset {value} does not fit in 24 bits.");

            code[position] = (byte)value;
            code[position + 1] = (byte)(value >> 8);
            code[position + 2] = (byte)(value >> 16);
        }
    }
}
