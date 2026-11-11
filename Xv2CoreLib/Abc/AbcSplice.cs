using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Xv2CoreLib.ABC
{
    /// <summary>
    /// Puts one method body from an ABC that mxmlc compiled from edited source into the original ABC. Everything
    /// else in the original keeps its bytes. Pool values the new body needs are found in the original pools by
    /// value, or added at the end. Closures (newfunction) in the new body are added as new methods.
    /// </summary>
    public class AbcSplice
    {
        private readonly Abc target;
        private readonly Abc source;
        //Per pool: the first target index of each value key, and source index to target index
        private readonly Dictionary<string, int>[] firstIndex;
        private readonly Dictionary<int, int>[] mapped = Enumerable.Range(0, Abc.POOL_COUNT).Select(pool => new Dictionary<int, int>()).ToArray();
        //Source class index to target class index, for the classes AddClass copies
        private readonly Dictionary<int, int> classes = new Dictionary<int, int>();

        private AbcSplice(Abc target, Abc source)
        {
            this.target = target;
            this.source = source;
            firstIndex = Abc.BuildFirstIndex(target);
        }

        /// <summary>
        /// Replaces the body of method <paramref name="targetMethod"/> of class <paramref name="className"/> in
        /// <paramref name="target"/> with the body of <paramref name="sourceMethod"/> from <paramref name="source"/>.
        /// The two methods must have the same parameter and return types.
        /// </summary>
        public static void ReplaceMethodBody(Abc target, int targetMethod, Abc source, int sourceMethod, string className)
        {
            ReplaceMethodBody(target, targetMethod, source, sourceMethod, ClassIndex(target, className), ClassIndex(source, className));
        }

        /// <summary>
        /// The same, with the class given by its index in each ABC. File-level helper classes need this, because their
        /// private namespace names differ between Flash CS and mxmlc.
        /// </summary>
        public static void ReplaceMethodBody(Abc target, int targetMethod, Abc source, int sourceMethod, int targetClass, int sourceClass)
        {
            var splice = new AbcSplice(target, source);
            splice.MatchPrivateNamespaces(targetClass, sourceClass);
            splice.CheckSignature(targetMethod, sourceMethod);

            int bodyIndex = target.MethodBodies.FindIndex(item => item.Method == targetMethod);

            if (bodyIndex < 0)
                throw new InvalidDataException($"AbcSplice: method {targetMethod} has no body.");

            AbcMethodBody body = target.MethodBodies[bodyIndex];
            AbcMethodBody newBody = splice.CopyBody(sourceMethod, targetMethod);

            //The scope depth at the start of a method depends on the class nesting in this ABC, so it is kept
            newBody.MaxScopeDepth = body.InitScopeDepth + newBody.MaxScopeDepth - newBody.InitScopeDepth;
            newBody.InitScopeDepth = body.InitScopeDepth;
            target.MethodBodies[bodyIndex] = newBody;

            const AbcMethodFlags codeFlags = AbcMethodFlags.NeedArguments | AbcMethodFlags.NeedActivation | AbcMethodFlags.NeedRest | AbcMethodFlags.SetDxns;
            AbcMethod method = target.Methods[targetMethod];
            method.Flags = method.Flags & ~codeFlags | source.Methods[sourceMethod].Flags & codeFlags;
        }

        /// <summary>
        /// Adds the script (source file) that defines <paramref name="className"/> in <paramref name="source"/> to
        /// <paramref name="target"/>: its classes with their traits, methods and bodies, and its script init. Everything
        /// is appended, so the entries already in the target keep their bytes. Returns the new index of the class.
        /// </summary>
        public static int AddClass(Abc target, Abc source, string className)
        {
            if (target.Instances.Any(instance => target.GetMultinameText(instance.Name) == className))
                throw new InvalidDataException($"AbcSplice: the movie already has a class {className}.");

            int sourceClass = ClassIndex(source, className);
            AbcScript script = ScriptOf(source, sourceClass) ?? throw new InvalidDataException($"AbcSplice: no script defines {className}.");
            var splice = new AbcSplice(target, source);

            //Class indices are given first, because newclass in the script init and class traits name them
            foreach (int index in ScriptClasses(source, sourceClass))
            {
                splice.classes[index] = target.Instances.Count;
                target.Instances.Add(new AbcInstance());
                target.Classes.Add(new AbcClass());
            }

            foreach (var pair in splice.classes)
            {
                AbcInstance from = source.Instances[pair.Key];
                target.Instances[pair.Value] = new AbcInstance()
                {
                    Name = splice.Multiname(from.Name),
                    SuperName = splice.Multiname(from.SuperName),
                    Flags = from.Flags,
                    ProtectedNs = splice.Namespace(from.ProtectedNs),
                    Interfaces = from.Interfaces.Select(splice.Multiname).ToList(),
                    Init = splice.CopyClosure(from.Init),
                    Traits = from.Traits.Select(splice.CopyClassTrait).ToList()
                };
                target.Classes[pair.Value] = new AbcClass()
                {
                    Init = splice.CopyClosure(source.Classes[pair.Key].Init),
                    Traits = source.Classes[pair.Key].Traits.Select(splice.CopyClassTrait).ToList()
                };
            }

            //The last script is the movie's entry point, which the player runs first, so the new one goes before it
            target.Scripts.Insert(Math.Max(0, target.Scripts.Count - 1), new AbcScript()
            {
                Init = splice.CopyClosure(script.Init),
                Traits = script.Traits.Select(splice.CopyClassTrait).ToList()
            });

            return splice.classes[sourceClass];
        }

        public static int ClassIndex(Abc abc, string className)
        {
            int index = abc.Instances.FindIndex(instance => abc.GetMultinameText(instance.Name) == className);
            return index >= 0 ? index : throw new InvalidDataException($"AbcSplice: class {className} not found.");
        }

        private static List<AbcTrait> ClassTraits(Abc abc, int index)
        {
            return abc.Instances[index].Traits.Concat(abc.Classes[index].Traits).ToList();
        }

        /// <summary>
        /// Private namespaces of the compiled class map to the private namespaces of the original class, matched by trait
        /// name. The file-level namespace of helper classes maps by helper class name, so code can still name them.
        /// </summary>
        private void MatchPrivateNamespaces(int targetClass, int sourceClass)
        {
            List<AbcTrait> targetTraits = ClassTraits(target, targetClass);

            foreach (AbcTrait trait in ClassTraits(source, sourceClass))
            {
                AbcMultiname name = source.Multinames[trait.Name];

                if (source.Namespaces[name.Namespace].Kind != AbcNamespaceKind.PrivateNamespace || mapped[Abc.NamespacePool].ContainsKey(name.Namespace))
                    continue;

                AbcTrait match = targetTraits.FirstOrDefault(item => target.Strings[target.Multinames[item.Name].Name] == source.Strings[name.Name]
                    && target.Namespaces[target.Multinames[item.Name].Namespace].Kind == AbcNamespaceKind.PrivateNamespace);

                if (match != null)
                    mapped[Abc.NamespacePool][name.Namespace] = target.Multinames[match.Name].Namespace;
            }

            List<int> targetHelpers = ScriptClasses(target, targetClass);

            foreach (int helper in ScriptClasses(source, sourceClass))
            {
                AbcMultiname name = source.Multinames[source.Instances[helper].Name];

                if (source.Namespaces[name.Namespace].Kind != AbcNamespaceKind.PrivateNamespace || mapped[Abc.NamespacePool].ContainsKey(name.Namespace))
                    continue;

                int match = targetHelpers.Where(item => target.Strings[target.Multinames[target.Instances[item].Name].Name] == source.Strings[name.Name]).DefaultIfEmpty(-1).First();

                if (match >= 0)
                    mapped[Abc.NamespacePool][name.Namespace] = target.Multinames[target.Instances[match].Name].Namespace;
            }
        }

        /// <summary>The classes of the script (source file) that holds a class, the class included.</summary>
        public static List<int> ScriptClasses(Abc abc, int classIndex)
        {
            return ScriptOf(abc, classIndex)?.Traits.Where(trait => trait.Kind == AbcTraitKind.Class).Select(trait => trait.Class).ToList() ?? new List<int>() { classIndex };
        }

        private static AbcScript ScriptOf(Abc abc, int classIndex) => abc.Scripts.FirstOrDefault(item => item.Traits.Any(trait => trait.Kind == AbcTraitKind.Class && trait.Class == classIndex));

        private void CheckSignature(int targetMethod, int sourceMethod)
        {
            string Text(Abc abc, AbcMethod method) => string.Join(",", method.ParamTypes.Select(abc.GetMultinameText)) + ":" + abc.GetMultinameText(method.ReturnType);
            string original = Text(target, target.Methods[targetMethod]), edited = Text(source, source.Methods[sourceMethod]);

            if (original != edited)
                throw new InvalidDataException($"AbcSplice: the edited method has the signature ({edited}), the original has ({original}). Only the body can change.");
        }

        #region Bodies
        private AbcMethodBody CopyBody(int sourceMethod, int targetMethod)
        {
            AbcMethodBody from = source.MethodBodies.FirstOrDefault(item => item.Method == sourceMethod)
                ?? throw new InvalidDataException($"AbcSplice: compiled method {sourceMethod} has no body.");
            List<AbcInstruction> code = AbcCode.Decode(from.Code);

            //Exception offsets become instruction indices, because operand sizes change when indices are remapped
            int IndexAt(int offset) => offset >= from.Code.Length ? code.Count : code.FindIndex(instruction => instruction.Offset == offset);
            var exceptions = from.Exceptions.Select(exception => (exception, IndexAt(exception.From), IndexAt(exception.To), IndexAt(exception.Target))).ToList();

            foreach (AbcInstruction instruction in code)
                RemapOperands(instruction);

            byte[] bytes = AbcCode.Encode(code);
            int OffsetAt(int index) => index >= code.Count ? bytes.Length : code[index].Offset;

            return new AbcMethodBody()
            {
                Method = targetMethod,
                MaxStack = from.MaxStack,
                LocalCount = from.LocalCount,
                InitScopeDepth = from.InitScopeDepth,
                MaxScopeDepth = from.MaxScopeDepth,
                Code = bytes,
                Exceptions = exceptions.Select(item => new AbcException()
                {
                    From = OffsetAt(item.Item2),
                    To = OffsetAt(item.Item3),
                    Target = OffsetAt(item.Item4),
                    Type = Multiname(item.exception.Type),
                    VarName = Multiname(item.exception.VarName)
                }).ToList(),
                Traits = from.Traits.Select(CopyTrait).ToList()
            };
        }

        private void RemapOperands(AbcInstruction instruction)
        {
            AbcOperand[] kinds = instruction.Opcode.Operands;

            for (int i = 0, operand = 0; i < kinds.Length; i++)
            {
                if (kinds[i] == AbcOperand.S24)
                    continue;

                int value = instruction.Operands[operand];

                switch (kinds[i])
                {
                    case AbcOperand.Int: value = Int(value); break;
                    case AbcOperand.UInt: value = UInt(value); break;
                    case AbcOperand.Double: value = Double(value); break;
                    case AbcOperand.String: value = String(value); break;
                    case AbcOperand.Namespace: value = Namespace(value); break;
                    case AbcOperand.Multiname: value = Multiname(value); break;
                    case AbcOperand.Method: value = CopyClosure(value); break;
                    case AbcOperand.Class:
                        if (!classes.TryGetValue(value, out value))
                            throw new InvalidDataException($"AbcSplice: {instruction.Opcode.Name} in an edited method is not supported.");
                        break;
                }

                instruction.Operands[operand++] = value;
            }
        }

        /// <summary>A closure gets a new method and body at the end of the target ABC.</summary>
        private int CopyClosure(int sourceMethod)
        {
            AbcMethod from = source.Methods[sourceMethod];
            var method = new AbcMethod()
            {
                ReturnType = Multiname(from.ReturnType),
                ParamTypes = from.ParamTypes.Select(Multiname).ToList(),
                Name = String(from.Name),
                Flags = from.Flags,
                Options = from.Options.Select(option => new AbcOption() { Kind = option.Kind, Value = ConstantValue(option.Kind, option.Value) }).ToList(),
                ParamNames = from.ParamNames.Select(String).ToList()
            };

            target.Methods.Add(method);
            int index = target.Methods.Count - 1;
            target.MethodBodies.Add(CopyBody(sourceMethod, index));
            return index;
        }

        //Metadata is dropped: the player does not read it
        private AbcTrait CopyClassTrait(AbcTrait from)
        {
            switch (from.Kind)
            {
                case AbcTraitKind.Slot:
                case AbcTraitKind.Const:
                    return CopyTrait(from);
                case AbcTraitKind.Class:
                    return new AbcTrait() { Name = Multiname(from.Name), Kind = from.Kind, Attributes = from.Attributes & ~AbcTraitAttributes.Metadata, SlotId = from.SlotId, Class = classes[from.Class] };
                default:
                    return new AbcTrait() { Name = Multiname(from.Name), Kind = from.Kind, Attributes = from.Attributes & ~AbcTraitAttributes.Metadata, DispId = from.DispId, Method = CopyClosure(from.Method) };
            }
        }

        private AbcTrait CopyTrait(AbcTrait from)
        {
            if (from.Kind != AbcTraitKind.Slot && from.Kind != AbcTraitKind.Const)
                throw new InvalidDataException($"AbcSplice: {from.Kind} traits in an edited method body are not supported.");

            return new AbcTrait()
            {
                Name = Multiname(from.Name),
                Kind = from.Kind,
                Attributes = from.Attributes & ~AbcTraitAttributes.Metadata,
                SlotId = from.SlotId,
                TypeName = Multiname(from.TypeName),
                ValueKind = from.ValueKind,
                ValueIndex = ConstantValue(from.ValueKind, from.ValueIndex)
            };
        }
        #endregion

        #region Pools
        /// <summary>The first target entry with this key, or a new entry that <paramref name="add"/> puts at the end of the pool.</summary>
        private int Find(int pool, string key, Action add)
        {
            if (firstIndex[pool].TryGetValue(key, out int found))
                return found;

            add();
            int index = Abc.PoolCount(target, pool) - 1;
            firstIndex[pool][key] = index;
            return index;
        }

        /// <summary>A source entry that was mapped before keeps its target index, so each entry is remapped once.</summary>
        private int Cached(int pool, int index, Func<int> map)
        {
            if (index == 0)
                return 0;

            if (!mapped[pool].TryGetValue(index, out int result))
                mapped[pool][index] = result = map();

            return result;
        }

        private int Int(int index) => Cached(Abc.IntPool, index, () => Find(Abc.IntPool, Abc.IntKey(source.Ints[index]), () => target.Ints.Add(source.Ints[index])));

        private int UInt(int index) => Cached(Abc.UIntPool, index, () => Find(Abc.UIntPool, Abc.UIntKey(source.UInts[index]), () => target.UInts.Add(source.UInts[index])));

        private int Double(int index) => Cached(Abc.DoublePool, index, () => Find(Abc.DoublePool, Abc.DoubleKey(source.Doubles[index]), () => target.Doubles.Add(source.Doubles[index])));

        private int String(int index) => Cached(Abc.StringPool, index, () => Find(Abc.StringPool, source.Strings[index], () => target.Strings.Add(source.Strings[index])));

        private int ConstantValue(AbcConstantKind kind, int index)
        {
            switch (kind)
            {
                case AbcConstantKind.Int: return Int(index);
                case AbcConstantKind.UInt: return UInt(index);
                case AbcConstantKind.Double: return Double(index);
                case AbcConstantKind.Utf8: return String(index);
                case AbcConstantKind.Undefined:
                case AbcConstantKind.False:
                case AbcConstantKind.True:
                case AbcConstantKind.Null: return index;
                default: return Namespace(index);
            }
        }

        private int Namespace(int index)
        {
            return Cached(Abc.NamespacePool, index, () =>
            {
                AbcNamespace from = source.Namespaces[index];
                var ns = new AbcNamespace() { Kind = from.Kind, Name = String(from.Name) };

                //A private namespace with no matching trait (for example the file scope in a namespace set) gets its own
                //new entry, so it cannot match a private member of another class
                if (from.Kind == AbcNamespaceKind.PrivateNamespace)
                {
                    target.Namespaces.Add(ns);
                    return target.Namespaces.Count - 1;
                }

                return Find(Abc.NamespacePool, Abc.NamespaceKey(ns), () => target.Namespaces.Add(ns));
            });
        }

        private int NamespaceSet(int index)
        {
            return Cached(Abc.NamespaceSetPool, index, () =>
            {
                List<int> set = source.NamespaceSets[index].Select(Namespace).ToList();
                return Find(Abc.NamespaceSetPool, Abc.NamespaceSetKey(set), () => target.NamespaceSets.Add(set));
            });
        }

        private int Multiname(int index)
        {
            return Cached(Abc.MultinamePool, index, () =>
            {
                AbcMultiname from = source.Multinames[index];
                var multiname = new AbcMultiname()
                {
                    Kind = from.Kind,
                    Namespace = Namespace(from.Namespace),
                    Name = String(from.Name),
                    NamespaceSet = NamespaceSet(from.NamespaceSet),
                    Type = Multiname(from.Type),
                    TypeParameters = from.TypeParameters.Select(Multiname).ToList()
                };

                return Find(Abc.MultinamePool, Abc.MultinameKey(multiname), () => target.Multinames.Add(multiname));
            });
        }
        #endregion
    }
}
