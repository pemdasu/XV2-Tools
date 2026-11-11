using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xv2CoreLib.ABC;
using Xv2CoreLib.Iggy;

namespace IggyEditor.Model
{
    /// <summary>A compile or assemble error. Line is 1-based, 0 when unknown.</summary>
    public class CodeError
    {
        public string File { get; set; }
        public int Line { get; set; }
        public string Message { get; set; }
    }

    public class CodeResult
    {
        public Abc Abc { get; set; }
        public List<string> ChangedMethods { get; } = new List<string>();
        public List<CodeError> Errors { get; } = new List<CodeError>();
        public List<CodeError> Warnings { get; } = new List<CodeError>();
    }

    /// <summary>
    /// Code edits of the movie's ActionScript. AS3 is compiled with mxmlc and only the method bodies that changed are
    /// put into the movie ABC (AbcSplice), so everything else keeps its bytes. ABC assembler text is read whole.
    /// </summary>
    public static class ActionScript
    {
        /// <summary>The File of errors in the assembler text.</summary>
        public const string ABC_FILE = "ABC";
        private const string MAIN_CLASS = "DecompileMain";
        private static readonly Regex MxmlcMessage = new Regex(@"^(?<path>.+?\.as)\((?<line>\d+)\): col: \d+ (?<kind>Error|Warning): (?<message>.*)$");
        private static readonly Regex AssemblerLine = new Regex(@"^AbcTextReader line (?<line>\d+): (?<message>.*)$");

        public static string GetClassName(string file)
        {
            string name = file.Substring(0, file.Length - ".as".Length);
            return name.Replace('/', '.');
        }

        //The decompiled file of a class, "package/Class.as"
        public static string GetFile(string className) => className.Replace('.', '/') + ".as";

        /// <summary>
        /// Compiles the decompiled source with <paramref name="file"/> changed to <paramref name="text"/>, and the
        /// unchanged source, both with mxmlc. Each method of the file's class whose compiled body differs between the
        /// two is put into a copy of <paramref name="abc"/>. Fields and method signatures must stay the same.
        /// </summary>
        public static CodeResult ApplyAs3(Abc abc, Dictionary<string, string> files, string file, string text, string mxmlcPath)
        {
            var result = new CodeResult();
            string className = GetClassName(file);
            var original = Task.Run(() => Compile(files, null, null, className, mxmlcPath));
            var edited = Task.Run(() => Compile(files, file, text, className, mxmlcPath));
            Task.WaitAll(original, edited);

            if (original.Result.Errors.Count > 0)
            {
                result.Errors.Add(new CodeError() { File = file, Message = "The decompiled source does not compile without the edit, so it cannot be applied. mxmlc says:" });
                result.Errors.AddRange(original.Result.Errors);
                return result;
            }

            result.Warnings.AddRange(edited.Result.Warnings.Where(warning => warning.File == file));

            if (edited.Result.Errors.Count > 0)
            {
                result.Errors.AddRange(edited.Result.Errors);
                return result;
            }

            Splice(abc, original.Result.Abc, edited.Result.Abc, className, file, text, result);
            return result;
        }

        private static void Splice(Abc abc, Abc original, Abc edited, string className, string file, string text, CodeResult result)
        {
            var targetClasses = GetFileClasses(abc, className);
            var originalClasses = GetFileClasses(original, className);
            var editedClasses = GetFileClasses(edited, className);

            if (!new HashSet<string>(editedClasses.Keys).SetEquals(originalClasses.Keys))
            {
                result.Errors.Add(new CodeError() { File = file, Message = "Only method bodies can change. Classes cannot be added to or removed from a file." });
                return;
            }

            byte[] targetBytes = abc.Write();
            var changed = new List<(string Label, int Target, int Edited, int TargetClass, int EditedClass)>();

            foreach (var editedClass in editedClasses)
            {
                string name = editedClass.Key;

                if (!targetClasses.TryGetValue(name, out int targetClass))
                {
                    result.Errors.Add(new CodeError() { File = file, Message = $"Class {name} is not in the movie." });
                    continue;
                }

                var originalMembers = GetMembers(original, originalClasses[name]);
                var editedMembers = GetMembers(edited, editedClass.Value);
                var targetMembers = GetMembers(abc, targetClass);
                var added = editedMembers.Keys.Except(originalMembers.Keys).ToList();
                var removed = originalMembers.Keys.Except(editedMembers.Keys).ToList();

                if (added.Count > 0 || removed.Count > 0)
                {
                    string changes = string.Join(", ", added.Select(key => "added " + key).Concat(removed.Select(key => "removed " + key)));
                    result.Errors.Add(new CodeError() { File = file, Message = $"{name}: only method bodies can change. Fields, method names and signatures must stay the same ({changes})." });
                    continue;
                }

                foreach (var member in editedMembers.Where(member => member.Value >= 0))
                {
                    string label = $"{name} {member.Key}";

                    if (!targetMembers.TryGetValue(member.Key, out int target) || target < 0)
                    {
                        result.Errors.Add(new CodeError() { File = file, Line = FindMethodLine(text, name, member.Key), Message = $"{label} is not in the movie." });
                        continue;
                    }

                    try
                    {
                        //The same body spliced from both compiles gives the same bytes, so this finds exactly the edited methods
                        byte[] before = SpliceCopy(targetBytes, target, original, originalMembers[member.Key], targetClass, originalClasses[name]);
                        byte[] after = SpliceCopy(targetBytes, target, edited, member.Value, targetClass, editedClass.Value);

                        if (!before.SequenceEqual(after))
                            changed.Add((label, target, member.Value, targetClass, editedClass.Value));
                    }
                    catch (InvalidDataException ex)
                    {
                        result.Errors.Add(new CodeError() { File = file, Line = FindMethodLine(text, name, member.Key), Message = $"{label}: {ex.Message}" });
                    }
                }
            }

            if (result.Errors.Count > 0)
                return;

            result.Abc = Abc.Read(targetBytes);

            foreach (var method in changed)
            {
                AbcSplice.ReplaceMethodBody(result.Abc, method.Target, edited, method.Edited, method.TargetClass, method.EditedClass);
                result.ChangedMethods.Add(method.Label);
            }
        }

        private static byte[] SpliceCopy(byte[] targetBytes, int targetMethod, Abc source, int sourceMethod, int targetClass, int sourceClass)
        {
            Abc copy = Abc.Read(targetBytes);
            AbcSplice.ReplaceMethodBody(copy, targetMethod, source, sourceMethod, targetClass, sourceClass);
            return copy.Write();
        }

        /// <summary>
        /// The classes of a decompiled file by name: the main class as "package.Name", its file-level helper classes by
        /// their plain name, because the private namespace names of helpers differ between Flash CS and mxmlc.
        /// </summary>
        private static Dictionary<string, int> GetFileClasses(Abc abc, string className)
        {
            int main = AbcSplice.ClassIndex(abc, className);
            return AbcSplice.ScriptClasses(abc, main).ToDictionary(index => index == main ? className : abc.Strings[abc.Multinames[abc.Instances[index].Name].Name]);
        }

        /// <summary>
        /// Members of a class by key ("constructor", "static init", "function name", "get name", "static set name",
        /// "var name:Type = value"). The value is the method index, or -1 for a field.
        /// </summary>
        public static Dictionary<string, int> GetMembers(Abc abc, int index)
        {
            var members = new Dictionary<string, int>()
            {
                ["constructor"] = abc.Instances[index].Init,
                ["static init"] = abc.Classes[index].Init
            };

            foreach (AbcTrait trait in abc.Instances[index].Traits)
                members[GetMemberKey(abc, trait, "")] = IsField(trait) ? -1 : trait.Method;

            foreach (AbcTrait trait in abc.Classes[index].Traits)
                members[GetMemberKey(abc, trait, "static ")] = IsField(trait) ? -1 : trait.Method;

            return members;
        }

        private static bool IsField(AbcTrait trait) => trait.Kind == AbcTraitKind.Slot || trait.Kind == AbcTraitKind.Const;

        private static string GetMemberKey(Abc abc, AbcTrait trait, string prefix)
        {
            string name = abc.Strings[abc.Multinames[trait.Name].Name];

            switch (trait.Kind)
            {
                case AbcTraitKind.Getter:
                    return $"{prefix}get {name}";
                case AbcTraitKind.Setter:
                    return $"{prefix}set {name}";
                case AbcTraitKind.Slot:
                case AbcTraitKind.Const:
                    string kind = trait.Kind == AbcTraitKind.Const ? "const" : "var";
                    return $"{prefix}{kind} {name}:{abc.GetMultinameText(trait.TypeName)} = {AbcDecompiler.ConstantText(abc, trait.ValueKind, trait.ValueIndex)}";
                default:
                    return $"{prefix}function {name}";
            }
        }

        /// <summary>The 1-based line of a member (a key of <see cref="GetMembers"/>) in decompiled source, 0 when not found.</summary>
        public static int FindMethodLine(string text, string className, string memberKey)
        {
            string key = memberKey.StartsWith("static ") ? memberKey.Substring("static ".Length) : memberKey;
            string pattern;

            switch (key)
            {
                case "constructor":
                    pattern = $@"\bfunction\s+{Regex.Escape(className.Split('.').Last())}\s*\(";
                    break;
                case "init":
                    return 0;
                default:
                    string[] parts = key.Split(' ');
                    string accessor = parts[0] == "function" ? "" : parts[0] + @"\s+";
                    pattern = $@"\bfunction\s+{accessor}{Regex.Escape(parts[1])}\s*\(";
                    break;
            }

            Match match = Regex.Match(text, pattern);
            return match.Success ? text.Take(match.Index).Count(c => c == '\n') + 1 : 0;
        }

        /// <summary>
        /// Compiles the class of a state clip with mxmlc and adds it to a copy of the movie ABC (AbcSplice.AddClass).
        /// The copy is the result's Abc. The class uses only Flash classes, so it compiles without the movie's source.
        /// </summary>
        public static CodeResult AddStateClipClass(Abc abc, StateClipSpec spec, string mxmlcPath)
        {
            string file = GetFile(spec.ClassName);
            CodeResult result = Compile(new Dictionary<string, string>() { [file] = spec.ToAs3() }, null, null, spec.ClassName, mxmlcPath);

            if (result.Errors.Count > 0)
                return result;

            Abc copy = Abc.Read(abc.Write());

            try
            {
                AbcSplice.AddClass(copy, result.Abc, spec.ClassName);
            }
            catch (InvalidDataException ex)
            {
                result.Errors.Add(new CodeError() { File = file, Message = ex.Message });
                return result;
            }

            result.Abc = copy;
            return result;
        }

        #region mxmlc
        private static CodeResult Compile(Dictionary<string, string> files, string editedFile, string editedText, string className, string mxmlcPath)
        {
            string folder = Path.Combine(Path.GetTempPath(), "IggyEditor", Guid.NewGuid().ToString("N"));

            try
            {
                string source = Path.Combine(folder, "src");
                string swf = Path.Combine(folder, "out.swf");

                foreach (var file in files)
                {
                    string path = Path.Combine(source, file.Key.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, file.Key == editedFile ? editedText : file.Value);
                }

                string main = Path.Combine(source, MAIN_CLASS + ".as");
                File.WriteAllText(main, $"package\n{{\n   import flash.display.Sprite;\n   public class {MAIN_CLASS} extends Sprite\n   {{\n   }}\n}}\n");

                string arguments = string.Join(" ", new[]
                {
                    "-compiler.source-path=" + source,
                    "-static-link-runtime-shared-libraries=true",
                    "-omit-trace-statements=false",
                    "-debug=false",
                    "-includes=" + className,
                    "-output=" + swf,
                    main
                }.Select(argument => "\"" + argument + "\""));

                //The mxmlc.exe launcher finds its jar from its own path, which must use backslashes
                var info = new ProcessStartInfo(Path.GetFullPath(mxmlcPath), arguments)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                string output;

                using (Process process = Process.Start(info))
                {
                    Task<string> error = process.StandardError.ReadToEndAsync();
                    output = process.StandardOutput.ReadToEnd() + error.Result;
                    process.WaitForExit();
                }

                var result = new CodeResult();

                foreach (string line in output.Split('\n').Select(line => line.TrimEnd('\r')))
                {
                    Match match = MxmlcMessage.Match(line);

                    if (!match.Success)
                        continue;

                    string path = match.Groups["path"].Value;
                    var message = new CodeError()
                    {
                        File = path.StartsWith(source, StringComparison.OrdinalIgnoreCase) ? path.Substring(source.Length + 1).Replace('\\', '/') : path,
                        Line = int.Parse(match.Groups["line"].Value),
                        Message = match.Groups["message"].Value
                    };

                    (match.Groups["kind"].Value == "Error" ? result.Errors : result.Warnings).Add(message);
                }

                if (File.Exists(swf))
                    result.Abc = Abc.Read(Abc.FromSwf(swf));
                else if (result.Errors.Count == 0)
                    result.Errors.Add(new CodeError() { File = editedFile, Message = "mxmlc failed: " + output.Trim() });

                return result;
            }
            finally
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, true);
            }
        }
        #endregion

        /// <summary>Reads assembler text (AbcTextWriter format) into a new ABC. Every export must still name a class.</summary>
        public static CodeResult Assemble(string text, IEnumerable<string> exportNames)
        {
            var result = new CodeResult();
            Abc abc;

            try
            {
                abc = AbcTextReader.Read(text);
                abc.Write();
            }
            //Hand-written text can fail in many ways (bad numbers, unknown names), and each one is reported
            catch (Exception ex)
            {
                Match match = AssemblerLine.Match(ex.Message);
                result.Errors.Add(new CodeError()
                {
                    File = ABC_FILE,
                    Line = match.Success ? int.Parse(match.Groups["line"].Value) : 0,
                    Message = match.Success ? match.Groups["message"].Value : ex.Message
                });
                return result;
            }

            var classes = new HashSet<string>(abc.Instances.Select(instance => abc.GetMultinameText(instance.Name)));
            var missing = exportNames.Where(name => !classes.Contains(name)).ToList();

            if (missing.Count > 0)
            {
                result.Errors.Add(new CodeError() { File = ABC_FILE, Message = $"Exports without an ABC class: {string.Join(", ", missing)}. The game needs a class for every export." });
                return result;
            }

            result.Abc = abc;
            return result;
        }
    }
}
