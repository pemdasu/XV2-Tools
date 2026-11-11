using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using static Xv2CoreLib.ABC.Abc;
using static Xv2CoreLib.ABC.AbcTextWriter;

namespace Xv2CoreLib.ABC
{
    /// <summary>
    /// ABC to assembler text. <see cref="AbcTextReader"/> reads it back into the same bytes.
    /// The constant pools are listed first, in file order. Everything after them refers to pool entries by value.
    /// "@n" follows a value when a lookup by value does not give entry n (a duplicate entry, or a later entry while the pools are read).
    /// Methods, classes, scripts, metadata and exceptions keep their index.
    /// </summary>
    public class AbcTextWriter
    {
        internal static readonly Dictionary<AbcNamespaceKind, string> NamespaceKinds = Names<AbcNamespaceKind>();

        internal static readonly Dictionary<AbcConstantKind, string> ConstantKinds = Names<AbcConstantKind>()
            .Concat(NamespaceKinds.Select(pair => new KeyValuePair<AbcConstantKind, string>((AbcConstantKind)pair.Key, pair.Value)))
            .ToDictionary(pair => pair.Key, pair => pair.Value);

        private readonly Abc abc;
        private readonly StringBuilder text = new StringBuilder();
        private readonly Dictionary<string, int>[] firstIndex;
        //While multiname line n is written, the reader does not know multinames n and later yet
        private int multinameLine = int.MaxValue;

        private AbcTextWriter(Abc abc)
        {
            this.abc = abc;
            firstIndex = BuildFirstIndex(abc);
        }

        private static Dictionary<TKind, string> Names<TKind>() where TKind : Enum
        {
            return Enum.GetValues(typeof(TKind)).Cast<TKind>().ToDictionary(kind => kind, kind => kind.ToString());
        }

        public static string Write(Abc abc)
        {
            var writer = new AbcTextWriter(abc);
            writer.WriteAll();
            return writer.text.ToString();
        }

        private void WriteAll()
        {
            text.AppendLine("// AVM2 ABC assembler text (Xv2CoreLib AbcTextWriter). Pool entries are listed in file order.");
            text.AppendLine($"abc {abc.MinorVersion} {abc.MajorVersion}");

            var zeroCountPools = Enumerable.Range(0, POOL_COUNT).Where(pool => PoolCount(abc, pool) == 1 && abc.EmptyPoolCountIsZero[pool]).ToList();

            if (zeroCountPools.Count > 0)
                text.AppendLine("emptypool " + string.Join(" ", zeroCountPools));

            WritePools();
            Dictionary<int, string> owners = GetMethodOwners();
            var bodies = new Dictionary<int, AbcMethodBody>();

            foreach (AbcMethodBody body in abc.MethodBodies)
            {
                if (bodies.ContainsKey(body.Method))
                    throw new InvalidDataException($"AbcTextWriter: method {body.Method} has two bodies.");

                bodies[body.Method] = body;
            }

            for (int i = 0; i < abc.Methods.Count; i++)
                WriteMethod(i, owners, bodies);

            var bodyOrder = abc.MethodBodies.Select(body => body.Method).ToList();

            if (!bodyOrder.SequenceEqual(bodyOrder.OrderBy(method => method)))
                text.AppendLine("bodyorder " + string.Join(" ", bodyOrder));

            for (int i = 0; i < abc.Metadata.Count; i++)
            {
                AbcMetadata metadata = abc.Metadata[i];
                text.AppendLine($"metadata {i} {Str(metadata.Name)}");

                for (int item = 0; item < metadata.Keys.Count; item++)
                    text.AppendLine($"  item {Str(metadata.Keys[item])} {Str(metadata.Values[item])}");

                text.AppendLine("end");
            }

            for (int i = 0; i < abc.Instances.Count; i++)
                WriteClass(i);

            for (int i = 0; i < abc.Scripts.Count; i++)
            {
                text.AppendLine();
                text.AppendLine($"script {i} init {abc.Scripts[i].Init}");
                WriteTraits(abc.Scripts[i].Traits, "  trait ");
                text.AppendLine("end");
            }
        }

        private void WritePools()
        {
            for (int i = 1; i < abc.Ints.Count; i++)
                text.AppendLine("int " + abc.Ints[i].ToString(CultureInfo.InvariantCulture));

            for (int i = 1; i < abc.UInts.Count; i++)
                text.AppendLine("uint " + abc.UInts[i].ToString(CultureInfo.InvariantCulture));

            for (int i = 1; i < abc.Doubles.Count; i++)
                text.AppendLine("double " + DoubleText(abc.Doubles[i]));

            for (int i = 1; i < abc.Strings.Count; i++)
                text.AppendLine("string " + Quote(abc.Strings[i]));

            for (int i = 1; i < abc.Namespaces.Count; i++)
                text.AppendLine("namespace " + NamespaceValue(i));

            for (int i = 1; i < abc.NamespaceSets.Count; i++)
                text.AppendLine("nsset " + NamespaceSetValue(i));

            for (multinameLine = 1; multinameLine < abc.Multinames.Count; multinameLine++)
                text.AppendLine("multiname " + MultinameValue(multinameLine));

            multinameLine = int.MaxValue;
        }

        private void WriteMethod(int index, Dictionary<int, string> owners, Dictionary<int, AbcMethodBody> bodies)
        {
            AbcMethod method = abc.Methods[index];
            text.AppendLine();
            text.AppendLine($"method {index} {Str(method.Name)}" + (owners.TryGetValue(index, out string owner) ? " // " + owner : ""));

            bool hasName = method.Flags.HasFlag(AbcMethodFlags.HasParamNames);

            for (int i = 0; i < method.ParamTypes.Count; i++)
            {
                text.AppendLine($"  param {Mn(method.ParamTypes[i])}" + (hasName ? " name " + Str(method.ParamNames[i]) : ""));
            }

            text.AppendLine($"  return {Mn(method.ReturnType)}");

            if (method.Flags != 0)
                text.AppendLine($"  flags({method.Flags})");

            foreach (AbcOption option in method.Options)
                text.AppendLine("  optional " + Constant(option.Value, option.Kind));

            if (bodies.TryGetValue(index, out AbcMethodBody body))
                WriteBody(body);

            text.AppendLine("end");
        }

        private void WriteBody(AbcMethodBody body)
        {
            List<AbcInstruction> code = AbcCode.Decode(body.Code);
            var labelOffsets = new SortedSet<int>(code.SelectMany(instruction => instruction.Targets).Where(target => target != null).Select(target => target.Offset));
            var starts = new HashSet<int>(code.Select(instruction => instruction.Offset)) { body.Code.Length };

            foreach (AbcException exception in body.Exceptions)
                labelOffsets.UnionWith(new[] { exception.From, exception.To, exception.Target }.Where(starts.Contains));

            var labels = new Dictionary<int, string>();

            foreach (int offset in labelOffsets)
                labels[offset] = "L" + labels.Count;

            string Position(int offset) => labels.TryGetValue(offset, out string label) ? label : offset.ToString(CultureInfo.InvariantCulture);

            text.AppendLine($"  body maxstack {body.MaxStack} locals {body.LocalCount} scope {body.InitScopeDepth} {body.MaxScopeDepth}");

            foreach (AbcException exception in body.Exceptions)
            {
                text.AppendLine($"  try from {Position(exception.From)} to {Position(exception.To)} target {Position(exception.Target)} " +
                                $"type {Mn(exception.Type)} name {Mn(exception.VarName)}");
            }

            WriteTraits(body.Traits, "  trait ");
            text.AppendLine("  code");

            foreach (AbcInstruction instruction in code)
            {
                if (labels.TryGetValue(instruction.Offset, out string label))
                    text.AppendLine($"  {label}:");

                text.AppendLine("    " + InstructionText(instruction, labels));
            }

            if (labels.TryGetValue(body.Code.Length, out string endLabel))
                text.AppendLine($"  {endLabel}:");
        }

        private string InstructionText(AbcInstruction instruction, Dictionary<int, string> labels)
        {
            string Target(int index)
            {
                AbcInstruction target = instruction.Targets[index];
                return target != null ? labels[target.Offset] : $"offset({instruction.BranchOffsets[index]})";
            }

            AbcOpcode opcode = instruction.Opcode;

            if (opcode.Code == AbcCode.LookupSwitch)
            {
                var cases = Enumerable.Range(1, instruction.Targets.Count - 1).Select(Target);
                return $"lookupswitch {Target(0)}, [{string.Join(", ", cases)}]";
            }

            var parts = new List<string>();
            int operandIndex = 0;

            foreach (AbcOperand operand in opcode.Operands)
            {
                if (operand == AbcOperand.S24)
                {
                    parts.Add(Target(0));
                    continue;
                }

                int value = instruction.Operands[operandIndex++];

                switch (operand)
                {
                    case AbcOperand.Int:
                        parts.Add(IntRef(value));
                        break;
                    case AbcOperand.UInt:
                        parts.Add(UIntRef(value));
                        break;
                    case AbcOperand.Double:
                        parts.Add(DoubleRef(value));
                        break;
                    case AbcOperand.String:
                        parts.Add(Str(value));
                        break;
                    case AbcOperand.Namespace:
                        parts.Add(Ns(value));
                        break;
                    case AbcOperand.Multiname:
                        parts.Add(Mn(value));
                        break;
                    default:
                        parts.Add(value.ToString(CultureInfo.InvariantCulture));
                        break;
                }
            }

            return parts.Count == 0 ? opcode.Name : opcode.Name + " " + string.Join(", ", parts);
        }

        private void WriteClass(int index)
        {
            AbcInstance instance = abc.Instances[index];
            text.AppendLine();
            text.AppendLine($"class {index} {Mn(instance.Name)}");
            text.AppendLine($"  extends {Mn(instance.SuperName)}");

            if (instance.Flags != 0)
                text.AppendLine($"  flags({instance.Flags})");

            if (instance.Flags.HasFlag(AbcInstanceFlags.ProtectedNs))
                text.AppendLine($"  protectedns {Ns(instance.ProtectedNs)}");

            foreach (int interfaceName in instance.Interfaces)
                text.AppendLine($"  implements {Mn(interfaceName)}");

            text.AppendLine($"  iinit {instance.Init}");
            text.AppendLine($"  cinit {abc.Classes[index].Init}");
            WriteTraits(instance.Traits, "  trait ");
            WriteTraits(abc.Classes[index].Traits, "  static trait ");
            text.AppendLine("end");
        }

        private void WriteTraits(List<AbcTrait> traits, string prefix)
        {
            foreach (AbcTrait trait in traits)
            {
                var line = new StringBuilder(prefix);
                line.Append($"{trait.Kind.ToString().ToLowerInvariant()} {Mn(trait.Name)}");

                switch (trait.Kind)
                {
                    case AbcTraitKind.Slot:
                    case AbcTraitKind.Const:
                        line.Append($" slotid {trait.SlotId} type {Mn(trait.TypeName)}");

                        if (trait.ValueIndex != 0)
                            line.Append(" value " + Constant(trait.ValueIndex, trait.ValueKind));
                        break;
                    case AbcTraitKind.Method:
                    case AbcTraitKind.Getter:
                    case AbcTraitKind.Setter:
                        line.Append($" dispid {trait.DispId} method {trait.Method}");
                        break;
                    case AbcTraitKind.Class:
                        line.Append($" slotid {trait.SlotId} class {trait.Class}");
                        break;
                    case AbcTraitKind.Function:
                        line.Append($" slotid {trait.SlotId} method {trait.Method}");
                        break;
                }

                if ((trait.Attributes & ~(AbcTraitAttributes.Final | AbcTraitAttributes.Override | AbcTraitAttributes.Metadata)) != 0)
                    throw new InvalidDataException($"AbcTextWriter: trait {abc.GetMultinameText(trait.Name)} has unknown attributes 0x{(byte)trait.Attributes:X2}.");

                if (trait.Attributes.HasFlag(AbcTraitAttributes.Final))
                    line.Append(" final");

                if (trait.Attributes.HasFlag(AbcTraitAttributes.Override))
                    line.Append(" override");

                if (trait.Attributes.HasFlag(AbcTraitAttributes.Metadata))
                    line.Append($" metadata [{string.Join(", ", trait.Metadata)}]");

                text.AppendLine(line.ToString());
            }
        }

        private Dictionary<int, string> GetMethodOwners()
        {
            var owners = new Dictionary<int, string>();

            void AddTraits(List<AbcTrait> traits, string owner)
            {
                foreach (AbcTrait trait in traits)
                {
                    if (trait.Kind != AbcTraitKind.Slot && trait.Kind != AbcTraitKind.Const && trait.Kind != AbcTraitKind.Class && !owners.ContainsKey(trait.Method))
                        owners[trait.Method] = $"{owner}{abc.GetMultinameText(trait.Name)} ({trait.Kind.ToString().ToLowerInvariant()})";
                }
            }

            for (int i = 0; i < abc.Instances.Count; i++)
            {
                string className = abc.GetMultinameText(abc.Instances[i].Name);
                owners[abc.Instances[i].Init] = className + " constructor";
                owners[abc.Classes[i].Init] = className + " static init";
                AddTraits(abc.Instances[i].Traits, className + ".");
                AddTraits(abc.Classes[i].Traits, className + ".");
            }

            for (int i = 0; i < abc.Scripts.Count; i++)
            {
                owners[abc.Scripts[i].Init] = $"script {i} init";
                AddTraits(abc.Scripts[i].Traits, "");
            }

            return owners;
        }

        #region Values
        private string Constant(int index, AbcConstantKind kind)
        {
            if (!ConstantKinds.TryGetValue(kind, out string name))
                throw new InvalidDataException($"AbcTextWriter: unknown constant kind 0x{(byte)kind:X2}.");

            switch (kind)
            {
                case AbcConstantKind.Int:
                    return $"{name}({IntRef(index)})";
                case AbcConstantKind.UInt:
                    return $"{name}({UIntRef(index)})";
                case AbcConstantKind.Double:
                    return $"{name}({DoubleRef(index)})";
                case AbcConstantKind.Utf8:
                    return $"{name}({Str(index)})";
                case AbcConstantKind.True:
                case AbcConstantKind.False:
                case AbcConstantKind.Null:
                case AbcConstantKind.Undefined:
                    //mxmlc writes the kind as the index. Show the index only when it is something else.
                    return index == (int)kind ? name : $"{name}({index})";
                default:
                    return $"{name}({Ns(index)})";
            }
        }

        private string IntRef(int index) => Ref(IntPool, index, abc.Ints[index].ToString(CultureInfo.InvariantCulture));

        private string UIntRef(int index) => Ref(UIntPool, index, abc.UInts[index].ToString(CultureInfo.InvariantCulture));

        private string DoubleRef(int index) => Ref(DoublePool, index, DoubleText(abc.Doubles[index]));

        private string Str(int index) => index == 0 ? "null" : Ref(StringPool, index, Quote(abc.Strings[index]));

        private string Ns(int index) => index == 0 ? "null" : Ref(NamespacePool, index, NamespaceValue(index));

        private string NamespaceValue(int index)
        {
            AbcNamespace ns = abc.Namespaces[index];

            if (!NamespaceKinds.TryGetValue(ns.Kind, out string kind))
                throw new InvalidDataException($"AbcTextWriter: namespace {index} has unknown kind 0x{(byte)ns.Kind:X2}.");

            return $"{kind}({Str(ns.Name)})";
        }

        private string NamespaceSetValue(int index) => "[" + string.Join(", ", abc.NamespaceSets[index].Select(Ns)) + "]";

        private string Mn(int index) => index == 0 ? "*" : Ref(MultinamePool, index, MultinameValue(index));

        private string MultinameValue(int index)
        {
            AbcMultiname multiname = abc.Multinames[index];
            string NsSet() => multiname.NamespaceSet == 0 ? "null" : Ref(NamespaceSetPool, multiname.NamespaceSet, NamespaceSetValue(multiname.NamespaceSet));

            switch (multiname.Kind)
            {
                case AbcMultinameKind.QName:
                case AbcMultinameKind.QNameA:
                    return $"{multiname.Kind}({Ns(multiname.Namespace)}, {Str(multiname.Name)})";
                case AbcMultinameKind.RTQName:
                case AbcMultinameKind.RTQNameA:
                    return $"{multiname.Kind}({Str(multiname.Name)})";
                case AbcMultinameKind.RTQNameL:
                case AbcMultinameKind.RTQNameLA:
                    return $"{multiname.Kind}()";
                case AbcMultinameKind.Multiname:
                case AbcMultinameKind.MultinameA:
                    return $"{multiname.Kind}({Str(multiname.Name)}, {NsSet()})";
                case AbcMultinameKind.MultinameL:
                case AbcMultinameKind.MultinameLA:
                    return $"{multiname.Kind}({NsSet()})";
                default:
                    return $"TypeName({Mn(multiname.Type)}, [{string.Join(", ", multiname.TypeParameters.Select(Mn))}])";
            }
        }

        private string Ref(int pool, int index, string value)
        {
            bool laterEntry = pool == MultinamePool && index >= multinameLine;
            return !laterEntry && firstIndex[pool][PoolKey(abc, pool, index)] == index ? value : $"{value}@{index}";
        }

        /// <summary>Shortest text that reads back to the same bits. Falls back to the raw bits (for example -0 on .NET Framework, NaN payloads).</summary>
        internal static string DoubleText(double value)
        {
            long bits = BitConverter.DoubleToInt64Bits(value);

            foreach (string format in new[] { "R", "G17" })
            {
                string text = value.ToString(format, CultureInfo.InvariantCulture);

                if (BitConverter.DoubleToInt64Bits(double.Parse(text, CultureInfo.InvariantCulture)) == bits)
                    return text;
            }

            return "0x" + bits.ToString("X16");
        }

        internal static string Quote(string value)
        {
            var quoted = new StringBuilder("\"");

            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': quoted.Append("\\\""); break;
                    case '\\': quoted.Append("\\\\"); break;
                    case '\n': quoted.Append("\\n"); break;
                    case '\r': quoted.Append("\\r"); break;
                    case '\t': quoted.Append("\\t"); break;
                    default:
                        if (c < 0x20 || c == 0x7F)
                            quoted.Append($"\\u{(int)c:X4}");
                        else
                            quoted.Append(c);
                        break;
                }
            }

            return quoted.Append('"').ToString();
        }
        #endregion
    }

    /// <summary>
    /// Assembler text (see <see cref="AbcTextWriter"/>) to ABC. A pool value that is not in the pool yet is added at the end,
    /// so the pool lines can be left out of hand-written text. Labels on their own line ("L3:") mark branch and exception targets.
    /// </summary>
    public class AbcTextReader
    {
        private static readonly Dictionary<string, AbcOpcode> OpcodesByName = AbcCode.Opcodes.Where(opcode => opcode != null).ToDictionary(opcode => opcode.Name);
        private static readonly Dictionary<string, AbcConstantKind> ConstantKindsByName = ConstantKinds.ToDictionary(pair => pair.Value, pair => pair.Key);
        private static readonly Dictionary<string, AbcNamespaceKind> NamespaceKindsByName = NamespaceKinds.ToDictionary(pair => pair.Value, pair => pair.Key);

        private readonly Abc abc = new Abc();
        private readonly Dictionary<string, int>[] firstIndex = Enumerable.Range(0, POOL_COUNT).Select(pool => new Dictionary<string, int>()).ToArray();
        //"@n" references to entries that may only be added later: checked at the end
        private readonly List<(int Pool, int Index, string Key, int Line)> laterChecks = new List<(int, int, string, int)>();
        private readonly string[] lines;
        private int lineNumber;
        private List<string> tokens;
        private int position;

        private AbcTextReader(string text)
        {
            lines = text.Split('\n');
        }

        public static Abc Read(string text)
        {
            var reader = new AbcTextReader(text);
            reader.ReadAll();
            return reader.abc;
        }

        private void ReadAll()
        {
            var bodies = new Dictionary<int, AbcMethodBody>();
            List<int> bodyOrder = null;

            while (NextLine())
            {
                string keyword = Next();

                switch (keyword)
                {
                    case "abc":
                        abc.MinorVersion = (ushort)Int();
                        abc.MajorVersion = (ushort)Int();
                        break;
                    case "emptypool":
                        while (!AtEnd())
                            abc.EmptyPoolCountIsZero[Int()] = true;
                        break;
                    case "int":
                        int intValue = int.Parse(Next(), CultureInfo.InvariantCulture);
                        abc.Ints.Add(intValue);
                        AddEntry(IntPool, IntKey(intValue));
                        break;
                    case "uint":
                        uint uintValue = uint.Parse(Next(), CultureInfo.InvariantCulture);
                        abc.UInts.Add(uintValue);
                        AddEntry(UIntPool, UIntKey(uintValue));
                        break;
                    case "double":
                        double doubleValue = ParseDouble(Next());
                        abc.Doubles.Add(doubleValue);
                        AddEntry(DoublePool, DoubleKey(doubleValue));
                        break;
                    case "string":
                        string stringValue = StringLiteral();
                        abc.Strings.Add(stringValue);
                        AddEntry(StringPool, stringValue);
                        break;
                    case "namespace":
                        AbcNamespace ns = NamespaceValue();
                        abc.Namespaces.Add(ns);
                        AddEntry(NamespacePool, NamespaceKey(ns));
                        break;
                    case "nsset":
                        List<int> set = NamespaceSetValue();
                        abc.NamespaceSets.Add(set);
                        AddEntry(NamespaceSetPool, NamespaceSetKey(set));
                        break;
                    case "multiname":
                        AbcMultiname multiname = MultinameValue();
                        abc.Multinames.Add(multiname);
                        AddEntry(MultinamePool, MultinameKey(multiname));
                        break;
                    case "method":
                        CheckIndex(abc.Methods.Count, "method");
                        ReadMethod(bodies);
                        continue;
                    case "bodyorder":
                        bodyOrder = new List<int>();
                        while (!AtEnd())
                            bodyOrder.Add(Int());
                        break;
                    case "metadata":
                        CheckIndex(abc.Metadata.Count, "metadata");
                        ReadMetadata();
                        continue;
                    case "class":
                        CheckIndex(abc.Instances.Count, "class");
                        ReadClass();
                        continue;
                    case "script":
                        CheckIndex(abc.Scripts.Count, "script");
                        ReadScript();
                        continue;
                    default:
                        throw Error($"unknown statement \"{keyword}\".");
                }

                ExpectLineEnd();
            }

            foreach (var (pool, index, key, line) in laterChecks)
            {
                if (index >= PoolCount(abc, pool) || PoolKey(abc, pool, index) != key)
                    throw new InvalidDataException($"AbcTextReader line {line}: @{index} does not hold the value written before it.");
            }

            foreach (int method in bodyOrder ?? bodies.Keys.OrderBy(method => method).ToList())
            {
                if (!bodies.TryGetValue(method, out AbcMethodBody body))
                    throw new InvalidDataException($"AbcTextReader: bodyorder names method {method}, which has no body (or is named twice).");

                abc.MethodBodies.Add(body);
                bodies.Remove(method);
            }

            if (bodies.Count != 0)
                throw new InvalidDataException($"AbcTextReader: bodyorder leaves out the body of method {bodies.Keys.First()}.");
        }

        private void AddEntry(int pool, string key)
        {
            if (!firstIndex[pool].ContainsKey(key))
                firstIndex[pool][key] = PoolCount(abc, pool) - 1;
        }

        #region Blocks
        private void ReadMethod(Dictionary<int, AbcMethodBody> bodies)
        {
            var method = new AbcMethod() { Name = StrRef() };
            int index = abc.Methods.Count;
            abc.Methods.Add(method);
            ExpectLineEnd();
            var paramNames = new List<int>();

            while (NextLine())
            {
                string keyword = Next();

                switch (keyword)
                {
                    case "param":
                        method.ParamTypes.Add(MnRef());

                        if (!AtEnd())
                        {
                            Expect("name");
                            paramNames.Add(StrRef());
                        }
                        break;
                    case "return":
                        method.ReturnType = MnRef();
                        break;
                    case "flags":
                        method.Flags = Flags<AbcMethodFlags>();
                        break;
                    case "optional":
                        var (value, kind) = Constant();
                        method.Options.Add(new AbcOption() { Value = value, Kind = kind });
                        break;
                    case "body":
                        bodies[index] = ReadBody(index);
                        FinishParams(method, paramNames);
                        return;
                    case "end":
                        ExpectLineEnd();
                        FinishParams(method, paramNames);
                        return;
                    default:
                        throw Error($"unknown method statement \"{keyword}\".");
                }

                ExpectLineEnd();
            }

            throw Error("method has no \"end\".");
        }

        private void FinishParams(AbcMethod method, List<int> paramNames)
        {
            bool hasNames = method.Flags.HasFlag(AbcMethodFlags.HasParamNames);

            if (hasNames ? paramNames.Count != method.ParamTypes.Count : paramNames.Count != 0)
                throw Error(hasNames ? "flags has HasParamNames, so every param needs a name." : "param names need HasParamNames in flags.");

            method.ParamNames = paramNames;
        }

        /// <summary>Reads from the "body" line to the "end" after the code.</summary>
        private AbcMethodBody ReadBody(int method)
        {
            var body = new AbcMethodBody() { Method = method };
            Expect("maxstack");
            body.MaxStack = Int();
            Expect("locals");
            body.LocalCount = Int();
            Expect("scope");
            body.InitScopeDepth = Int();
            body.MaxScopeDepth = Int();
            ExpectLineEnd();
            var tryPositions = new List<string[]>();

            while (NextLine())
            {
                string keyword = Next();

                switch (keyword)
                {
                    case "try":
                        var exception = new AbcException();
                        Expect("from");
                        string from = Next();
                        Expect("to");
                        string to = Next();
                        Expect("target");
                        string target = Next();
                        Expect("type");
                        exception.Type = MnRef();
                        Expect("name");
                        exception.VarName = MnRef();
                        body.Exceptions.Add(exception);
                        tryPositions.Add(new[] { from, to, target });
                        break;
                    case "trait":
                        body.Traits.Add(Trait());
                        break;
                    case "code":
                        ExpectLineEnd();
                        ReadCode(body, tryPositions);
                        return body;
                    default:
                        throw Error($"unknown body statement \"{keyword}\".");
                }

                ExpectLineEnd();
            }

            throw Error("body has no \"code\".");
        }

        private void ReadCode(AbcMethodBody body, List<string[]> tryPositions)
        {
            var code = new List<AbcInstruction>();
            var labels = new Dictionary<string, int>();
            var branches = new List<(AbcInstruction Instruction, int Index, string Label, int Line)>();

            while (NextLine())
            {
                string first = Next();

                if (first == "end")
                {
                    ExpectLineEnd();
                    break;
                }

                if (Accept(":"))
                {
                    if (labels.ContainsKey(first))
                        throw Error($"label {first} is defined twice.");

                    labels[first] = code.Count;
                    ExpectLineEnd();
                    continue;
                }

                if (!OpcodesByName.TryGetValue(first, out AbcOpcode opcode))
                    throw Error($"unknown instruction \"{first}\".");

                var instruction = new AbcInstruction() { Opcode = opcode };
                code.Add(instruction);

                void Branch()
                {
                    int offset = 0;

                    if (Accept("offset"))
                    {
                        Expect("(");
                        offset = Int();
                        Expect(")");
                    }
                    else
                    {
                        branches.Add((instruction, instruction.Targets.Count, Next(), lineNumber));
                    }

                    instruction.BranchOffsets.Add(offset);
                    instruction.Targets.Add(null);
                }

                if (opcode.Code == AbcCode.LookupSwitch)
                {
                    Branch();
                    Expect(",");
                    Expect("[");

                    do
                        Branch();
                    while (Accept(","));

                    Expect("]");
                }
                else
                {
                    for (int i = 0; i < opcode.Operands.Length; i++)
                    {
                        if (i > 0)
                            Expect(",");

                        if (opcode.Operands[i] == AbcOperand.S24)
                            Branch();
                        else
                            instruction.Operands.Add(Operand(opcode.Operands[i]));
                    }
                }

                ExpectLineEnd();
            }

            foreach (var (instruction, index, label, line) in branches)
            {
                if (!labels.TryGetValue(label, out int target) || target >= code.Count)
                    throw new InvalidDataException($"AbcTextReader line {line}: branch target {label} is not a label on an instruction.");

                instruction.Targets[index] = code[target];
            }

            body.Code = AbcCode.Encode(code);

            int Position(string token)
            {
                if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int offset))
                    return offset;

                if (!labels.TryGetValue(token, out int index))
                    throw Error($"try names unknown label {token}.");

                return index < code.Count ? code[index].Offset : body.Code.Length;
            }

            for (int i = 0; i < body.Exceptions.Count; i++)
            {
                body.Exceptions[i].From = Position(tryPositions[i][0]);
                body.Exceptions[i].To = Position(tryPositions[i][1]);
                body.Exceptions[i].Target = Position(tryPositions[i][2]);
            }
        }

        private int Operand(AbcOperand operand)
        {
            switch (operand)
            {
                case AbcOperand.Int: return IntRef();
                case AbcOperand.UInt: return UIntRef();
                case AbcOperand.Double: return DoubleRef();
                case AbcOperand.String: return StrRef();
                case AbcOperand.Namespace: return NsRef();
                case AbcOperand.Multiname: return MnRef();
                default: return Int();
            }
        }

        private void ReadMetadata()
        {
            var metadata = new AbcMetadata() { Name = StrRef() };
            abc.Metadata.Add(metadata);
            ExpectLineEnd();

            while (NextLine())
            {
                string keyword = Next();

                if (keyword == "end")
                {
                    ExpectLineEnd();
                    return;
                }

                if (keyword != "item")
                    throw Error($"unknown metadata statement \"{keyword}\".");

                metadata.Keys.Add(StrRef());
                metadata.Values.Add(StrRef());
                ExpectLineEnd();
            }

            throw Error("metadata has no \"end\".");
        }

        private void ReadClass()
        {
            var instance = new AbcInstance() { Name = MnRef() };
            var abcClass = new AbcClass();
            abc.Instances.Add(instance);
            abc.Classes.Add(abcClass);
            ExpectLineEnd();

            while (NextLine())
            {
                string keyword = Next();

                switch (keyword)
                {
                    case "extends":
                        instance.SuperName = MnRef();
                        break;
                    case "flags":
                        instance.Flags = Flags<AbcInstanceFlags>();
                        break;
                    case "protectedns":
                        instance.ProtectedNs = NsRef();
                        break;
                    case "implements":
                        instance.Interfaces.Add(MnRef());
                        break;
                    case "iinit":
                        instance.Init = Int();
                        break;
                    case "cinit":
                        abcClass.Init = Int();
                        break;
                    case "trait":
                        instance.Traits.Add(Trait());
                        break;
                    case "static":
                        Expect("trait");
                        abcClass.Traits.Add(Trait());
                        break;
                    case "end":
                        ExpectLineEnd();
                        return;
                    default:
                        throw Error($"unknown class statement \"{keyword}\".");
                }

                ExpectLineEnd();
            }

            throw Error("class has no \"end\".");
        }

        private void ReadScript()
        {
            Expect("init");
            var script = new AbcScript() { Init = Int() };
            abc.Scripts.Add(script);
            ExpectLineEnd();

            while (NextLine())
            {
                string keyword = Next();

                if (keyword == "end")
                {
                    ExpectLineEnd();
                    return;
                }

                if (keyword != "trait")
                    throw Error($"unknown script statement \"{keyword}\".");

                script.Traits.Add(Trait());
                ExpectLineEnd();
            }

            throw Error("script has no \"end\".");
        }

        private AbcTrait Trait()
        {
            string kind = Next();

            if (!Enum.TryParse(kind, true, out AbcTraitKind traitKind) || int.TryParse(kind, out _))
                throw Error($"unknown trait kind \"{kind}\".");

            var trait = new AbcTrait() { Kind = traitKind, Name = MnRef() };

            while (!AtEnd())
            {
                string field = Next();

                switch (field)
                {
                    case "slotid": trait.SlotId = Int(); break;
                    case "type": trait.TypeName = MnRef(); break;
                    case "value": (trait.ValueIndex, trait.ValueKind) = Constant(); break;
                    case "dispid": trait.DispId = Int(); break;
                    case "method": trait.Method = Int(); break;
                    case "class": trait.Class = Int(); break;
                    case "final": trait.Attributes |= AbcTraitAttributes.Final; break;
                    case "override": trait.Attributes |= AbcTraitAttributes.Override; break;
                    case "metadata":
                        trait.Attributes |= AbcTraitAttributes.Metadata;
                        Expect("[");
                        ReadList("]", () => trait.Metadata.Add(Int()));
                        break;
                    default:
                        throw Error($"unknown trait field \"{field}\".");
                }
            }

            return trait;
        }

        private T Flags<T>() where T : struct
        {
            Expect("(");
            var names = new List<string>();
            ReadList(")", () => names.Add(Next()));

            if (!Enum.TryParse(string.Join(", ", names), out T flags))
                throw Error($"unknown {typeof(T).Name} \"{string.Join(", ", names)}\".");

            return flags;
        }
        #endregion

        #region Values
        private (int Index, AbcConstantKind Kind) Constant()
        {
            string name = Next();

            if (!ConstantKindsByName.TryGetValue(name, out AbcConstantKind kind))
                throw Error($"unknown constant kind \"{name}\".");

            int index;

            switch (kind)
            {
                case AbcConstantKind.True:
                case AbcConstantKind.False:
                case AbcConstantKind.Null:
                case AbcConstantKind.Undefined:
                    if (!Accept("("))
                        return ((int)kind, kind);

                    index = Int();
                    break;
                default:
                    Expect("(");

                    switch (kind)
                    {
                        case AbcConstantKind.Int: index = IntRef(); break;
                        case AbcConstantKind.UInt: index = UIntRef(); break;
                        case AbcConstantKind.Double: index = DoubleRef(); break;
                        case AbcConstantKind.Utf8: index = StrRef(); break;
                        default: index = NsRef(); break;
                    }
                    break;
            }

            Expect(")");
            return (index, kind);
        }

        private int IntRef()
        {
            int value = int.Parse(Next(), CultureInfo.InvariantCulture);
            return Ref(IntPool, IntKey(value), () => abc.Ints.Add(value));
        }

        private int UIntRef()
        {
            uint value = uint.Parse(Next(), CultureInfo.InvariantCulture);
            return Ref(UIntPool, UIntKey(value), () => abc.UInts.Add(value));
        }

        private int DoubleRef()
        {
            double value = ParseDouble(Next());
            return Ref(DoublePool, DoubleKey(value), () => abc.Doubles.Add(value));
        }

        private int StrRef()
        {
            if (Accept("null"))
                return 0;

            string value = StringLiteral();
            return Ref(StringPool, value, () => abc.Strings.Add(value));
        }

        private int NsRef()
        {
            if (Accept("null"))
                return 0;

            AbcNamespace value = NamespaceValue();
            return Ref(NamespacePool, NamespaceKey(value), () => abc.Namespaces.Add(value));
        }

        private int MnRef()
        {
            if (Accept("*"))
                return 0;

            AbcMultiname value = MultinameValue();
            return Ref(MultinamePool, MultinameKey(value), () => abc.Multinames.Add(value));
        }

        private int NsSetRef()
        {
            if (Accept("null"))
                return 0;

            List<int> value = NamespaceSetValue();
            return Ref(NamespaceSetPool, NamespaceSetKey(value), () => abc.NamespaceSets.Add(value));
        }

        /// <summary>The entry after "@n", or else the first entry with this value. A value that is not in the pool is added.</summary>
        private int Ref(int pool, string key, Action add)
        {
            if (Accept("@"))
            {
                int index = Int();

                if (index >= PoolCount(abc, pool))
                    laterChecks.Add((pool, index, key, lineNumber));
                else if (PoolKey(abc, pool, index) != key)
                    throw Error($"@{index} does not hold the value written before it. Remove \"@{index}\" to use the value.");

                return index;
            }

            if (firstIndex[pool].TryGetValue(key, out int found))
                return found;

            add();
            int added = PoolCount(abc, pool) - 1;
            firstIndex[pool][key] = added;
            return added;
        }

        private AbcNamespace NamespaceValue()
        {
            string name = Next();

            if (!NamespaceKindsByName.TryGetValue(name, out AbcNamespaceKind kind))
                throw Error($"unknown namespace kind \"{name}\".");

            Expect("(");
            var value = new AbcNamespace() { Kind = kind, Name = StrRef() };
            Expect(")");
            return value;
        }

        private List<int> NamespaceSetValue()
        {
            Expect("[");
            var set = new List<int>();
            ReadList("]", () => set.Add(NsRef()));
            return set;
        }

        private AbcMultiname MultinameValue()
        {
            string name = Next();

            if (!Enum.TryParse(name, out AbcMultinameKind kind) || int.TryParse(name, out _))
                throw Error($"unknown multiname kind \"{name}\".");

            var multiname = new AbcMultiname() { Kind = kind };
            Expect("(");

            switch (kind)
            {
                case AbcMultinameKind.QName:
                case AbcMultinameKind.QNameA:
                    multiname.Namespace = NsRef();
                    Expect(",");
                    multiname.Name = StrRef();
                    break;
                case AbcMultinameKind.RTQName:
                case AbcMultinameKind.RTQNameA:
                    multiname.Name = StrRef();
                    break;
                case AbcMultinameKind.RTQNameL:
                case AbcMultinameKind.RTQNameLA:
                    break;
                case AbcMultinameKind.Multiname:
                case AbcMultinameKind.MultinameA:
                    multiname.Name = StrRef();
                    Expect(",");
                    multiname.NamespaceSet = NsSetRef();
                    break;
                case AbcMultinameKind.MultinameL:
                case AbcMultinameKind.MultinameLA:
                    multiname.NamespaceSet = NsSetRef();
                    break;
                case AbcMultinameKind.TypeName:
                    multiname.Type = MnRef();
                    Expect(",");
                    Expect("[");
                    ReadList("]", () => multiname.TypeParameters.Add(MnRef()));
                    break;
            }

            Expect(")");
            return multiname;
        }

        private double ParseDouble(string text)
        {
            if (text.StartsWith("0x", StringComparison.Ordinal))
                return BitConverter.Int64BitsToDouble(long.Parse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));

            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                throw Error($"\"{text}\" is not a number.");

            return value;
        }

        private string StringLiteral()
        {
            string token = Next();

            if (token.Length == 0 || token[0] != '"')
                throw Error($"expected a string, found {token}.");

            return token.Substring(1);
        }
        #endregion

        #region Tokens
        /// <summary>Moves to the next line that has tokens. String literal tokens are a '"' followed by the unescaped text.</summary>
        private bool NextLine()
        {
            while (lineNumber < lines.Length)
            {
                tokens = Tokenize(lines[lineNumber++]);
                position = 0;

                if (tokens.Count > 0)
                    return true;
            }

            return false;
        }

        private const string Punctuation = "()[],:@*";

        private List<string> Tokenize(string line)
        {
            var result = new List<string>();
            int i = 0;

            while (i < line.Length)
            {
                char c = line[i];

                switch (c)
                {
                    case var _ when char.IsWhiteSpace(c):
                        i++;
                        break;
                    case '/' when i + 1 < line.Length && line[i + 1] == '/':
                        return result;
                    case '"':
                        var value = new StringBuilder("\"");
                        i++;

                        while (true)
                        {
                            if (i >= line.Length)
                                throw Error("string has no closing quote.");

                            c = line[i++];

                            if (c == '"')
                                break;

                            if (c != '\\')
                            {
                                value.Append(c);
                                continue;
                            }

                            if (i >= line.Length)
                                throw Error("string ends with a backslash.");

                            c = line[i++];

                            switch (c)
                            {
                                case 'n': value.Append('\n'); break;
                                case 'r': value.Append('\r'); break;
                                case 't': value.Append('\t'); break;
                                case 'u':
                                    if (i + 4 > line.Length)
                                        throw Error("\\u needs 4 hex digits.");

                                    value.Append((char)int.Parse(line.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                                    i += 4;
                                    break;
                                default: value.Append(c); break;
                            }
                        }

                        result.Add(value.ToString());
                        break;
                    case var _ when Punctuation.IndexOf(c) >= 0:
                        result.Add(c.ToString());
                        i++;
                        break;
                    default:
                        int start = i;

                        while (i < line.Length && !char.IsWhiteSpace(line[i]) && Punctuation.IndexOf(line[i]) < 0 && line[i] != '"' && !(line[i] == '/' && i + 1 < line.Length && line[i + 1] == '/'))
                            i++;

                        result.Add(line.Substring(start, i - start));
                        break;
                }
            }

            return result;
        }

        private void ReadList(string close, Action readItem)
        {
            for (bool first = true; !Accept(close); first = false)
            {
                if (!first)
                    Expect(",");

                readItem();
            }
        }

        private bool AtEnd() => position >= tokens.Count;

        private string Next()
        {
            if (AtEnd())
                throw Error("line ends too soon.");

            return tokens[position++];
        }

        private bool Accept(string token)
        {
            if (AtEnd() || tokens[position] != token)
                return false;

            position++;
            return true;
        }

        private void Expect(string token)
        {
            string found = Next();

            if (found != token)
                throw Error($"expected {token}, found {found}.");
        }

        private void ExpectLineEnd()
        {
            if (!AtEnd())
                throw Error($"unexpected {tokens[position]} at the end of the line.");
        }

        private int Int()
        {
            string token = Next();

            if (!int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                throw Error($"expected a number, found {token}.");

            return value;
        }

        private void CheckIndex(int expected, string what)
        {
            int index = Int();

            if (index != expected)
                throw Error($"{what} {index} is out of order, expected {what} {expected}.");
        }

        private InvalidDataException Error(string message) => new InvalidDataException($"AbcTextReader line {lineNumber}: {message}");
        #endregion
    }
}
