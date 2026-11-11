using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Xv2CoreLib.ABC
{
    /// <summary>
    /// Turns ABC bytecode back into AS3 source, one .as file per class. The output is meant to compile with mxmlc
    /// to the same classes, traits and method code (register numbers and label layout can differ).
    /// Methods that cannot be decompiled get a comment with the reason and a throw, so the file still compiles.
    /// </summary>
    public class AbcDecompiler
    {
        internal const string Indent = "   ";

        internal readonly Abc Abc;
        private readonly Dictionary<int, AbcMethodBody> bodies = new Dictionary<int, AbcMethodBody>();
        private readonly Dictionary<string, int> classIndexByName = new Dictionary<string, int>();
        //Namespace consts in this ABC ("namespace motion_internal = uri"), by URI: package and name
        private readonly Dictionary<string, (string Package, string Name)> namespaceConsts = new Dictionary<string, (string, string)>();
        private readonly Dictionary<string, string> importsByShortName = new Dictionary<string, string>();
        private string currentPackage = "";
        private int currentClass = -1;

        /// <summary>Relative path ("package/folders/Class.as") to source text.</summary>
        public Dictionary<string, string> Files { get; } = new Dictionary<string, string>();

        /// <summary>One line per method that was not decompiled: "Class.method: reason".</summary>
        public List<string> Errors { get; } = new List<string>();

        /// <summary>
        /// Classes that are not written because their name is not an AS3 name. Flash CS makes these for bitmap
        /// library items, for example class "png" in package "_img/option_ss".
        /// </summary>
        public List<string> Skipped { get; } = new List<string>();

        /// <summary>Paths in <see cref="Files"/> of Adobe library classes (package fl and below). The editor shows them read-only.</summary>
        public HashSet<string> LibraryFiles { get; } = new HashSet<string>();

        public AbcDecompiler(Abc abc)
        {
            Abc = abc;

            foreach (AbcMethodBody body in abc.MethodBodies)
                bodies[body.Method] = body;

            for (int i = 0; i < abc.Instances.Count; i++)
                classIndexByName[abc.GetMultinameText(abc.Instances[i].Name)] = i;

            foreach (AbcTrait trait in abc.Scripts.SelectMany(script => script.Traits).Where(trait => trait.Kind == AbcTraitKind.Const && trait.ValueKind == (AbcConstantKind)AbcNamespaceKind.Namespace))
            {
                AbcMultiname name = abc.Multinames[trait.Name];
                string uri = abc.Strings[abc.Namespaces[trait.ValueIndex].Name] ?? "";
                namespaceConsts[uri] = (abc.Strings[abc.Namespaces[name.Namespace].Name] ?? "", abc.Strings[name.Name]);
            }

            foreach (AbcScript script in abc.Scripts)
                DecompileScript(script);
        }

        #region Classes
        /// <summary>
        /// One file per script: the public or internal class goes in the package block. Classes in a private
        /// namespace are file-level helper classes after the package block.
        /// </summary>
        private void DecompileScript(AbcScript script)
        {
            AbcTrait main = null;
            var helpers = new List<AbcTrait>();

            foreach (AbcTrait trait in script.Traits)
            {
                if (trait.Kind == AbcTraitKind.Const && trait.ValueKind == (AbcConstantKind)AbcNamespaceKind.Namespace)
                    WriteNamespace(trait);
                else if (trait.Kind != AbcTraitKind.Class)
                    Errors.Add($"script trait {Abc.GetMultinameText(trait.Name)}: only classes and namespaces are written");
                else if (ClassNamespaceKind(trait.Class) == AbcNamespaceKind.PrivateNamespace)
                    helpers.Add(trait);
                else if (main == null)
                    main = trait;
                else
                    Errors.Add($"{Abc.GetMultinameText(trait.Name)}: a second package class in one script is not written");
            }

            if (main == null)
            {
                helpers.ForEach(helper => Errors.Add($"{Abc.GetMultinameText(helper.Name)}: helper class without a package class is not written"));
                return;
            }

            AbcMultiname name = Abc.Multinames[Abc.Instances[main.Class].Name];
            string package = Abc.Strings[Abc.Namespaces[name.Namespace].Name] ?? "";
            string className = Abc.Strings[name.Name];

            if (!IsIdentifier(className) || package.Split('.').Any(part => part.Length > 0 && !IsIdentifier(part)))
            {
                Skipped.Add(Abc.GetMultinameText(Abc.Instances[main.Class].Name));
                return;
            }

            var lines = ClassText(main.Class, package).Select(line => line.Length > 0 ? Indent + line : "").ToList();
            lines.Add("}");

            //Code outside the package block sees no package names without an import, so helpers import every package class
            foreach (AbcTrait helper in helpers)
            {
                lines.Add("");
                lines.AddRange(ClassText(helper.Class, ""));
            }

            AddFile(package, className, lines);
        }

        /// <summary>A namespace const such as "public namespace motion_internal = "uri"" gets its own file, like a class.</summary>
        private void WriteNamespace(AbcTrait trait)
        {
            AbcMultiname name = Abc.Multinames[trait.Name];
            string package = Abc.Strings[Abc.Namespaces[name.Namespace].Name] ?? "";
            string uri = AbcTextWriter.Quote(Abc.Strings[Abc.Namespaces[trait.ValueIndex].Name] ?? "");
            AddFile(package, Abc.Strings[name.Name], new List<string>() { Indent + "public namespace " + Abc.Strings[name.Name] + " = " + uri + ";", "}" });
        }

        /// <summary>Adds "package/Name.as". Lines are the package block content and its closing brace (and any helper classes after it).</summary>
        private void AddFile(string package, string name, List<string> lines)
        {
            var file = new StringBuilder();
            string folder = package.Replace('.', '/');
            string path = (folder.Length > 0 ? folder + "/" : "") + name + ".as";

            if (package == "fl" || package.StartsWith("fl."))
            {
                LibraryFiles.Add(path);
                file.Append("// Adobe Flash library code (").Append(package).Append("), compiled into the movie by Flash CS. Read-only in the editor.\n");
            }

            file.Append("package").Append(package.Length > 0 ? " " + package : "").Append("\n{\n");
            AppendLines(file, lines, "");
            Files[path] = file.ToString();
        }

        private AbcNamespaceKind ClassNamespaceKind(int classIndex) => Abc.Namespaces[Abc.Multinames[Abc.Instances[classIndex].Name].Namespace].Kind;

        private static string ClassModifier(AbcNamespaceKind namespaceKind)
        {
            switch (namespaceKind)
            {
                case AbcNamespaceKind.PackageInternalNs:
                    return "internal ";
                case AbcNamespaceKind.PrivateNamespace:
                    return "";
                default:
                    return "public ";
            }
        }

        private static bool IsIdentifier(string text)
        {
            return text.Length > 0 && (char.IsLetter(text[0]) || text[0] == '_' || text[0] == '$') && text.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '$');
        }

        private static void AppendLines(StringBuilder file, List<string> lines, string indent)
        {
            foreach (string line in lines)
                file.Append(line.Length > 0 ? indent + line : "").Append('\n');
        }

        private List<string> ClassText(int classIndex, string package)
        {
            currentClass = classIndex;
            currentPackage = package;
            AbcInstance instance = Abc.Instances[classIndex];
            AbcClass abcClass = Abc.Classes[classIndex];
            AbcMultiname name = Abc.Multinames[instance.Name];
            string className = Abc.Strings[name.Name];
            importsByShortName.Clear();
            importsByShortName[className] = package.Length == 0 ? className : package + "." + className;

            bool isInterface = instance.Flags.HasFlag(AbcInstanceFlags.Interface);
            var members = new List<string>();
            var header = new StringBuilder(ClassModifier(ClassNamespaceKind(classIndex)));

            if (instance.Flags.HasFlag(AbcInstanceFlags.Final))
                header.Append("final ");

            if (!instance.Flags.HasFlag(AbcInstanceFlags.Sealed) && !isInterface)
                header.Append("dynamic ");

            header.Append(isInterface ? "interface " : "class ").Append(className);

            if (isInterface)
            {
                if (instance.Interfaces.Count > 0)
                    header.Append(" extends ").Append(string.Join(", ", instance.Interfaces.Select(TypeName)));

                foreach (AbcTrait trait in instance.Traits)
                    members.Add(MethodText(trait, false, true, className));
            }
            else
            {
                if (instance.SuperName != 0 && Abc.GetMultinameText(instance.SuperName) != "Object")
                    header.Append(" extends ").Append(TypeName(instance.SuperName));

                if (instance.Interfaces.Count > 0)
                    header.Append(" implements ").Append(string.Join(", ", instance.Interfaces.Select(TypeName)));

                WriteMembers(instance, abcClass, className, members);
            }

            var lines = importsByShortName.Values.Where(full => full.Contains('.') && !full.StartsWith("__AS3__.") && PackageOf(full) != package)
                .OrderBy(full => full).Select(full => "import " + full + ";").ToList();

            if (lines.Count > 0)
                lines.Add("");

            lines.Add(header.ToString());
            lines.Add("{");

            for (int i = 0; i < members.Count; i++)
            {
                if (i > 0)
                    lines.Add("");

                lines.AddRange(members[i].Split('\n').Select(line => line.Length > 0 ? Indent + line : ""));
            }

            lines.Add("}");
            return lines;
        }

        private static string PackageOf(string fullName)
        {
            int dot = fullName.LastIndexOf('.');
            return dot < 0 ? "" : fullName.Substring(0, dot);
        }

        private void WriteMembers(AbcInstance instance, AbcClass abcClass, string className, List<string> members)
        {
            var staticInit = DecompileInit(abcClass.Init, true, className, abcClass.Traits, "static init");
            var instanceInit = DecompileInit(instance.Init, false, "this", instance.Traits, "constructor");

            var staticFields = abcClass.Traits.Where(IsField).Select(trait => FieldText(trait, true, staticInit.Values)).ToList();
            var instanceFields = instance.Traits.Where(IsField).Select(trait => FieldText(trait, false, instanceInit.Values)).ToList();

            if (staticFields.Count > 0)
                members.Add(string.Join("\n", staticFields));

            if (staticInit.Body.Count > 0)
                members.Add(string.Join("\n", staticInit.Body));

            if (instanceFields.Count > 0)
                members.Add(string.Join("\n", instanceFields));

            string parameters = ParameterText(instance.Init, instanceInit.Decompiler);
            //Flash CS keeps a ":void" written on a constructor in the bytecode
            string returnType = instance.Init < Abc.Methods.Count && TypeName(Abc.Methods[instance.Init].ReturnType) == "void" ? ":void" : "";
            members.Add(Block("public function " + className + "(" + parameters + ")" + returnType, instanceInit.Body));

            foreach (AbcTrait trait in instance.Traits.Where(trait => !IsField(trait)))
                members.Add(MethodText(trait, false, false, "this"));

            foreach (AbcTrait trait in abcClass.Traits.Where(trait => !IsField(trait)))
                members.Add(MethodText(trait, true, false, className));
        }

        private static bool IsField(AbcTrait trait) => trait.Kind == AbcTraitKind.Slot || trait.Kind == AbcTraitKind.Const;

        /// <summary>
        /// Decompiles a constructor or static init. Leading stores to the class's own slots ("initproperty") become the
        /// field initializers and are left out of the body. In a constructor only consts are moved. Flash CS writes
        /// every field initializer as a store after super(), and a store in the constructor body compiles to that order.
        /// </summary>
        private (List<string> Body, AbcMethodDecompiler Decompiler, Dictionary<AbcTrait, string> Values) DecompileInit(int methodIndex, bool isStatic, string thisText, List<AbcTrait> traits, string what)
        {
            var values = new Dictionary<AbcTrait, string>();
            var decompiler = new AbcMethodDecompiler(this, methodIndex, bodies[methodIndex], thisText);

            try
            {
                List<AbcStmt> stmts = decompiler.Build();

                foreach (AbcStmt stmt in stmts)
                {
                    if (stmt.Kind != AbcStmtKind.Expr && stmt.Kind != AbcStmtKind.Label)
                        break;

                    if (stmt.InitName < 0)
                        continue;

                    AbcExpr receiver = stmt.Expr.Args[0].Inner;
                    AbcTrait trait = traits.FirstOrDefault(item => (item.Kind == AbcTraitKind.Const || isStatic && IsField(item)) && SameName(item.Name, stmt.InitName));

                    if (trait == null || values.ContainsKey(trait) || receiver == null || (receiver.Kind != AbcExprKind.This && receiver.Kind != AbcExprKind.FindProperty))
                        continue;

                    string value = AbcExpr.Wrap(stmt.Expr.Args[1], AbcExpr.PrecAssign);

                    //An initializer cannot read "this" or the parameters
                    if (decompiler.UsesMethodNames(value))
                        continue;

                    values[trait] = value;
                    stmt.Hidden = true;
                }

                return (decompiler.Emit(), decompiler, values);
            }
            catch (Exception exception) when (exception is NotSupportedException || exception is InvalidDataException)
            {
                return (ErrorBody(what, exception), decompiler, new Dictionary<AbcTrait, string>());
            }
        }

        private bool SameName(int a, int b)
        {
            AbcMultiname first = Abc.Multinames[a], second = Abc.Multinames[b];
            return Abc.Strings[first.Name] == Abc.Strings[second.Name] && Abc.Namespaces[first.Namespace].Kind == Abc.Namespaces[second.Namespace].Kind;
        }

        private List<string> ErrorBody(string what, Exception exception)
        {
            string className = currentClass >= 0 ? Abc.GetMultinameText(Abc.Instances[currentClass].Name) : "";
            Errors.Add($"{className} {what}: {exception.Message}");
            return new List<string>() { "// decompile error: " + exception.Message, "throw new Error(\"not decompiled\");" };
        }

        private string FieldText(AbcTrait trait, bool isStatic, Dictionary<AbcTrait, string> codeValues)
        {
            string text = TraitModifiers(trait, isStatic) + (trait.Kind == AbcTraitKind.Const ? "const " : "var ") + Abc.Strings[Abc.Multinames[trait.Name].Name] + ":" + TypeName(trait.TypeName);

            if (codeValues.TryGetValue(trait, out string value))
                text += " = " + value;
            else if (trait.ValueIndex != 0 || trait.ValueKind != 0)
                text += " = " + ConstantText(Abc, trait.ValueKind, trait.ValueIndex);

            return text + ";";
        }

        private string TraitModifiers(AbcTrait trait, bool isStatic)
        {
            var text = new StringBuilder();

            if (trait.Attributes.HasFlag(AbcTraitAttributes.Override))
                text.Append("override ");

            //Static methods are always final in the bytecode, but "final static" does not compile
            if (trait.Attributes.HasFlag(AbcTraitAttributes.Final) && !isStatic && trait.Kind != AbcTraitKind.Slot && trait.Kind != AbcTraitKind.Const)
                text.Append("final ");

            text.Append(NamespaceModifier(Abc.Multinames[trait.Name].Namespace));

            if (isStatic)
                text.Append("static ");

            return text.ToString();
        }

        private string NamespaceModifier(int ns)
        {
            switch (Abc.Namespaces[ns].Kind)
            {
                case AbcNamespaceKind.PrivateNamespace: return "private ";
                case AbcNamespaceKind.PackageNamespace: return "public ";
                case AbcNamespaceKind.PackageInternalNs: return "internal ";
                case AbcNamespaceKind.ProtectedNamespace:
                case AbcNamespaceKind.StaticProtectedNs: return "protected ";
                case AbcNamespaceKind.Namespace when NamespaceName(ns) != null: return NamespaceName(ns) + " ";
                default: throw new NotSupportedException($"member in namespace {Abc.Strings[Abc.Namespaces[ns].Name]}");
            }
        }

        private string MethodText(AbcTrait trait, bool isStatic, bool isInterface, string thisText)
        {
            string name = Abc.Strings[Abc.Multinames[trait.Name].Name];
            string kind = trait.Kind == AbcTraitKind.Getter ? "get " : trait.Kind == AbcTraitKind.Setter ? "set " : "";
            AbcMethod method = Abc.Methods[trait.Method];

            if (isInterface)
                return "function " + kind + name + "(" + ParameterText(trait.Method, null) + "):" + TypeName(method.ReturnType) + ";";

            if (trait.Kind == AbcTraitKind.Class || trait.Kind == AbcTraitKind.Function)
            {
                Errors.Add($"{name}: class and function traits inside a class are not written");
                return "// " + name + " not written";
            }

            AbcMethodDecompiler decompiler = null;
            List<string> body;

            try
            {
                decompiler = new AbcMethodDecompiler(this, trait.Method, bodies[trait.Method], thisText);
                decompiler.Build();
                body = decompiler.Emit();
            }
            catch (Exception exception) when (exception is NotSupportedException || exception is InvalidDataException)
            {
                body = ErrorBody(name, exception);
            }

            string modifiers;

            try
            {
                modifiers = TraitModifiers(trait, isStatic);
            }
            catch (NotSupportedException exception)
            {
                Errors.Add($"{name}: {exception.Message}");
                modifiers = "public ";
            }

            string header = modifiers + "function " + kind + name + "(" + ParameterText(trait.Method, decompiler) + "):" + TypeName(method.ReturnType);
            return Block(header, body);
        }

        private static string Block(string header, List<string> body)
        {
            var text = new StringBuilder(header).Append("\n{\n");
            AppendLines(text, body, Indent);
            return text.Append('}').ToString();
        }

        /// <summary>"a:int, b:String = \"x\", ...rest". Names come from the method decompiler when there is one.</summary>
        private string ParameterText(int methodIndex, AbcMethodDecompiler decompiler)
        {
            AbcMethod method = Abc.Methods[methodIndex];
            int count = method.ParamTypes.Count;
            int firstOptional = count - method.Options.Count;
            var parameters = new List<string>();

            for (int i = 0; i < count; i++)
            {
                string name = decompiler != null ? decompiler.RegisterName(i + 1)
                    : method.Flags.HasFlag(AbcMethodFlags.HasParamNames) ? Abc.Strings[method.ParamNames[i]] : "param" + (i + 1);
                string text = name + ":" + TypeName(method.ParamTypes[i]);

                if (i >= firstOptional)
                {
                    AbcOption option = method.Options[i - firstOptional];
                    text += " = " + ConstantText(Abc, option.Kind, option.Value);
                }

                parameters.Add(text);
            }

            if (method.Flags.HasFlag(AbcMethodFlags.NeedRest))
                parameters.Add("..." + (decompiler != null ? decompiler.RegisterName(count + 1) : "rest"));

            return string.Join(", ", parameters);
        }

        internal string FunctionExpression(int methodIndex)
        {
            if (!bodies.TryGetValue(methodIndex, out AbcMethodBody body))
                throw new NotSupportedException($"function {methodIndex} has no body");

            var decompiler = new AbcMethodDecompiler(this, methodIndex, body, "this");
            decompiler.Build();
            List<string> lines = decompiler.Emit();
            string header = "function(" + ParameterText(methodIndex, decompiler) + "):" + TypeName(Abc.Methods[methodIndex].ReturnType);
            return Block(header, lines);
        }
        #endregion

        #region Names and values
        /// <summary>The name to print for a multiname. A class or function in another package is imported and printed short.</summary>
        internal string PropertyName(int index)
        {
            if (index == 0)
                return "*";

            AbcMultiname multiname = Abc.Multinames[index];

            switch (multiname.Kind)
            {
                case AbcMultinameKind.QName:
                case AbcMultinameKind.QNameA:
                {
                    string name = Abc.Strings[multiname.Name];
                    AbcNamespace ns = Abc.Namespaces[multiname.Namespace];
                    string prefix = multiname.Kind == AbcMultinameKind.QNameA ? "@" : "";

                    if (ns.Kind == AbcNamespaceKind.PackageNamespace && !string.IsNullOrEmpty(Abc.Strings[ns.Name]))
                        return prefix + ImportedName(Abc.Strings[ns.Name], name);

                    if (ns.Kind == AbcNamespaceKind.Namespace && NamespaceName(multiname.Namespace) != null)
                        return prefix + NamespaceName(multiname.Namespace) + "::" + name;

                    return prefix + name;
                }
                case AbcMultinameKind.Multiname:
                case AbcMultinameKind.MultinameA:
                case AbcMultinameKind.RTQName:
                case AbcMultinameKind.RTQNameA:
                    return (multiname.Kind == AbcMultinameKind.MultinameA || multiname.Kind == AbcMultinameKind.RTQNameA ? "@" : "") + Abc.Strings[multiname.Name];
                case AbcMultinameKind.TypeName:
                    return TypeName(index);
                default:
                    return "";
            }
        }

        /// <summary>The name of the namespace const for a user namespace (imported when it is in another package), or null.</summary>
        private string NamespaceName(int ns)
        {
            string uri = Abc.Strings[Abc.Namespaces[ns].Name] ?? "";

            if (!namespaceConsts.TryGetValue(uri, out var found))
                return null;

            return found.Package.Length > 0 ? ImportedName(found.Package, found.Name) : found.Name;
        }

        private string ImportedName(string package, string name)
        {
            string full = package + "." + name;

            if (package == currentPackage)
                return name;

            if (importsByShortName.TryGetValue(name, out string existing) && existing != full)
                return full;

            importsByShortName[name] = full;
            return name;
        }

        internal string TypeName(int index)
        {
            if (index == 0)
                return "*";

            AbcMultiname multiname = Abc.Multinames[index];

            if (multiname.Kind == AbcMultinameKind.TypeName)
                return "Vector.<" + string.Join(", ", multiname.TypeParameters.Select(TypeName)) + ">";

            return PropertyName(index);
        }

        internal string NamespaceText(int index) => NamespaceText(Abc, index);

        private static string NamespaceText(Abc abc, int index) => AbcTextWriter.Quote(abc.Strings[abc.Namespaces[index].Name] ?? "");

        internal static string DoubleText(double value)
        {
            if (double.IsNaN(value))
                return "NaN";

            if (double.IsPositiveInfinity(value))
                return "Infinity";

            if (double.IsNegativeInfinity(value))
                return "-Infinity";

            return AbcTextWriter.DoubleText(value);
        }

        /// <summary>The AS3 text of a constant, as a trait value or an optional parameter has it.</summary>
        public static string ConstantText(Abc abc, AbcConstantKind kind, int index)
        {
            switch (kind)
            {
                case AbcConstantKind.Int: return abc.Ints[index].ToString(CultureInfo.InvariantCulture);
                case AbcConstantKind.UInt: return abc.UInts[index].ToString(CultureInfo.InvariantCulture);
                case AbcConstantKind.Double: return DoubleText(abc.Doubles[index]);
                case AbcConstantKind.Utf8: return AbcTextWriter.Quote(abc.Strings[index]);
                case AbcConstantKind.True: return "true";
                case AbcConstantKind.False: return "false";
                case AbcConstantKind.Null: return "null";
                case AbcConstantKind.Undefined: return "undefined";
                default: return NamespaceText(abc, index);
            }
        }

        /// <summary>
        /// The type of a member of the class being written (or a class it extends in this ABC), found by name.
        /// For a call, the return type of the method. Null when the member is not known.
        /// </summary>
        internal string MemberType(int multiname, bool call)
        {
            string name = Abc.Strings[Abc.Multinames[multiname].Name];

            for (int classIndex = currentClass; classIndex >= 0;)
            {
                foreach (AbcTrait trait in Abc.Instances[classIndex].Traits.Concat(Abc.Classes[classIndex].Traits))
                {
                    if (Abc.Strings[Abc.Multinames[trait.Name].Name] != name)
                        continue;

                    switch (trait.Kind)
                    {
                        case AbcTraitKind.Slot:
                        case AbcTraitKind.Const:
                            return call ? null : TypeName(trait.TypeName);
                        case AbcTraitKind.Getter:
                            return call ? null : TypeName(Abc.Methods[trait.Method].ReturnType);
                        case AbcTraitKind.Method:
                            return call ? TypeName(Abc.Methods[trait.Method].ReturnType) : "Function";
                    }
                }

                classIndex = classIndexByName.TryGetValue(Abc.GetMultinameText(Abc.Instances[classIndex].SuperName), out int superIndex) ? superIndex : -1;
            }

            return null;
        }
        #endregion

        /// <summary>Values an instruction pops and pushes on the operand stack (scope stack changes are not counted).</summary>
        public static (int Pops, int Pushes) StackEffect(Abc abc, AbcInstruction instruction)
        {
            List<int> operands = instruction.Operands;
            int pops = instruction.Opcode.Pops, pushes = instruction.Opcode.Pushes;

            int Runtime(int multiname)
            {
                switch (abc.Multinames[multiname].Kind)
                {
                    case AbcMultinameKind.RTQName:
                    case AbcMultinameKind.RTQNameA:
                    case AbcMultinameKind.MultinameL:
                    case AbcMultinameKind.MultinameLA:
                        return 1;
                    case AbcMultinameKind.RTQNameL:
                    case AbcMultinameKind.RTQNameLA:
                        return 2;
                    default:
                        return 0;
                }
            }

            switch (instruction.Opcode.Name)
            {
                case "call": case "construct": case "applytype": case "constructsuper": case "newarray":
                    return (pops + operands[0], pushes);
                case "callmethod": case "callstatic":
                    return (pops + operands[1], pushes);
                case "callsuper": case "callproperty": case "constructprop": case "callproplex": case "callsupervoid": case "callpropvoid":
                    return (pops + Runtime(operands[0]) + operands[1], pushes);
                case "newobject":
                    return (pops + 2 * operands[0], pushes);
                case "findpropstrict": case "findproperty": case "getproperty": case "getsuper": case "deleteproperty": case "getdescendants":
                case "setproperty": case "initproperty": case "setsuper":
                    return (pops + Runtime(operands[0]), pushes);
                default:
                    return (pops, pushes);
            }
        }
    }

    internal enum AbcExprKind
    {
        Other,
        Const,
        Local,
        This,
        FindProperty,
        Global,
        Activation,
        CatchScope,
        Property,
        Call,
        Not,
        Binary,
        Ternary,
        Assign,
        Increment,
        Decrement,
        Convert,
        HasNext2,
        NextName,
        NextValue,
        //The caught value at the start of a catch block
        Exception,
        //"ns::name" with a namespace from the stack, printed after a dot
        QualifiedName
    }

    /// <summary>
    /// One rebuilt AS3 expression. The text is built when the node is made, so only the fields that later
    /// pattern checks need are kept (kind, children, register, value).
    /// </summary>
    internal class AbcExpr
    {
        //Higher binds tighter
        public const int PrecAssign = 1, PrecTernary = 2, PrecOr = 3, PrecAnd = 4, PrecBitOr = 5, PrecBitXor = 6, PrecBitAnd = 7,
            PrecEquality = 8, PrecRelation = 9, PrecShift = 10, PrecAdd = 11, PrecMultiply = 12, PrecUnary = 13, PrecPostfix = 14,
            PrecMember = 15, PrecPrimary = 16;

        public AbcExprKind Kind;
        public string Text;
        public int Precedence = PrecPrimary;
        public List<AbcExpr> Args = new List<AbcExpr>();
        //Local: a register (Register >= 0) or an activation slot variable (Register -1, Value is the slot id)
        public int Register = -1;
        //Const: the value (int, uint, double, string, bool or null). Binary: the operator. Assign: the compound operator or null.
        public object Value;
        //AS3 type of the value when it is known, else null
        public string Type;
        //Convert: the value before the conversion. Property: the receiver.
        public AbcExpr Inner;

        /// <summary>The node without conversions around it. Used to find values that a dup put on the stack twice.</summary>
        public AbcExpr Root => Kind == AbcExprKind.Convert ? Inner.Root : this;

        public static AbcExpr Make(AbcExprKind kind, string text, int precedence = PrecPrimary, params AbcExpr[] args)
        {
            return new AbcExpr() { Kind = kind, Text = text, Precedence = precedence, Args = args.ToList() };
        }

        public static AbcExpr Const(object value, string text, string type)
        {
            int precedence = text.StartsWith("-") ? PrecUnary : PrecPrimary;
            return new AbcExpr() { Kind = AbcExprKind.Const, Text = text, Precedence = precedence, Value = value, Type = type };
        }

        public static AbcExpr Convert(AbcExpr inner, string type)
        {
            return new AbcExpr() { Kind = AbcExprKind.Convert, Text = inner.Text, Precedence = inner.Precedence, Inner = inner, Type = type };
        }

        public static string Wrap(AbcExpr expr, int minPrecedence)
        {
            return expr.Precedence < minPrecedence ? "(" + expr.Text + ")" : expr.Text;
        }

        public static AbcExpr Binary(string op, AbcExpr left, AbcExpr right)
        {
            int precedence = BinaryPrecedence(op);
            string text = Wrap(left, precedence) + " " + op + " " + Wrap(right, precedence + 1);
            var expr = Make(AbcExprKind.Binary, text, precedence, left, right);
            expr.Value = op;
            expr.Type = op == "+" ? AddType(left.Type, right.Type) : BinaryType(op);
            return expr;
        }

        public static AbcExpr Unary(string op, AbcExpr operand)
        {
            //"- -x" must keep the space
            string text = op + (op == "-" && operand.Text.StartsWith("-") || char.IsLetter(op[op.Length - 1]) ? " " : "") + Wrap(operand, PrecUnary);
            return Make(op == "!" ? AbcExprKind.Not : AbcExprKind.Other, text, PrecUnary, operand);
        }

        public static AbcExpr Not(AbcExpr operand)
        {
            var expr = Unary("!", operand);
            expr.Type = "Boolean";
            return expr;
        }

        /// <summary>The condition with the opposite result. Only exact opposites are flipped, so NaN compares keep their meaning.</summary>
        public static AbcExpr Negate(AbcExpr expr)
        {
            if (expr.Kind == AbcExprKind.Not)
                return expr.Args[0];

            if (expr.Kind == AbcExprKind.Binary)
            {
                string op = (string)expr.Value;
                string opposite = op == "==" ? "!=" : op == "!=" ? "==" : op == "===" ? "!==" : op == "!==" ? "===" : null;

                if (opposite != null)
                    return Binary(opposite, expr.Args[0], expr.Args[1]);
            }

            return Not(expr);
        }

        public static AbcExpr Ternary(AbcExpr condition, AbcExpr whenTrue, AbcExpr whenFalse)
        {
            string text = Wrap(condition, PrecOr) + " ? " + Wrap(whenTrue, PrecAssign) + " : " + Wrap(whenFalse, PrecAssign);
            var expr = Make(AbcExprKind.Ternary, text, PrecTernary, condition, whenTrue, whenFalse);
            expr.Type = whenTrue.Type == whenFalse.Type ? whenTrue.Type : null;
            return expr;
        }

        public static AbcExpr Assign(AbcExpr target, AbcExpr value)
        {
            AbcExpr root = value.Root;
            string text;

            if ((root.Kind == AbcExprKind.Increment || root.Kind == AbcExprKind.Decrement) && IsSameTarget(root.Args[0], target))
            {
                text = target.Text + (root.Kind == AbcExprKind.Increment ? "++" : "--");
                return Make(AbcExprKind.Assign, text, PrecPostfix, target, value);
            }

            text = target.Text + " = " + Wrap(value, PrecAssign);

            //x = x + y as x += y, only for plain names (a property receiver is read twice in the source, but "+=" reads it once)
            if (root.Kind == AbcExprKind.Binary && target.Kind == AbcExprKind.Local && root.Args[0].Text == target.Text && IsCompoundOperator((string)root.Value))
            {
                text = target.Text + " " + root.Value + "= " + Wrap(root.Args[1], PrecAssign);
            }

            return Make(AbcExprKind.Assign, text, PrecAssign, target, value);
        }

        /// <summary>
        /// True when "target = operand + 1" is "target++". A property must come from the same receiver value (the
        /// compiler kept it in a temporary register). Two reads of the receiver are "obj.p = obj.p + 1".
        /// </summary>
        private static bool IsSameTarget(AbcExpr operand, AbcExpr target)
        {
            if (operand.Text != target.Text)
                return false;

            return target.Kind != AbcExprKind.Property || operand.Kind == AbcExprKind.Property && operand.Inner == target.Inner;
        }

        private static bool IsCompoundOperator(string op)
        {
            return op == "+" || op == "-" || op == "*" || op == "/" || op == "%" || op == "<<" || op == ">>" || op == ">>>" || op == "&" || op == "|" || op == "^";
        }

        public static string Arguments(IEnumerable<AbcExpr> args)
        {
            return "(" + string.Join(", ", args.Select(arg => Wrap(arg, PrecAssign))) + ")";
        }

        public static int BinaryPrecedence(string op)
        {
            switch (op)
            {
                case "||": return PrecOr;
                case "&&": return PrecAnd;
                case "|": return PrecBitOr;
                case "^": return PrecBitXor;
                case "&": return PrecBitAnd;
                case "==": case "!=": case "===": case "!==": return PrecEquality;
                case "<": case ">": case "<=": case ">=": case "is": case "as": case "in": case "instanceof": return PrecRelation;
                case "<<": case ">>": case ">>>": return PrecShift;
                case "+": case "-": return PrecAdd;
                default: return PrecMultiply;
            }
        }

        private static string AddType(string left, string right)
        {
            if (left == "String" || right == "String")
                return "String";

            bool IsNumber(string type) => type == "int" || type == "uint" || type == "Number";
            return IsNumber(left) && IsNumber(right) ? "Number" : null;
        }

        private static string BinaryType(string op)
        {
            switch (op)
            {
                case "==": case "!=": case "===": case "!==": case "<": case ">": case "<=": case ">=": case "is": case "in": case "instanceof":
                    return "Boolean";
                case "<<": case ">>": case "&": case "|": case "^":
                    return "int";
                case ">>>":
                    return "uint";
                case "-": case "*": case "/": case "%":
                    return "Number";
                default:
                    return null;
            }
        }
    }

    internal enum AbcStmtKind
    {
        Expr,
        Label,
        Goto,
        //Jumps to Target when Expr is true
        IfGoto,
        Switch,
        Return,
        Throw,
        TryStart,
        TryEnd,
        Catch
    }

    /// <summary>
    /// One statement of the flat statement list that the stack simulation builds. Labels, gotos and try markers
    /// are turned into AS3 blocks by the flow pass. Targets are instruction indices.
    /// </summary>
    internal class AbcStmt
    {
        public AbcStmtKind Kind;
        public AbcExpr Expr;
        public int Target = -1;
        //Switch: default first, then every case
        public List<int> Targets;
        public List<int> Exceptions;
        //initproperty: the multiname, to find field initializers in constructors and static init
        public int InitName = -1;
        //A for-in setup statement that the loop header prints
        public bool Hidden;
        public AbcExpr ForInObject;
        //Switch: the value of the last compiler temporary before it. A switch without cases has no compare that shows its value.
        public AbcExpr SwitchValue;
    }

    /// <summary>Decompiles one method body. The stack simulation builds a flat statement list, then the flow pass turns it into AS3 blocks.</summary>
    internal class AbcMethodDecompiler
    {
        private class Pending
        {
            public string Kind;
            public int End;
            public AbcExpr Left;
            //Ternary only
            public AbcExpr WhenTrue;
            public int JumpIndex = -1;
        }

        private readonly AbcDecompiler owner;
        private readonly Abc abc;
        private readonly AbcMethod method;
        private readonly AbcMethodBody body;
        private readonly string thisText;
        private readonly List<AbcInstruction> code;
        private readonly Dictionary<AbcInstruction, int> indexOf = new Dictionary<AbcInstruction, int>();
        private readonly HashSet<int> branchTargets = new HashSet<int>();
        private readonly Dictionary<int, List<int>> tryStarts = new Dictionary<int, List<int>>(), tryEnds = new Dictionary<int, List<int>>(), catches = new Dictionary<int, List<int>>();
        private readonly string[] registerNames;
        private readonly string[] registerTypes;
        private readonly int paramCount;
        private readonly Dictionary<int, AbcTrait> activationSlots = new Dictionary<int, AbcTrait>();
        private readonly HashSet<int> paramCopySlots = new HashSet<int>();
        private readonly HashSet<int> tempRegisters = new HashSet<int>();
        private readonly HashSet<int> usedRegisters = new HashSet<int>();
        //Reads of each register that are not dropped right away by a pop
        private int currentIndex;
        private AbcExpr lastTempValue;
        //Instructions after the current one that a pattern already used
        private int skipCount;
        private readonly List<AbcStmt> stmts = new List<AbcStmt>();

        private readonly List<AbcExpr> stack = new List<AbcExpr>();
        private readonly List<AbcExpr> scope = new List<AbcExpr>();
        private readonly List<Pending> pending = new List<Pending>();
        private readonly Dictionary<int, AbcExpr> specialRegisters = new Dictionary<int, AbcExpr>();

        public AbcMethodDecompiler(AbcDecompiler owner, int methodIndex, AbcMethodBody body, string thisText)
        {
            this.owner = owner;
            abc = owner.Abc;
            method = abc.Methods[methodIndex];
            this.body = body;
            this.thisText = thisText;
            code = AbcCode.Decode(body.Code);

            for (int i = 0; i < code.Count; i++)
                indexOf[code[i]] = i;

            foreach (AbcInstruction instruction in code)
            {
                foreach (AbcInstruction target in instruction.Targets)
                {
                    if (target != null)
                        branchTargets.Add(indexOf[target]);
                }
            }

            for (int i = 0; i < body.Exceptions.Count; i++)
            {
                AbcException exception = body.Exceptions[i];
                AddTo(tryStarts, IndexAtOffset(exception.From), i);
                AddTo(tryEnds, IndexAtOffset(exception.To), i);
                AddTo(catches, IndexAtOffset(exception.Target), i);
            }

            foreach (AbcTrait trait in body.Traits)
            {
                if (trait.Kind == AbcTraitKind.Slot || trait.Kind == AbcTraitKind.Const)
                    activationSlots[trait.SlotId] = trait;
            }

            //The compiler kills its temporary registers after use. for-in registers are killed too, but the loop needs their stores.
            tempRegisters.UnionWith(code.Where(instruction => instruction.Opcode.Name == "kill").Select(instruction => instruction.Operands[0]));
            tempRegisters.ExceptWith(code.Where(instruction => instruction.Opcode.Name == "hasnext2").SelectMany(instruction => instruction.Operands));

            paramCount = method.ParamTypes.Count;
            bool hasExtra = method.Flags.HasFlag(AbcMethodFlags.NeedRest) || method.Flags.HasFlag(AbcMethodFlags.NeedArguments);
            int registerCount = Math.Max(body.LocalCount, paramCount + 2);
            registerNames = new string[registerCount];
            registerTypes = new string[registerCount];
            FindParamCopies();

            for (int register = 1; register < registerCount; register++)
            {
                if (registerNames[register] != null)
                    continue;

                if (register <= paramCount)
                    registerNames[register] = method.Flags.HasFlag(AbcMethodFlags.HasParamNames) ? abc.Strings[method.ParamNames[register - 1]] : "param" + register;
                else if (register == paramCount + 1 && hasExtra)
                    registerNames[register] = method.Flags.HasFlag(AbcMethodFlags.NeedRest) ? "rest" : "arguments";
                else
                    registerNames[register] = "_loc" + register + "_";
            }

            for (int register = 1; register <= paramCount; register++)
                registerTypes[register] = owner.TypeName(method.ParamTypes[register - 1]);

            if (hasExtra)
                registerTypes[paramCount + 1] = method.Flags.HasFlag(AbcMethodFlags.NeedRest) ? "Array" : "Object";
        }

        private static void AddTo(Dictionary<int, List<int>> map, int key, int value)
        {
            if (!map.TryGetValue(key, out List<int> list))
                map[key] = list = new List<int>();

            list.Add(value);
        }

        private int IndexAtOffset(int offset)
        {
            if (offset >= body.Code.Length)
                return code.Count;

            int index = code.FindIndex(instruction => instruction.Offset == offset);

            if (index < 0)
                throw new NotSupportedException($"exception offset 0x{offset:X} is not an instruction start");

            return index;
        }

        private int TargetIndex(AbcInstruction instruction, int which = 0)
        {
            AbcInstruction target = instruction.Targets[which] ?? throw new NotSupportedException($"{instruction.Opcode.Name} at 0x{instruction.Offset:X} jumps into an instruction");
            return indexOf[target];
        }

        /// <summary>
        /// Methods with an activation copy each parameter into its slot ("getscopeobject, getlocal r, setslot s").
        /// The slot name is the parameter name. Debug instructions give register names too.
        /// </summary>
        private void FindParamCopies()
        {
            for (int i = 0; i + 2 < code.Count; i++)
            {
                if (code[i].Opcode.Name == "debug" && code[i].Operands[0] == 1)
                {
                    int register = code[i].Operands[2] + 1;

                    if (register < registerNames.Length)
                        registerNames[register] = abc.Strings[code[i].Operands[1]];
                }

                int paramRegister = LocalRegister(code[i + 1], "getlocal");

                if (code[i].Opcode.Name != "getscopeobject" || paramRegister < 1 || paramRegister > paramCount || code[i + 2].Opcode.Name != "setslot")
                    continue;

                int slot = code[i + 2].Operands[0];

                if (activationSlots.TryGetValue(slot, out AbcTrait trait))
                {
                    registerNames[paramRegister] = abc.Strings[abc.Multinames[trait.Name].Name];
                    paramCopySlots.Add(slot);
                }
            }
        }

        /// <summary>The register of getlocal/setlocal (also the 0 to 3 short forms), or -1.</summary>
        private static int LocalRegister(AbcInstruction instruction, string name)
        {
            string op = instruction.Opcode.Name;

            if (op == name)
                return instruction.Operands[0];

            if (op.Length == name.Length + 1 && op.StartsWith(name) && char.IsDigit(op[name.Length]))
                return op[name.Length] - '0';

            return -1;
        }

        #region Simulation
        private void Simulate()
        {
            bool dead = false;

            for (int i = 0; i <= code.Count; i++)
            {
                ResolvePending(i);

                if (tryEnds.TryGetValue(i, out List<int> ended))
                    stmts.Add(new AbcStmt() { Kind = AbcStmtKind.TryEnd, Exceptions = ended });

                if (i == code.Count)
                    break;

                if (catches.TryGetValue(i, out List<int> caught))
                {
                    stack.Clear();
                    scope.Clear();
                    stack.Add(AbcExpr.Make(AbcExprKind.Exception, "<exception>"));
                    stmts.Add(new AbcStmt() { Kind = AbcStmtKind.Catch, Exceptions = caught });
                    dead = false;
                }

                //A jump to the first instruction of a try lands before the try, so the label comes first
                if (branchTargets.Contains(i))
                {
                    dead = false;

                    if (stack.Count == 0 && pending.Count == 0 || caught != null)
                        stmts.Add(new AbcStmt() { Kind = AbcStmtKind.Label, Target = i });
                }

                if (tryStarts.TryGetValue(i, out List<int> started))
                {
                    stmts.Add(new AbcStmt() { Kind = AbcStmtKind.TryStart, Exceptions = started });
                    dead = false;
                }

                if (dead)
                    continue;

                dead = RunStep(ref i);
            }

            if (stack.Count != 0 || pending.Count != 0)
                throw new NotSupportedException($"{stack.Count} values left on the stack at the end");
        }


        /// <summary>Runs the instruction at <paramref name="index"/> and moves the index past the instructions a pattern used.</summary>
        private bool RunStep(ref int index)
        {
            currentIndex = index;
            bool dead = Step(index);
            index += skipCount;
            skipCount = 0;
            return dead;
        }

        private void ResolvePending(int index)
        {
            while (pending.Count > 0 && pending[pending.Count - 1].End == index)
            {
                Pending top = pending[pending.Count - 1];
                pending.RemoveAt(pending.Count - 1);

                if (top.Kind == "?:")
                {
                    if (top.JumpIndex >= 0)
                        throw new NotSupportedException($"ternary at {index} has no true value");

                    Push(AbcExpr.Ternary(top.Left, top.WhenTrue, Pop()));
                }
                else
                {
                    Push(AbcExpr.Binary(top.Kind, top.Left, Pop()));
                }
            }
        }

        private bool IsBoundary(int index)
        {
            return branchTargets.Contains(index) || tryStarts.ContainsKey(index) || tryEnds.ContainsKey(index) || catches.ContainsKey(index)
                || pending.Any(item => item.End == index);
        }

        private int NextReachable(int index)
        {
            int next = index + 1;

            while (next < code.Count && !IsBoundary(next))
                next++;

            return next;
        }

        private AbcExpr Pop()
        {
            if (stack.Count == 0)
                throw new NotSupportedException("stack underflow");

            AbcExpr top = stack[stack.Count - 1];
            stack.RemoveAt(stack.Count - 1);
            return top;
        }

        private void Push(AbcExpr expr) => stack.Add(expr);

        private AbcExpr Top => stack.Count > 0 ? stack[stack.Count - 1] : null;

        private List<AbcExpr> PopArgs(int count)
        {
            var args = new List<AbcExpr>();

            for (int i = 0; i < count; i++)
                args.Insert(0, Pop());

            return args;
        }

        private void AddStmt(AbcExpr expr, int initName = -1)
        {
            stmts.Add(new AbcStmt() { Kind = AbcStmtKind.Expr, Expr = expr, InitName = initName });
        }

        /// <summary>Runs one instruction. Returns true when the next instruction can only be reached by a jump.</summary>
        private bool Step(int index)
        {
            AbcInstruction ins = code[index];
            string op = ins.Opcode.Name;
            List<int> operands = ins.Operands;

            int register = LocalRegister(ins, "getlocal");

            if (register >= 0)
            {
                Push(GetLocal(register));
                return false;
            }

            register = LocalRegister(ins, "setlocal");

            if (register >= 0)
            {
                SetLocal(register, Pop());
                return false;
            }

            string binary = BinaryOperator(op);

            if (binary != null)
            {
                AbcExpr right = Pop();
                Push(AbcExpr.Binary(binary, Pop(), right));
                return false;
            }

            string convertType = ConvertType(op);

            if (convertType != null)
            {
                Push(AbcExpr.Convert(Pop(), convertType));
                return false;
            }

            switch (op)
            {
                case "nop":
                case "label":
                case "kill":
                case "debug":
                case "debugline":
                case "debugfile":
                case "bkpt":
                case "bkptline":
                case "timestamp":
                case "esc_xelem":
                case "esc_xattr":
                    return false;
                case "checkfilter":
                    FilterExpression(index);
                    return false;

                case "pushbyte":
                case "pushshort":
                    Push(IntConst(op == "pushshort" ? (short)operands[0] : operands[0]));
                    return false;
                case "pushint":
                    Push(IntConst(abc.Ints[operands[0]]));
                    return false;
                case "pushuint":
                    Push(AbcExpr.Const(abc.UInts[operands[0]], abc.UInts[operands[0]].ToString(CultureInfo.InvariantCulture), "uint"));
                    return false;
                case "pushdouble":
                    Push(AbcExpr.Const(abc.Doubles[operands[0]], AbcDecompiler.DoubleText(abc.Doubles[operands[0]]), "Number"));
                    return false;
                case "pushnan":
                    Push(AbcExpr.Const(double.NaN, "NaN", "Number"));
                    return false;
                case "pushstring":
                    Push(AbcExpr.Const(abc.Strings[operands[0]], AbcTextWriter.Quote(abc.Strings[operands[0]]), "String"));
                    return false;
                case "pushtrue":
                case "pushfalse":
                    Push(AbcExpr.Const(op == "pushtrue", op == "pushtrue" ? "true" : "false", "Boolean"));
                    return false;
                case "pushnull":
                    Push(AbcExpr.Const(null, "null", null));
                    return false;
                case "pushundefined":
                    Push(AbcExpr.Const(null, "undefined", "*"));
                    return false;
                case "pushnamespace":
                    //Flash CS writes this with an empty namespace as the start value of an untyped local (var x)
                    if (string.IsNullOrEmpty(abc.Strings[abc.Namespaces[operands[0]].Name]))
                        Push(AbcExpr.Const(null, "undefined", "*"));
                    else
                        Push(AbcExpr.Make(AbcExprKind.Other, owner.NamespaceText(operands[0])));
                    return false;

                case "pop":
                {
                    AbcExpr value = Pop();

                    //"getlocal temp, pop" only drops the copy of a value that was already used. A store that a temporary
                    //register kept as an expression still has to run.
                    if (value.Kind == AbcExprKind.Assign || !specialRegisters.Values.Contains(value))
                        AddStmt(value);
                    return false;
                }
                case "dup":
                    Push(Top ?? throw new NotSupportedException("dup on an empty stack"));
                    return false;
                case "swap":
                {
                    AbcExpr a = Pop(), b = Pop();
                    Push(a);
                    Push(b);
                    return false;
                }

                case "pushwith":
                    throw new NotSupportedException("with statement");
                case "pushscope":
                    scope.Add(Pop());
                    return false;
                case "popscope":
                    if (scope.Count > 0)
                        scope.RemoveAt(scope.Count - 1);
                    return false;
                case "getscopeobject":
                    if (operands[0] >= scope.Count)
                        throw new NotSupportedException($"getscopeobject {operands[0]} with {scope.Count} scopes");

                    Push(scope[operands[0]]);
                    return false;
                case "getglobalscope":
                case "getouterscope":
                    Push(AbcExpr.Make(AbcExprKind.Global, "this"));
                    return false;
                case "newactivation":
                    Push(AbcExpr.Make(AbcExprKind.Activation, "<activation>"));
                    return false;
                case "newcatch":
                    Push(new AbcExpr() { Kind = AbcExprKind.CatchScope, Text = "<catch>", Value = operands[0] });
                    return false;

                case "getslot":
                    Push(GetSlot(Pop(), operands[0]));
                    return false;
                case "setslot":
                {
                    AbcExpr value = Pop();
                    SetSlot(Pop(), operands[0], value);
                    return false;
                }

                case "inclocal":
                case "inclocal_i":
                case "declocal":
                case "declocal_i":
                {
                    AbcExpr local = GetLocal(operands[0]);
                    AddStmt(AbcExpr.Make(AbcExprKind.Assign, local.Text + (op.StartsWith("inc") ? "++" : "--"), AbcExpr.PrecPostfix, local));
                    return false;
                }
                case "increment":
                case "increment_i":
                case "decrement":
                case "decrement_i":
                {
                    AbcExpr operand = Pop();
                    bool up = op.StartsWith("inc");
                    var expr = AbcExpr.Make(up ? AbcExprKind.Increment : AbcExprKind.Decrement,
                        AbcExpr.Wrap(operand, AbcExpr.PrecAdd) + (up ? " + 1" : " - 1"), AbcExpr.PrecAdd, operand);
                    expr.Type = op.EndsWith("_i") ? "int" : "Number";
                    Push(expr);
                    return false;
                }
                case "negate":
                case "negate_i":
                    Push(AbcExpr.Unary("-", Pop()));
                    return false;
                case "not":
                    Push(AbcExpr.Not(Pop()));
                    return false;
                case "bitnot":
                    Push(AbcExpr.Unary("~", Pop()));
                    return false;
                case "typeof":
                {
                    AbcExpr expr = AbcExpr.Unary("typeof", Pop());
                    expr.Type = "String";
                    Push(expr);
                    return false;
                }
                case "coerce":
                    Push(AbcExpr.Convert(Pop(), owner.TypeName(operands[0])));
                    return false;
                case "istype":
                case "astype":
                {
                    var type = AbcExpr.Make(AbcExprKind.Other, owner.TypeName(operands[0]));
                    Push(AbcExpr.Binary(op == "istype" ? "is" : "as", Pop(), type));
                    return false;
                }

                case "getlex":
                    Push(Property(AbcExpr.Make(AbcExprKind.Global, "this"), operands[0], null));
                    return false;
                case "findpropstrict":
                case "findproperty":
                case "finddef":
                    PopRuntimeName(operands[0]);
                    Push(new AbcExpr() { Kind = AbcExprKind.FindProperty, Text = owner.PropertyName(operands[0]) });
                    return false;
                case "getproperty":
                {
                    AbcExpr name = PopRuntimeName(operands[0]);
                    Push(Property(Pop(), operands[0], name));
                    return false;
                }
                case "setproperty":
                case "initproperty":
                {
                    AbcExpr value = Pop();
                    AbcExpr name = PopRuntimeName(operands[0]);
                    AbcExpr target = Property(Pop(), operands[0], name);
                    Assign(target, value, op == "initproperty" ? operands[0] : -1);
                    return false;
                }
                case "deleteproperty":
                {
                    AbcExpr name = PopRuntimeName(operands[0]);
                    AbcExpr expr = AbcExpr.Make(AbcExprKind.Other, "delete " + Property(Pop(), operands[0], name).Text, AbcExpr.PrecUnary);
                    expr.Type = "Boolean";
                    Push(expr);
                    return false;
                }
                case "getdescendants":
                {
                    AbcExpr name = PopRuntimeName(operands[0]);
                    Push(AbcExpr.Make(AbcExprKind.Other, AbcExpr.Wrap(Pop(), AbcExpr.PrecMember) + ".." + (name != null ? "[" + name.Text + "]" : owner.PropertyName(operands[0])), AbcExpr.PrecMember));
                    return false;
                }
                case "getsuper":
                {
                    AbcExpr name = PopRuntimeName(operands[0]);
                    Pop();
                    Push(AbcExpr.Make(AbcExprKind.Property, "super" + PropertySuffix(operands[0], name), AbcExpr.PrecMember));
                    return false;
                }
                case "setsuper":
                {
                    AbcExpr value = Pop();
                    AbcExpr name = PopRuntimeName(operands[0]);
                    Pop();
                    AddStmt(AbcExpr.Assign(AbcExpr.Make(AbcExprKind.Property, "super" + PropertySuffix(operands[0], name), AbcExpr.PrecMember), value));
                    return false;
                }

                case "callproperty":
                case "callproplex":
                case "callpropvoid":
                case "callsuper":
                case "callsupervoid":
                case "constructprop":
                {
                    List<AbcExpr> args = PopArgs(operands[1]);
                    AbcExpr name = PopRuntimeName(operands[0]);
                    AbcExpr receiver = Pop();
                    bool super = op.StartsWith("callsuper");
                    string callee = super ? "super" + PropertySuffix(operands[0], name) : Property(receiver, operands[0], name).Text;
                    bool construct = op == "constructprop";
                    var call = AbcExpr.Make(AbcExprKind.Call, (construct ? "new " : "") + callee + AbcExpr.Arguments(args), AbcExpr.PrecMember);
                    call.Type = construct ? owner.PropertyName(operands[0]) : CallType(receiver, operands[0]);

                    if (op.EndsWith("void"))
                        AddStmt(call);
                    else
                        Push(call);
                    return false;
                }
                case "call":
                {
                    List<AbcExpr> args = PopArgs(operands[0]);
                    Pop();
                    Push(AbcExpr.Make(AbcExprKind.Call, AbcExpr.Wrap(Pop(), AbcExpr.PrecMember) + AbcExpr.Arguments(args), AbcExpr.PrecMember));
                    return false;
                }
                case "construct":
                {
                    List<AbcExpr> args = PopArgs(operands[0]);
                    AbcExpr callee = Pop();
                    string calleeText = callee.Kind == AbcExprKind.Call ? "(" + callee.Text + ")" : AbcExpr.Wrap(callee, AbcExpr.PrecMember);
                    Push(AbcExpr.Make(AbcExprKind.Call, "new " + calleeText + AbcExpr.Arguments(args), AbcExpr.PrecMember));
                    return false;
                }
                case "constructsuper":
                {
                    List<AbcExpr> args = PopArgs(operands[0]);
                    Pop();
                    AddStmt(AbcExpr.Make(AbcExprKind.Call, "super" + AbcExpr.Arguments(args), AbcExpr.PrecMember));
                    return false;
                }
                case "applytype":
                {
                    List<AbcExpr> args = PopArgs(operands[0]);
                    AbcExpr generic = Pop();
                    Push(AbcExpr.Make(AbcExprKind.Other, generic.Text + ".<" + string.Join(", ", args.Select(arg => arg.Text)) + ">"));
                    return false;
                }
                case "newfunction":
                {
                    var function = AbcExpr.Make(AbcExprKind.Other, owner.FunctionExpression(operands[0]), AbcExpr.PrecPrimary);
                    function.Type = "Function";
                    Push(function);
                    return false;
                }
                case "newarray":
                {
                    var array = AbcExpr.Make(AbcExprKind.Other, "[" + string.Join(", ", PopArgs(operands[0]).Select(arg => AbcExpr.Wrap(arg, AbcExpr.PrecAssign))) + "]");
                    array.Type = "Array";
                    Push(array);
                    return false;
                }
                case "newobject":
                {
                    List<AbcExpr> items = PopArgs(operands[0] * 2);
                    var pairs = new List<string>();

                    for (int i = 0; i < items.Count; i += 2)
                        pairs.Add(ObjectKey(items[i]) + ":" + AbcExpr.Wrap(items[i + 1], AbcExpr.PrecAssign));

                    var obj = AbcExpr.Make(AbcExprKind.Other, "{" + string.Join(", ", pairs) + "}");
                    obj.Type = "Object";
                    Push(obj);
                    return false;
                }
                case "newclass":
                    Pop();
                    Push(AbcExpr.Make(AbcExprKind.Other, "<class>"));
                    return false;

                case "hasnext2":
                    Push(new AbcExpr() { Kind = AbcExprKind.HasNext2, Text = "<hasnext2>", Register = operands[0], Value = operands[1] });
                    return false;
                case "nextname":
                case "nextvalue":
                {
                    AbcExpr position = Pop();
                    AbcExpr obj = Pop();
                    Push(AbcExpr.Make(op == "nextname" ? AbcExprKind.NextName : AbcExprKind.NextValue, "<" + op + ">", AbcExpr.PrecPrimary, obj, position));
                    return false;
                }

                case "returnvoid":
                    stmts.Add(new AbcStmt() { Kind = AbcStmtKind.Return });
                    return true;
                case "returnvalue":
                    stmts.Add(new AbcStmt() { Kind = AbcStmtKind.Return, Expr = Pop() });
                    return true;
                case "throw":
                    stmts.Add(new AbcStmt() { Kind = AbcStmtKind.Throw, Expr = Pop() });
                    return true;
                case "lookupswitch":
                    stmts.Add(new AbcStmt() { Kind = AbcStmtKind.Switch, Expr = Pop(), Targets = ins.Targets.Select((target, i) => TargetIndex(ins, i)).ToList(), SwitchValue = lastTempValue });
                    return true;
                case "jump":
                    return Jump(index);
            }

            if (ins.Opcode.Operands.Contains(AbcOperand.S24))
            {
                ConditionalJump(index);
                return false;
            }

            throw new NotSupportedException($"{op} at 0x{ins.Offset:X}");
        }

        private static string BinaryOperator(string op)
        {
            switch (op)
            {
                case "add": case "add_i": return "+";
                case "subtract": case "subtract_i": return "-";
                case "multiply": case "multiply_i": return "*";
                case "divide": return "/";
                case "modulo": return "%";
                case "lshift": return "<<";
                case "rshift": return ">>";
                case "urshift": return ">>>";
                case "bitand": return "&";
                case "bitor": return "|";
                case "bitxor": return "^";
                case "equals": return "==";
                case "strictequals": return "===";
                case "lessthan": return "<";
                case "lessequals": return "<=";
                case "greaterthan": return ">";
                case "greaterequals": return ">=";
                case "instanceof": return "instanceof";
                case "istypelate": return "is";
                case "astypelate": return "as";
                case "in": return "in";
                default: return null;
            }
        }

        private string ConvertType(string op)
        {
            switch (op)
            {
                case "convert_i": case "coerce_i": return "int";
                case "convert_u": case "coerce_u": return "uint";
                case "convert_d": case "coerce_d": return "Number";
                case "convert_b": case "coerce_b": return "Boolean";
                case "convert_s": case "coerce_s": return "String";
                case "convert_o": case "coerce_o": return "Object";
                case "coerce_a": return "*";
                default: return null;
            }
        }

        private AbcExpr IntConst(int value) => AbcExpr.Const(value, value.ToString(CultureInfo.InvariantCulture), "int");

        private string ObjectKey(AbcExpr key)
        {
            if (key.Value is string text && text.Length > 0 && (char.IsLetter(text[0]) || text[0] == '_') && text.All(c => char.IsLetterOrDigit(c) || c == '_'))
                return text;

            return key.Text;
        }
        #endregion

        #region Locals, slots and properties
        private AbcExpr GetLocal(int register)
        {
            if (specialRegisters.TryGetValue(register, out AbcExpr special))
                return special;

            if (register == 0)
                return AbcExpr.Make(AbcExprKind.This, thisText);

            if (register >= registerNames.Length)
                throw new NotSupportedException($"register {register} is past the local count");

            usedRegisters.Add(register);
            return new AbcExpr() { Kind = AbcExprKind.Local, Text = registerNames[register], Register = register, Type = registerTypes[register] };
        }

        private void SetLocal(int register, AbcExpr value)
        {
            AbcExprKind kind = value.Root.Kind;

            if (kind == AbcExprKind.Activation || kind == AbcExprKind.CatchScope)
            {
                specialRegisters[register] = value.Root;
                return;
            }

            //A compiler temporary only names a value for a moment ("obj[k]++", switch), so its value is used in its place.
            //A call result that is read more than once stays a local, so the call is not made twice.
            if (tempRegisters.Contains(register) && (value.Root.Kind != AbcExprKind.Call || TempReads(register) <= 1))
            {
                specialRegisters[register] = value;
                lastTempValue = value;
                return;
            }

            specialRegisters.Remove(register);
            Assign(GetLocal(register), value, -1);
        }

        private AbcExpr GetSlot(AbcExpr obj, int slot)
        {
            if (obj.Kind == AbcExprKind.Activation)
                return SlotVariable(slot);

            if (obj.Kind == AbcExprKind.CatchScope)
                return AbcExpr.Make(AbcExprKind.Other, CatchName((int)obj.Value));

            throw new NotSupportedException($"getslot {slot} on {obj.Text}");
        }

        private void SetSlot(AbcExpr obj, int slot, AbcExpr value)
        {
            if (obj.Kind == AbcExprKind.Activation)
            {
                if (paramCopySlots.Contains(slot) && value.Kind == AbcExprKind.Local && value.Register >= 1 && value.Register <= paramCount)
                    return;

                Assign(SlotVariable(slot), value, -1);
                return;
            }

            if (obj.Kind == AbcExprKind.CatchScope)
            {
                if (value.Kind != AbcExprKind.Exception)
                    Assign(AbcExpr.Make(AbcExprKind.Other, CatchName((int)obj.Value)), value, -1);
                return;
            }

            throw new NotSupportedException($"setslot {slot} on {obj.Text}");
        }

        private AbcExpr SlotVariable(int slot)
        {
            if (!activationSlots.TryGetValue(slot, out AbcTrait trait))
                throw new NotSupportedException($"activation has no slot {slot}");

            return new AbcExpr()
            {
                Kind = AbcExprKind.Local,
                Text = abc.Strings[abc.Multinames[trait.Name].Name],
                Value = slot,
                Type = owner.TypeName(trait.TypeName)
            };
        }

        private string CatchName(int exception)
        {
            int name = body.Exceptions[exception].VarName;
            return name == 0 ? "e" : owner.PropertyName(name);
        }

        /// <summary>
        /// Stores a value. When the same value is still on the stack (it was copied by dup), the store is part of an
        /// expression: "a = b = c", "(x = f())", "i++" and "++i".
        /// </summary>
        private void Assign(AbcExpr target, AbcExpr value, int initName)
        {
            AbcExpr top = Top;
            AbcExpr root = value.Root;

            //"var x = f()" followed by "if (x)" or "x * x": Flash CS writes "dup, setlocal x" for the store and the reads.
            //The store can be its own statement when the other values on the stack are only copies or plain values.
            if (top != null && top.Root == root && pending.Count == 0 && target.Kind == AbcExprKind.Local && target.Register > 0
                && stack.All(item => item.Root == root || IsPlainValue(item, target.Register)))
            {
                AddStmt(AbcExpr.Assign(target, value), initName);

                for (int i = 0; i < stack.Count; i++)
                {
                    if (stack[i].Root == root)
                        stack[i] = GetLocal(target.Register);
                }

                return;
            }

            if (top != null && top.Root == root)
            {
                stack[stack.Count - 1] = (root.Kind == AbcExprKind.Increment || root.Kind == AbcExprKind.Decrement) && root.Args[0].Text == target.Text
                    ? AbcExpr.Make(AbcExprKind.Assign, (root.Kind == AbcExprKind.Increment ? "++" : "--") + target.Text, AbcExpr.PrecUnary, target, value)
                    : AbcExpr.Assign(target, value);
                return;
            }

            if (top != null && (root.Kind == AbcExprKind.Increment || root.Kind == AbcExprKind.Decrement) && root.Args[0].Root == top.Root && root.Args[0].Text == target.Text)
            {
                stack[stack.Count - 1] = AbcExpr.Make(AbcExprKind.Assign, target.Text + (root.Kind == AbcExprKind.Increment ? "++" : "--"), AbcExpr.PrecPostfix, target, value);
                return;
            }

            //Flash CS can store one value twice in the same local through a temporary register ("x = t = f(), x = t").
            //The second store changes nothing.
            AbcStmt last = stmts.Count > 0 ? stmts[stmts.Count - 1] : null;

            if (last?.Kind == AbcStmtKind.Expr && last.Expr.Kind == AbcExprKind.Assign && last.Expr.Args.Count == 2
                && last.Expr.Args[0].Text == target.Text && last.Expr.Args[1].Root == root)
                return;

            //"return a[k] = v", "x = y = v" and "(x /= y) >= 1": the value of the store is read again from a temporary
            //register, so the store is an expression. The temporary register now holds that expression.
            int temp = specialRegisters.FirstOrDefault(pair => pair.Value.Root == root && tempRegisters.Contains(pair.Key)).Key;

            if (temp > 0 && TempReads(temp) > 0)
            {
                specialRegisters[temp] = AbcExpr.Assign(target, value);
                return;
            }

            AddStmt(AbcExpr.Assign(target, value), initName);
        }

        /// <summary>
        /// The E4X filter "list.(predicate)". The compiler writes it as a loop: "checkfilter, setlocal list, new XMLList,
        /// setlocal result, jump test, body: nextvalue, pushwith, predicate, iffalse, store item, test: hasnext2, iftrue body".
        /// The whole loop becomes one expression in the result register, and the simulation goes on at "getlocal result".
        /// </summary>
        private void FilterExpression(int index)
        {
            AbcExpr list = Pop();
            int jump = code.FindIndex(index, instruction => instruction.Opcode.Name == "jump");
            int with = jump < 0 ? -1 : code.FindIndex(jump, instruction => instruction.Opcode.Name == "pushwith");
            int branch = with < 0 ? -1 : code.FindIndex(with, instruction => instruction.Opcode.Name == "iffalse" || instruction.Opcode.Name == "iftrue");
            int result = jump > 0 ? LocalRegister(code[jump - 1], "setlocal") : -1;

            if (branch < 0 || result < 0)
                throw new NotSupportedException("E4X filter with an unknown layout");

            int test = TargetIndex(code[jump]);
            int resume = code.FindIndex(test, instruction => LocalRegister(instruction, "getlocal") == result);

            if (resume < 0)
                throw new NotSupportedException("E4X filter result is never read");

            //The loop position register is set to 0 before the filter. That store belongs to the filter, not to the source.
            int hasNext = code.FindIndex(test, instruction => instruction.Opcode.Name == "hasnext2");
            int position = hasNext < 0 ? -1 : code[hasNext].Operands[1];
            int positionStore = stmts.FindLastIndex(stmt => stmt.Kind == AbcStmtKind.Expr && stmt.Expr.Kind == AbcExprKind.Assign
                && stmt.Expr.Args.Count == 2 && stmt.Expr.Args[0].Register == position);

            if (positionStore >= 0)
                stmts.RemoveAt(positionStore);

            var savedStack = new List<AbcExpr>(stack);
            var savedScope = new List<AbcExpr>(scope);
            stack.Clear();

            for (int i = with + 1; i < branch; i++)
            {
                ResolvePending(i);
                RunStep(ref i);
            }

            AbcExpr condition = Pop();
            AbcExpr predicate = code[branch].Opcode.Name == "iffalse" ? condition : AbcExpr.Not(condition);
            stack.Clear();
            stack.AddRange(savedStack);
            scope.Clear();
            scope.AddRange(savedScope);

            specialRegisters[result] = new AbcExpr() { Kind = AbcExprKind.Other, Text = AbcExpr.Wrap(list, AbcExpr.PrecMember) + ".(" + predicate.Text + ")", Precedence = AbcExpr.PrecMember, Type = "XMLList" };
            skipCount = resume - index - 1;
        }

        /// <summary>
        /// Reads of a temporary register after the current store, up to its kill or next store. A read that a pop
        /// drops at once does not count.
        /// </summary>
        private int TempReads(int register)
        {
            int reads = 0;

            for (int i = currentIndex + 1; i < code.Count; i++)
            {
                AbcInstruction instruction = code[i];

                if (instruction.Opcode.Name == "kill" && instruction.Operands[0] == register || LocalRegister(instruction, "setlocal") == register)
                    break;

                int next = i + 1;

                while (next < code.Count && code[next].Opcode.Name == "kill")
                    next++;

                if (LocalRegister(instruction, "getlocal") == register && (next >= code.Count || code[next].Opcode.Name != "pop"))
                    reads++;
            }

            return reads;
        }

        /// <summary>A value that does not change when a store to <paramref name="register"/> runs before it.</summary>
        private static bool IsPlainValue(AbcExpr expr, int register)
        {
            AbcExpr root = expr.Root;
            return root.Kind == AbcExprKind.Const || root.Kind == AbcExprKind.This || root.Kind == AbcExprKind.Local && root.Register != register;
        }

        /// <summary>Pops the runtime name parts of a multiname (MultinameL and RTQName kinds). Returns the name expression or null.</summary>
        private AbcExpr PopRuntimeName(int multiname)
        {
            switch (abc.Multinames[multiname].Kind)
            {
                case AbcMultinameKind.MultinameL:
                case AbcMultinameKind.MultinameLA:
                    return Pop();
                case AbcMultinameKind.RTQNameL:
                case AbcMultinameKind.RTQNameLA:
                {
                    AbcExpr name = Pop();
                    return QualifiedName(Pop(), "[" + name.Text + "]", multiname);
                }
                case AbcMultinameKind.RTQName:
                case AbcMultinameKind.RTQNameA:
                    return QualifiedName(Pop(), abc.Strings[abc.Multinames[multiname].Name], multiname);
                default:
                    return null;
            }
        }

        /// <summary>"ns::name" with a namespace from the stack. <see cref="Property"/> prints it after a dot, not in brackets.</summary>
        private AbcExpr QualifiedName(AbcExpr ns, string name, int multiname)
        {
            AbcMultinameKind kind = abc.Multinames[multiname].Kind;
            string attribute = kind == AbcMultinameKind.RTQNameA || kind == AbcMultinameKind.RTQNameLA ? "@" : "";
            return new AbcExpr() { Kind = AbcExprKind.QualifiedName, Text = attribute + AbcExpr.Wrap(ns, AbcExpr.PrecMember) + "::" + name };
        }

        private string PropertySuffix(int multiname, AbcExpr runtimeName)
        {
            if (runtimeName == null)
                return "." + owner.PropertyName(multiname);

            return runtimeName.Kind == AbcExprKind.QualifiedName ? "." + runtimeName.Text : "[" + runtimeName.Text + "]";
        }

        private AbcExpr Property(AbcExpr obj, int multiname, AbcExpr runtimeName)
        {
            bool qualified = runtimeName?.Kind == AbcExprKind.QualifiedName;
            bool bare = (runtimeName == null || qualified) && (obj.Kind == AbcExprKind.FindProperty || obj.Kind == AbcExprKind.Global);
            string text = bare ? (qualified ? runtimeName.Text : owner.PropertyName(multiname)) : AbcExpr.Wrap(obj, AbcExpr.PrecMember) + PropertySuffix(multiname, runtimeName);
            var expr = new AbcExpr() { Kind = AbcExprKind.Property, Text = text, Precedence = AbcExpr.PrecMember, Inner = obj };

            if (obj.Kind == AbcExprKind.This || bare)
                expr.Type = owner.MemberType(multiname, false);

            return expr;
        }

        private string CallType(AbcExpr receiver, int multiname)
        {
            //Every Math function returns a Number
            if (receiver.Kind == AbcExprKind.Property && receiver.Text == "Math")
                return "Number";

            if (receiver.Kind != AbcExprKind.This && receiver.Kind != AbcExprKind.FindProperty && receiver.Kind != AbcExprKind.Global)
                return null;

            string name = owner.PropertyName(multiname);

            if (name == "int" || name == "uint" || name == "Number" || name == "Boolean" || name == "String")
                return name;

            return owner.MemberType(multiname, true);
        }
        #endregion

        #region Branches
        private AbcExpr JumpCondition(string op)
        {
            if (op == "iftrue")
                return Pop();

            if (op == "iffalse")
                return AbcExpr.Not(Pop());

            AbcExpr right = Pop();
            AbcExpr left = Pop();

            switch (op)
            {
                case "ifeq": return AbcExpr.Binary("==", left, right);
                case "ifne": return AbcExpr.Binary("!=", left, right);
                case "ifstricteq": return AbcExpr.Binary("===", left, right);
                case "ifstrictne": return AbcExpr.Binary("!==", left, right);
                case "iflt": return AbcExpr.Binary("<", left, right);
                case "ifle": return AbcExpr.Binary("<=", left, right);
                case "ifgt": return AbcExpr.Binary(">", left, right);
                case "ifge": return AbcExpr.Binary(">=", left, right);
                case "ifnlt": return AbcExpr.Not(AbcExpr.Binary("<", left, right));
                case "ifnle": return AbcExpr.Not(AbcExpr.Binary("<=", left, right));
                case "ifngt": return AbcExpr.Not(AbcExpr.Binary(">", left, right));
                case "ifnge": return AbcExpr.Not(AbcExpr.Binary(">=", left, right));
                default: throw new NotSupportedException(op);
            }
        }

        private void ConditionalJump(int index)
        {
            AbcInstruction ins = code[index];
            string op = ins.Opcode.Name;
            AbcExpr operand = op == "iftrue" || op == "iffalse" ? Top : null;
            AbcExpr condition = JumpCondition(op);
            int target = TargetIndex(ins);

            //a && b is "a, dup, iffalse L, pop, b, L:"
            if (operand != null && Top != null && Top.Root == operand.Root && index + 1 < code.Count && code[index + 1].Opcode.Name == "pop")
            {
                pending.Add(new Pending() { Kind = op == "iftrue" ? "||" : "&&", End = target, Left = Pop() });
                skipCount = 1;
                return;
            }

            var (jumpIndex, end) = FindTernaryEnd(index, target, stack.Count);

            if (end >= 0)
            {
                pending.Add(new Pending() { Kind = "?:", End = end, Left = AbcExpr.Negate(condition), JumpIndex = jumpIndex });
                return;
            }

            if (stack.Count != 0)
                throw new NotSupportedException($"{op} at 0x{ins.Offset:X} with {stack.Count} values on the stack");

            stmts.Add(new AbcStmt() { Kind = AbcStmtKind.IfGoto, Expr = condition, Target = target });
        }

        /// <summary>
        /// A branch starts "c ? a : b" when the code up to the else target leaves one more value on the stack and
        /// ends with a jump over the else part. Forward jumps inside the true part are followed (nested ternaries).
        /// </summary>
        private (int JumpIndex, int End) FindTernaryEnd(int branchIndex, int elseIndex, int baseDepth)
        {
            int depth = baseDepth;
            int position = branchIndex + 1;

            while (position < elseIndex)
            {
                AbcInstruction ins = code[position];
                string op = ins.Opcode.Name;

                if (op == "jump")
                {
                    int target = ins.Targets[0] != null ? indexOf[ins.Targets[0]] : -1;

                    if (target > position && target < elseIndex)
                    {
                        position = target;
                        continue;
                    }

                    bool lastBeforeElse = Enumerable.Range(position + 1, elseIndex - position - 1).All(between => !IsBoundary(between));
                    return depth == baseDepth + 1 && target >= elseIndex && lastBeforeElse ? (position, target) : (-1, -1);
                }

                if (op == "returnvoid" || op == "returnvalue" || op == "throw" || op == "lookupswitch")
                    return (-1, -1);

                var (pops, pushes) = AbcDecompiler.StackEffect(abc, ins);
                depth += pushes - pops;

                if (depth < baseDepth)
                    return (-1, -1);

                position++;
            }

            return (-1, -1);
        }

        private bool Jump(int index)
        {
            AbcInstruction ins = code[index];
            Pending ternary = pending.LastOrDefault(item => item.JumpIndex == index);

            if (ternary != null)
            {
                ternary.WhenTrue = Pop();
                ternary.JumpIndex = -1;
                return true;
            }

            int target = TargetIndex(ins);

            //Inside an expression (switch case index chains) a jump to the next instruction does nothing
            if (pending.Count > 0 && target == NextReachable(index))
                return true;

            if (stack.Count != 0)
                throw new NotSupportedException($"jump at 0x{ins.Offset:X} with {stack.Count} values on the stack");

            stmts.Add(new AbcStmt() { Kind = AbcStmtKind.Goto, Target = target });
            return true;
        }
        #endregion

        private const string Indent = AbcDecompiler.Indent;

        private class Context
        {
            public int Break = -1;
            public int Continue = -1;
        }

        private readonly Dictionary<int, int> labelPositions = new Dictionary<int, int>();
        private readonly HashSet<string> declared = new HashSet<string>();
        private int[] loopEnds;
        private int finalReturn = -1;
        private bool atStart;

        /// <summary>Builds the flat statement list. The caller can hide statements (field initializers) before <see cref="Emit"/>.</summary>
        public List<AbcStmt> Build()
        {
            Simulate();

            for (int position = 0; position < stmts.Count; position++)
            {
                if (stmts[position].Kind == AbcStmtKind.Label)
                    labelPositions[stmts[position].Target] = position;
            }

            FindForInSetups();
            InferRegisterTypes();
            return stmts;
        }

        public List<string> Emit()
        {
            loopEnds = Enumerable.Repeat(-1, stmts.Count).ToArray();

            for (int position = 0; position < stmts.Count; position++)
            {
                AbcStmt stmt = stmts[position];

                if ((stmt.Kind == AbcStmtKind.Goto || stmt.Kind == AbcStmtKind.IfGoto) && Position(stmt.Target) < position)
                    loopEnds[Position(stmt.Target)] = position;
            }

            int last = stmts.FindLastIndex(stmt => stmt.Kind != AbcStmtKind.Label && stmt.Kind != AbcStmtKind.TryEnd);

            if (last >= 0 && stmts[last].Kind == AbcStmtKind.Return && stmts[last].Expr == null)
                finalReturn = last;

            for (int register = 1; register <= paramCount; register++)
                declared.Add(registerNames[register]);

            if (paramCount + 1 < registerNames.Length && registerNames[paramCount + 1] != null && !registerNames[paramCount + 1].StartsWith("_loc"))
                declared.Add(registerNames[paramCount + 1]);

            atStart = true;
            List<string> lines = EmitRange(0, stmts.Count, new Context());

            //A local that is only stored inside an expression has no statement to declare it. A declaration at the
            //start makes the source compile (it adds a store of the default value).
            string text = string.Join("\n", lines);
            HashSet<string> names = IdentifiersIn(text);
            var undeclared = usedRegisters.Where(register => !declared.Contains(registerNames[register]) && names.Contains(registerNames[register]))
                .OrderBy(register => register).ToList();
            lines.InsertRange(0, undeclared.Select(register => "var " + registerNames[register] + ":" + (registerTypes[register] ?? "*") + ";"));
            return lines;
        }

        public string RegisterName(int register) => registerNames[register];

        /// <summary>True when the text names "this", a parameter or a local of this method.</summary>
        public bool UsesMethodNames(string text)
        {
            HashSet<string> names = IdentifiersIn(text);
            return registerNames.Skip(1).Append(thisText).Any(name => name != null && names.Contains(name));
        }

        /// <summary>The names in the text that are not a member after a dot.</summary>
        private static HashSet<string> IdentifiersIn(string text)
        {
            return new HashSet<string>(Regex.Matches(text, @"(?<![\w.$])[\w$]+").Cast<Match>().Select(match => match.Value));
        }

        private string LocalType(AbcExpr local) => local.Register > 0 ? registerTypes[local.Register] ?? "*" : local.Type;

        private int Position(int target)
        {
            if (!labelPositions.TryGetValue(target, out int position))
                throw new NotSupportedException($"jump to instruction {target} inside an expression");

            return position;
        }

        #region Prepare
        /// <summary>for-in loops start with "index = 0", "object = expr" and "goto test". The loop header prints them, so they are hidden.</summary>
        private void FindForInSetups()
        {
            for (int position = 2; position < stmts.Count; position++)
            {
                if (stmts[position].Kind != AbcStmtKind.Goto)
                    continue;

                int test = labelPositions.TryGetValue(stmts[position].Target, out int labelPosition) ? labelPosition : -1;

                if (test < 0 || test + 1 >= stmts.Count || stmts[test + 1].Kind != AbcStmtKind.IfGoto || stmts[test + 1].Expr.Kind != AbcExprKind.HasNext2)
                    continue;

                AbcExpr hasNext = stmts[test + 1].Expr;
                AbcExpr objectSet = AssignedValue(stmts[position - 1], hasNext.Register);
                AbcExpr indexSet = AssignedValue(stmts[position - 2], (int)hasNext.Value);

                if (objectSet == null || indexSet == null)
                    continue;

                stmts[position - 1].Hidden = true;
                stmts[position - 2].Hidden = true;
                stmts[position].ForInObject = objectSet;
            }
        }

        /// <summary>The value of "register = value", or null when the statement is something else.</summary>
        private static AbcExpr AssignedValue(AbcStmt stmt, int register)
        {
            if (stmt.Kind != AbcStmtKind.Expr || stmt.Expr.Kind != AbcExprKind.Assign || stmt.Expr.Args.Count < 2)
                return null;

            AbcExpr target = stmt.Expr.Args[0];
            return target.Kind == AbcExprKind.Local && target.Register == register ? stmt.Expr.Args[1] : null;
        }

        /// <summary>A local's type is the type of the first value stored in it. The compiler adds a conversion when the types differ.</summary>
        private void InferRegisterTypes()
        {
            foreach (AbcStmt stmt in stmts)
            {
                if (stmt.Kind != AbcStmtKind.Expr || stmt.Expr.Kind != AbcExprKind.Assign || stmt.Expr.Args.Count < 2)
                    continue;

                AbcExpr target = stmt.Expr.Args[0];

                if (target.Kind == AbcExprKind.Local && target.Register > 0 && registerTypes[target.Register] == null)
                    registerTypes[target.Register] = ValueType(stmt.Expr.Args[1]);
            }
        }

        private string ValueType(AbcExpr value)
        {
            if (value.Type != null)
                return value.Type;

            if (value.Kind == AbcExprKind.Local && value.Register > 0)
                return registerTypes[value.Register] ?? "*";

            if (value.Kind == AbcExprKind.Const && value.Text == "null")
                return "Object";

            return "*";
        }

        private static bool IsDefaultValue(AbcExpr value, string type)
        {
            AbcExpr root = value.Root;

            switch (type)
            {
                case "int":
                case "uint":
                    return root.Kind == AbcExprKind.Const && root.Value is int number && number == 0 && value.Type == type;
                case "Number":
                    return root.Kind == AbcExprKind.Const && root.Text == "NaN";
                case "Boolean":
                    return root.Kind == AbcExprKind.Const && root.Text == "false";
                case "*":
                    return root.Kind == AbcExprKind.Const && root.Text == "undefined";
                default:
                    return root.Kind == AbcExprKind.Const && root.Text == "null";
            }
        }
        #endregion

        #region Blocks
        private List<string> EmitRange(int from, int to, Context context)
        {
            var lines = new List<string>();
            int position = from;

            while (position < to)
            {
                AbcStmt stmt = stmts[position];

                if (stmt.Hidden)
                {
                    position++;
                    continue;
                }

                if (stmt.Kind != AbcStmtKind.Expr && stmt.Kind != AbcStmtKind.Label)
                    atStart = false;

                switch (stmt.Kind)
                {
                    case AbcStmtKind.Label:
                        if (loopEnds[position] > position && loopEnds[position] < to)
                        {
                            position = EmitBottomTestLoop(position, context, lines);
                            continue;
                        }

                        position++;
                        continue;

                    case AbcStmtKind.Goto:
                    {
                        int target = Position(stmt.Target);

                        if (target == context.Break)
                            Add(lines, "break;");
                        else if (target == context.Continue)
                            Add(lines, "continue;");
                        else if (TryEmitWhile(position, to, context, lines, out int next) || TryEmitSwitch(position, to, context, lines, out next))
                        {
                            position = next;
                            continue;
                        }
                        else if (!OnlyLabelsBetween(position + 1, target))
                            throw new NotSupportedException($"goto to instruction {stmt.Target}");

                        position++;
                        continue;
                    }

                    case AbcStmtKind.IfGoto:
                    {
                        int target = Position(stmt.Target);

                        //A jump inside the block is an if, even when it lands on the loop's continue or break point
                        if (target > position && target <= to)
                        {
                            position = EmitIf(position, target, to, context, lines);
                            continue;
                        }
                        else if (target == context.Break)
                            Add(lines, "if (" + stmt.Expr.Text + ")", Indent + "break;");
                        else if (target == context.Continue)
                            Add(lines, "if (" + stmt.Expr.Text + ")", Indent + "continue;");
                        else
                            throw new NotSupportedException($"conditional goto to instruction {stmt.Target}");

                        position++;
                        continue;
                    }

                    case AbcStmtKind.TryStart:
                        position = EmitTry(position, to, context, lines);
                        continue;

                    case AbcStmtKind.Return:
                        if (position != finalReturn)
                            Add(lines, stmt.Expr == null ? "return;" : "return " + stmt.Expr.Text + ";");
                        position++;
                        continue;

                    case AbcStmtKind.Throw:
                        Add(lines, "throw " + stmt.Expr.Text + ";");
                        position++;
                        continue;

                    case AbcStmtKind.Expr:
                        Add(lines, ExprStatement(stmt) + ";");
                        position++;
                        continue;

                    default:
                        throw new NotSupportedException($"{stmt.Kind} outside its block");
                }
            }

            return lines;
        }

        private static void Add(List<string> lines, params string[] texts)
        {
            foreach (string text in texts)
                lines.AddRange(text.Split('\n'));
        }

        private static void AddBlock(List<string> lines, string header, List<string> inner)
        {
            Add(lines, header);
            lines.Add("{");
            lines.AddRange(inner.Select(line => line.Length == 0 ? line : Indent + line));
            lines.Add("}");
        }

        private bool OnlyLabelsBetween(int from, int to)
        {
            for (int position = from; position < to; position++)
            {
                if (stmts[position].Kind != AbcStmtKind.Label && !stmts[position].Hidden)
                    return false;
            }

            return from <= to;
        }

        /// <summary>The first store to a local declares it. Default values at the very start of the method are written as "var x:T" without a value, which compiles to the same code.</summary>
        private string ExprStatement(AbcStmt stmt)
        {
            AbcExpr expr = stmt.Expr;

            if (expr.Kind != AbcExprKind.Assign || expr.Args.Count < 2 || expr.Args[0].Kind != AbcExprKind.Local)
            {
                atStart = false;
                return expr.Text;
            }

            AbcExpr target = expr.Args[0];
            AbcExpr value = expr.Args[1];

            if (declared.Contains(target.Text) || !expr.Text.StartsWith(target.Text + " = "))
            {
                atStart = false;
                return expr.Text;
            }

            declared.Add(target.Text);
            string type = LocalType(target);

            if (atStart && IsDefaultValue(value, type))
                return "var " + target.Text + ":" + type;

            atStart = false;
            return "var " + target.Text + ":" + type + " = " + AbcExpr.Wrap(value, AbcExpr.PrecAssign);
        }

        private int EmitIf(int position, int elseStart, int to, Context context, List<string> lines)
        {
            AbcExpr condition = AbcExpr.Negate(stmts[position].Expr);
            int thenEnd = elseStart;
            int end = elseStart;
            int last = LastStatement(position + 1, elseStart);

            if (last >= 0 && stmts[last].Kind == AbcStmtKind.Goto)
            {
                int elseEnd = Position(stmts[last].Target);

                if (elseEnd > elseStart && elseEnd <= to && elseEnd != context.Break && elseEnd != context.Continue)
                {
                    thenEnd = last;
                    end = elseEnd;
                }
            }

            AddBlock(lines, "if (" + condition.Text + ")", EmitRange(position + 1, thenEnd, context));

            if (end == elseStart)
                return elseStart;

            List<string> elseLines = EmitRange(elseStart, end, context);

            if (elseLines.Count > 0 && elseLines[0].StartsWith("if (") && IsSingleStatement(elseLines))
            {
                elseLines[0] = "else " + elseLines[0];
                lines.AddRange(elseLines);
            }
            else
            {
                AddBlock(lines, "else", elseLines);
            }

            return end;
        }

        /// <summary>True when the lines are one if statement with its blocks (an else-if chain).</summary>
        private static bool IsSingleStatement(List<string> lines)
        {
            for (int i = 1; i < lines.Count; i++)
            {
                string line = lines[i];

                if (line.Length > 0 && !line.StartsWith(Indent) && line != "{" && line != "}" && line != "else" && !line.StartsWith("else if ("))
                    return false;
            }

            return true;
        }

        private int LastStatement(int from, int to)
        {
            for (int position = to - 1; position >= from; position--)
            {
                if (stmts[position].Kind != AbcStmtKind.Label)
                    return position;
            }

            return -1;
        }

        /// <summary>"goto test, head: body, test: if (cond) goto head" is a while loop, or a for loop when continue jumps to the update part.</summary>
        private bool TryEmitWhile(int position, int to, Context context, List<string> lines, out int next)
        {
            next = -1;
            int test = Position(stmts[position].Target);
            int head = position + 1;

            if (head >= stmts.Count || stmts[head].Kind != AbcStmtKind.Label || loopEnds[head] < test || test <= head)
                return false;

            int bottom = loopEnds[head];

            if (bottom >= to || !OnlyLabelsBetween(test, bottom))
                return false;

            AbcStmt bottomStmt = stmts[bottom];
            var inner = new Context() { Break = bottom + 1, Continue = test };
            string header;
            int bodyEnd = test;

            if (bottomStmt.Kind == AbcStmtKind.IfGoto && bottomStmt.Expr.Kind == AbcExprKind.HasNext2)
            {
                int first = head + 1;

                while (first < test && stmts[first].Kind == AbcStmtKind.Label)
                    first++;

                AbcExpr item = first < test && stmts[first].Kind == AbcStmtKind.Expr && stmts[first].Expr.Kind == AbcExprKind.Assign ? stmts[first].Expr : null;
                AbcExprKind itemKind = item?.Args[1].Root.Kind ?? AbcExprKind.Other;

                if (stmts[position].ForInObject == null || (itemKind != AbcExprKind.NextName && itemKind != AbcExprKind.NextValue))
                    throw new NotSupportedException("for-in loop without its setup");

                stmts[first].Hidden = true;
                AbcExpr variable = item.Args[0];
                string variableText = variable.Text;

                if (variable.Kind == AbcExprKind.Local && declared.Add(variable.Text))
                {
                    string type = LocalType(variable);
                    variableText = "var " + variable.Text + ":" + type;
                }

                header = (itemKind == AbcExprKind.NextName ? "for (" : "for each (") + variableText + " in " + stmts[position].ForInObject.Text + ")";
            }
            else
            {
                string condition = bottomStmt.Kind == AbcStmtKind.IfGoto ? bottomStmt.Expr.Text : "true";
                int update = FindForUpdate(head, test);
                header = "while (" + condition + ")";

                if (update >= 0)
                {
                    var updates = new List<string>();

                    for (int updateIndex = update + 1; updateIndex < test; updateIndex++)
                    {
                        if (stmts[updateIndex].Kind == AbcStmtKind.Expr)
                            updates.Add(stmts[updateIndex].Expr.Text);
                    }

                    header = "for (; " + condition + "; " + string.Join(", ", updates) + ")";
                    inner.Continue = update;
                    bodyEnd = update;
                }
            }

            AddBlock(lines, header, EmitRange(head + 1, bodyEnd, inner));
            next = bottom + 1;
            return true;
        }

        /// <summary>
        /// The update part of a for loop: the last label in the loop body that a jump from the body lands on, followed
        /// only by plain statements. A jump from the body must not land after it, because the update is printed in the header.
        /// </summary>
        private int FindForUpdate(int head, int test)
        {
            for (int candidate = test - 1; candidate > head; candidate--)
            {
                if (stmts[candidate].Kind != AbcStmtKind.Label)
                {
                    if (stmts[candidate].Kind != AbcStmtKind.Expr)
                        return -1;

                    continue;
                }

                bool jumpedTo = false;
                bool jumpsPast = false;

                for (int jump = head + 1; jump < candidate; jump++)
                {
                    if (stmts[jump].Kind != AbcStmtKind.Goto && stmts[jump].Kind != AbcStmtKind.IfGoto)
                        continue;

                    int target = Position(stmts[jump].Target);
                    jumpedTo |= target == candidate;
                    //A continue that jumps straight to the test skips the update, so there is no update part
                    jumpsPast |= target > candidate && target <= test;
                }

                if (jumpsPast)
                    return -1;

                if (jumpedTo)
                    return candidate;
            }

            return -1;
        }

        /// <summary>A loop entered at its head: do-while when the bottom tests a condition, while (true) when it jumps back.</summary>
        private int EmitBottomTestLoop(int head, Context context, List<string> lines)
        {
            int bottom = loopEnds[head];
            AbcStmt bottomStmt = stmts[bottom];

            if (bottomStmt.Kind == AbcStmtKind.Goto)
            {
                AddBlock(lines, "while (true)", EmitRange(head + 1, bottom, new Context() { Break = bottom + 1, Continue = head }));
                return bottom + 1;
            }

            int test = bottom;

            while (test - 1 > head && stmts[test - 1].Kind == AbcStmtKind.Label)
                test--;

            AddBlock(lines, "do", EmitRange(head + 1, test, new Context() { Break = bottom + 1, Continue = test }));
            lines.Add("while (" + bottomStmt.Expr.Text + ");");
            return bottom + 1;
        }

        /// <summary>
        /// "goto dispatch, cases, dispatch: lookupswitch(index chain)". The index chain is
        /// "case0 === value ? 0 : case1 === value ? 1 : ... : default", where value is the switch value in a temporary register.
        /// </summary>
        private bool TryEmitSwitch(int position, int to, Context context, List<string> lines, out int next)
        {
            next = -1;
            int dispatch = Position(stmts[position].Target);
            int s = SkipLabels(dispatch, to);

            //A switch value with a call stays in its temporary register, so "temp = value" comes before the switch
            AbcStmt tempStore = s < to && stmts[s].Kind == AbcStmtKind.Expr && stmts[s].Expr.Kind == AbcExprKind.Assign && stmts[s].Expr.Args.Count == 2
                && stmts[s].Expr.Args[0].Kind == AbcExprKind.Local ? stmts[s] : null;

            if (tempStore != null)
                s = SkipLabels(s + 1, to);

            if (s >= to || stmts[s].Kind != AbcStmtKind.Switch)
                return false;

            AbcStmt switchStmt = stmts[s];
            var caseValues = new List<string>();
            AbcExpr chain = switchStmt.Expr;
            string subject = chain.Kind == AbcExprKind.Ternary && chain.Args[0].Kind == AbcExprKind.Binary ? chain.Args[0].Args[1].Text : null;
            string subjectText = subject ?? switchStmt.SwitchValue?.Text;

            if (tempStore != null)
            {
                if (subject != null && tempStore.Expr.Args[0].Text != subject)
                    return false;

                subjectText = tempStore.Expr.Args[1].Text;
                tempStore.Hidden = true;
            }

            if (subjectText == null)
                return false;

            while (chain.Kind == AbcExprKind.Ternary)
            {
                AbcExpr test = chain.Args[0];

                if (test.Kind != AbcExprKind.Binary || (string)test.Value != "===" || test.Args[1].Text != subject
                    || !(chain.Args[1].Value is int index) || index != caseValues.Count)
                    throw new NotSupportedException("switch with an unknown case index chain");

                caseValues.Add(test.Args[0].Text);
                chain = chain.Args[2];
            }

            var inner = new Context() { Break = s + 1, Continue = context.Continue };
            var casesAt = new Dictionary<int, List<string>>();

            void AddCase(int target, string text)
            {
                int position = Position(target);

                if (!casesAt.TryGetValue(position, out List<string> list))
                    casesAt[position] = list = new List<string>();

                list.Add(text);
            }

            for (int i = 0; i < caseValues.Count; i++)
                AddCase(switchStmt.Targets[i + 1], "case " + caseValues[i] + ":");

            if (Position(switchStmt.Targets[0]) != s + 1)
                AddCase(switchStmt.Targets[0], "default:");

            if (casesAt.Keys.Any(position => position <= position || position >= dispatch))
                throw new NotSupportedException("switch case outside the case bodies");

            var body = new List<string>();
            var starts = casesAt.Keys.OrderBy(position => position).ToList();

            for (int i = 0; i < starts.Count; i++)
            {
                body.AddRange(casesAt[starts[i]]);
                int end = i + 1 < starts.Count ? starts[i + 1] : dispatch;
                body.AddRange(EmitRange(starts[i], end, inner).Select(line => Indent + line));
            }

            AddBlock(lines, "switch (" + subjectText + ")", body);
            next = s + 1;
            return true;
        }

        /// <summary>The next position that is not a label, a hidden statement or a goto to the next statement.</summary>
        private int SkipLabels(int position, int to)
        {
            while (position < to && (stmts[position].Kind == AbcStmtKind.Label || stmts[position].Hidden
                || stmts[position].Kind == AbcStmtKind.Goto && OnlyLabelsBetween(position + 1, Position(stmts[position].Target))))
                position++;

            return position;
        }

        private int EmitTry(int start, int to, Context context, List<string> lines)
        {
            List<int> exceptions = stmts[start].Exceptions;
            int tryEnd = stmts.FindIndex(start + 1, to - start - 1, stmt => stmt.Kind == AbcStmtKind.TryEnd && stmt.Exceptions.Contains(exceptions[0]));

            if (tryEnd < 0 || tryEnd >= to)
                throw new NotSupportedException("try without its end");

            AddBlock(lines, "try", EmitRange(start + 1, tryEnd, context));
            int position = tryEnd + 1;
            int after = -1;

            if (position < to && stmts[position].Kind == AbcStmtKind.Goto)
            {
                after = Position(stmts[position].Target);
                position++;
            }

            foreach (int exception in exceptions)
            {
                while (position < to && stmts[position].Kind == AbcStmtKind.Label)
                    position++;

                if (position >= to || stmts[position].Kind != AbcStmtKind.Catch || !stmts[position].Exceptions.Contains(exception))
                    throw new NotSupportedException("catch block not after its try block");

                int end = stmts.FindIndex(position + 1, to - position - 1, stmt => stmt.Kind == AbcStmtKind.Catch);

                if (end < 0 || end > to)
                    end = after >= 0 ? after : to;

                if (after >= 0 && after < end)
                    end = after;

                int bodyEnd = end;
                int last = LastStatement(position + 1, end);

                if (last >= 0 && stmts[last].Kind == AbcStmtKind.Goto && Position(stmts[last].Target) == after)
                    bodyEnd = last;

                AbcException info = body.Exceptions[exception];
                string name = CatchName(exception);
                declared.Add(name);
                AddBlock(lines, "catch (" + name + ":" + owner.TypeName(info.Type) + ")", EmitRange(position + 1, bodyEnd, context));
                position = end;
            }

            return after >= 0 ? after : position;
        }
        #endregion
    }
}
