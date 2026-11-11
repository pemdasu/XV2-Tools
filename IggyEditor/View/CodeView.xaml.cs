using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using ICSharpCode.AvalonEdit.Search;
using IggyEditor.Model;
using IggyEditor.Preview;
using IggyEditor.ViewModel;
using LB_Common.Forms;
using Microsoft.Win32;
using Xv2CoreLib.ABC;
using Xv2CoreLib.Iggy;
using Xv2CoreLib.Resource.App;

namespace IggyEditor.View
{
    /// <summary>
    /// The movie's ActionScript as decompiled AS3 (one text per class file) or as ABC assembler text (one text for the
    /// movie). Edits stay in the text until Apply, which makes one undoable edit of the document (Edits.SetAbc).
    /// While one view has edits that are not applied, the other view is read-only.
    /// </summary>
    public partial class CodeView : UserControl
    {
        private static readonly IHighlightingDefinition As3Highlighting = LoadHighlighting("As3.xshd");
        private static readonly IHighlightingDefinition AbcHighlighting = LoadHighlighting("Abc.xshd");

        private IggyDocument document;
        //The texts were made from this ABC. A new document.Abc (apply, undo or redo) rebuilds them.
        private Abc shownAbc;
        private AbcDecompiler decompiler;
        //Texts the user opened, by decompiled file. A text with edits that are not applied is kept across rebuilds.
        private readonly Dictionary<string, TextDocument> as3Texts = new Dictionary<string, TextDocument>();
        private TextDocument abcText;
        private TextSegmentReadOnlySectionProvider<TextSegment> libraryRanges;
        private readonly Dictionary<int, int> abcMethodLines = new Dictionary<int, int>();
        private readonly Dictionary<int, int> abcClassLines = new Dictionary<int, int>();
        private Dictionary<string, int> classIndices;
        private string shownFile;
        private bool showAbc;
        private bool compiling;

        public bool HasUnappliedEdits => as3Texts.Values.Any(IsEdited) || HasUnappliedAbcEdits;

        public bool HasUnappliedAbcEdits => abcText != null && IsEdited(abcText);

        //UpdateState runs on every key press, so PATH is searched once and again only after the setting changes
        private static string mxmlcPath;
        private static bool mxmlcSearched;
        private static bool mxmlcAsked;

        internal static string MxmlcPath
        {
            get
            {
                if (!mxmlcSearched)
                {
                    mxmlcPath = FindMxmlc();
                    mxmlcSearched = true;
                }

                return mxmlcPath;
            }
        }

        private static bool HasMxmlc => MxmlcPath != null;

        private const string MxmlcMissingText = "AS3 edits are off: mxmlc.exe (Flex SDK) was not found in PATH. Pick it with the gear button in the code panel or in File > Settings. ABC edits still work.";

        //A file picked in the settings or with the gear button comes first, then mxmlc.exe in PATH
        private static string FindMxmlc()
        {
            string picked = SettingsManager.Instance.Settings.IggyEditor_MxmlcPath;

            if (!string.IsNullOrEmpty(picked) && File.Exists(picked))
                return picked;

            foreach (string folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                string trimmed = folder.Trim().Trim('"');

                if (trimmed.Length == 0 || trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                    continue;

                string path = Path.Combine(trimmed, "mxmlc.exe");

                if (File.Exists(path))
                    return path;
            }

            return null;
        }

        public CodeView()
        {
            InitializeComponent();
            SearchPanel.Install(editor);
            editor.Options.ConvertTabsToSpaces = true;
            //The decompiler indents by 3 spaces
            editor.Options.IndentationSize = 3;
            editor.TextArea.SelectionBrush = (Brush)FindResource("MahApps.Brushes.Accent3");
            editor.TextArea.SelectionForeground = null;
            editor.TextChanged += (sender, e) => UpdateState();
        }

        public IggyDocument Document
        {
            get => document;
            set
            {
                if (document != null)
                    document.Changed -= Document_Changed;

                document = value;
                shownAbc = null;
                shownFile = null;
                as3Texts.Clear();
                abcText = null;

                if (document != null)
                    document.Changed += Document_Changed;

                if (IsVisible)
                    Rebuild();
            }
        }

        private void Document_Changed(object sender, EventArgs e) => RebuildIfChanged();

        private void CodeView_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => RebuildIfChanged();

        private void RebuildIfChanged()
        {
            if (IsVisible && document != null && document.Abc != shownAbc)
                Rebuild();
        }

        private static bool IsEdited(TextDocument text) => !text.UndoStack.IsOriginalFile;

        #region Build
        private void Rebuild()
        {
            shownAbc = document.Abc;

            //XV1 TENKAICHI_NAME has no ABC block
            if (shownAbc == null)
            {
                decompiler = null;
                classTree.ItemsSource = null;
                editor.Document = new TextDocument("The movie has no ActionScript code.");
                editor.IsReadOnly = true;
                return;
            }

            decompiler = new AbcDecompiler(shownAbc);
            abcText = null;

            foreach (string file in as3Texts.Keys.ToList())
            {
                if (!IsEdited(as3Texts[file]) || !decompiler.Files.ContainsKey(file))
                    as3Texts.Remove(file);
            }

            if (shownFile == null || !decompiler.Files.ContainsKey(shownFile))
                shownFile = decompiler.Files.Keys.Where(file => !decompiler.LibraryFiles.Contains(file)).OrderBy(file => file).FirstOrDefault();

            if (!HasMxmlc && !mxmlcAsked)
            {
                mxmlcAsked = true;

                if (MessagePrompt.Show("mxmlc.exe (Flex SDK) was not found in PATH. AS3 edits need it, ABC edits do not. Pick mxmlc.exe now?",
                    "AS3 compiler", MessagePromptButtons.YesNo, MessagePromptIcon.Question) == MessagePromptResult.Yes)
                    PickMxmlc(Window.GetWindow(this));
            }

            if (!HasMxmlc)
                LogView.Add(LogKind.Warning, MxmlcMissingText);

            classTree.ItemsSource = BuildTree();
            ShowText();
        }

        private List<TreeNode> BuildTree()
        {
            classIndices = Enumerable.Range(0, shownAbc.Instances.Count).ToDictionary(index => shownAbc.GetMultinameText(shownAbc.Instances[index].Name), index => index);
            List<TreeNode> packages = TreeNode.BuildCodeTree(shownAbc);

            foreach (TreeNode package in packages)
            {
                foreach (TreeNode classNode in package.Children)
                {
                    if (!decompiler.Files.ContainsKey(classNode.File))
                        classNode.Header += "  (ABC view only)";
                    else if (decompiler.LibraryFiles.Contains(classNode.File))
                        classNode.Header += "  (Adobe, read-only)";
                }

                //The movie's own packages start open, Adobe fl.* and bitmap packages closed
                package.IsExpanded = package.Children.Count < 30 && package.Children.Any(node => decompiler.Files.ContainsKey(node.File) && !decompiler.LibraryFiles.Contains(node.File));
            }

            return packages;
        }

        private TextDocument GetAs3Text(string file)
        {
            if (!as3Texts.TryGetValue(file, out TextDocument text))
                as3Texts[file] = text = new TextDocument(decompiler.Files[file]);

            return text;
        }

        /// <summary>The assembler text, with the line of each method and class, and the Adobe fl.* parts as read-only ranges.</summary>
        private TextDocument GetAbcText()
        {
            if (abcText != null)
                return abcText;

            abcText = new TextDocument(AbcTextWriter.Write(shownAbc));
            libraryRanges = new TextSegmentReadOnlySectionProvider<TextSegment>(abcText);
            abcMethodLines.Clear();
            abcClassLines.Clear();

            var library = GetLibraryParts();
            int rangeStart = -1;

            foreach (DocumentLine line in abcText.Lines)
            {
                string text = abcText.GetText(line);
                string[] words = text.Split(' ');
                int index = words.Length > 1 && int.TryParse(words[1], out int number) ? number : -1;

                switch (words[0])
                {
                    case "method" when index >= 0:
                        abcMethodLines[index] = line.LineNumber;
                        rangeStart = library.Methods.Contains(index) ? line.Offset : -1;
                        break;
                    case "class" when index >= 0:
                        abcClassLines[index] = line.LineNumber;
                        rangeStart = library.Classes.Contains(index) ? line.Offset : -1;
                        break;
                    case "script" when index >= 0:
                        rangeStart = library.Scripts.Contains(index) ? line.Offset : -1;
                        break;
                    case "end" when rangeStart >= 0:
                        libraryRanges.Segments.Add(new TextSegment() { StartOffset = rangeStart, EndOffset = line.EndOffset });
                        rangeStart = -1;
                        break;
                }
            }

            return abcText;
        }

        private (HashSet<int> Methods, HashSet<int> Classes, HashSet<int> Scripts) GetLibraryParts()
        {
            var classes = new HashSet<int>(Enumerable.Range(0, shownAbc.Instances.Count).Where(index => shownAbc.GetMultinameText(shownAbc.Instances[index].Name).StartsWith("fl.")));
            var methods = new HashSet<int>();

            foreach (int index in classes)
                methods.UnionWith(ActionScript.GetMembers(shownAbc, index).Values.Where(method => method >= 0));

            var scripts = new HashSet<int>(Enumerable.Range(0, shownAbc.Scripts.Count)
                .Where(index => shownAbc.Scripts[index].Traits.Any(trait => trait.Kind == AbcTraitKind.Class && classes.Contains(trait.Class))));

            foreach (int index in scripts)
                methods.Add(shownAbc.Scripts[index].Init);

            return (methods, classes, scripts);
        }

        private static IHighlightingDefinition LoadHighlighting(string name)
        {
            using (Stream stream = typeof(CodeView).Assembly.GetManifestResourceStream("IggyEditor.View." + name))
            using (XmlReader reader = XmlReader.Create(stream))
                return HighlightingLoader.Load(reader, HighlightingManager.Instance);
        }
        #endregion

        #region Show
        private void ShowText()
        {
            if (showAbc)
            {
                editor.Document = GetAbcText();
                editor.SyntaxHighlighting = AbcHighlighting;
            }
            else
            {
                editor.Document = shownFile != null ? GetAs3Text(shownFile) : new TextDocument();
                editor.SyntaxHighlighting = As3Highlighting;
            }

            UpdateState();
        }

        private void ClassTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            if (e.NewValue is TreeNode node)
                ShowNode(node);
        }

        private void ShowNode(TreeNode node)
        {
            if (showAbc)
            {
                int line = node.Method >= 0 && abcMethodLines.TryGetValue(node.Method, out int methodLine) ? methodLine :
                    node.AbcClass != null && classIndices.TryGetValue(node.AbcClass, out int classIndex) && abcClassLines.TryGetValue(classIndex, out int classLine) ? classLine : 0;

                if (line > 0)
                    GoToLine(line);

                return;
            }

            if (node.File == null || !decompiler.Files.ContainsKey(node.File))
                return;

            if (node.File != shownFile)
            {
                shownFile = node.File;
                ShowText();
            }

            GoToLine(node.AbcMember != null ? ActionScript.FindMethodLine(editor.Document.Text, node.AbcClass, node.AbcMember) : 1);
        }

        private void ViewMode_Checked(object sender, RoutedEventArgs e)
        {
            //Raised while the XAML loads, before the editor exists
            if (editor == null || document == null)
                return;

            showAbc = abcRadio.IsChecked == true;
            ShowText();

            //Go to the selected member in the other view. A selected node of another file does not change the shown file.
            if (classTree.SelectedItem is TreeNode node && (showAbc || node.File == shownFile))
                ShowNode(node);
        }

        public void GoTo(string file, int line)
        {
            if (document == null)
                return;

            if (shownAbc != document.Abc)
                Rebuild();

            switch (file)
            {
                case ActionScript.ABC_FILE:
                    abcRadio.IsChecked = true;
                    break;
                default:
                    if (!decompiler.Files.ContainsKey(file))
                        return;

                    shownFile = file;
                    showAbc = false;

                    //Checking the radio button shows the text when the view changes
                    if (as3Radio.IsChecked == true)
                        ShowText();
                    else
                        as3Radio.IsChecked = true;
                    break;
            }

            GoToLine(line);
        }

        /// <param name="member">A key of ActionScript.GetMembers, or null for the class.</param>
        public void ShowMember(string className, string member)
        {
            string file = ActionScript.GetFile(className);
            GoTo(file, 1);

            if (member != null && shownFile == file && !showAbc)
                GoToLine(ActionScript.FindMethodLine(editor.Document.Text, className, member));
        }

        private void GoToLine(int line)
        {
            line = Math.Max(1, Math.Min(line, editor.Document.LineCount));
            DocumentLine documentLine = editor.Document.GetLineByNumber(line);
            editor.TextArea.Caret.Offset = documentLine.Offset;
            editor.Select(documentLine.Offset, documentLine.Length);
            editor.ScrollToLine(line);
        }

        internal void UpdateState()
        {
            if (document == null || decompiler == null)
                return;

            var editedFiles = as3Texts.Where(text => IsEdited(text.Value)).Select(text => text.Key).OrderBy(file => file).ToList();
            bool abcEdited = HasUnappliedAbcEdits;
            bool shownEdited = IsEdited(editor.Document);
            string reason = null;

            switch (showAbc)
            {
                case var _ when compiling:
                    reason = "Compiling with mxmlc...";
                    break;
                case false when shownFile != null && decompiler.LibraryFiles.Contains(shownFile):
                    reason = "Adobe library code (fl.*), read-only.";
                    break;
                case false when abcEdited:
                    reason = "Read-only while the ABC view has edits that are not applied. Apply or revert them first.";
                    break;
                case false when !HasMxmlc:
                    reason = MxmlcMissingText;
                    break;
                case true when editedFiles.Count > 0:
                    reason = $"Read-only while the AS3 view has edits that are not applied ({string.Join(", ", editedFiles)}). Apply or revert them first.";
                    break;
            }

            editor.IsReadOnly = reason != null;

            //IsReadOnly sets the provider, so the fl.* ranges go on after it
            if (reason == null && showAbc)
                editor.TextArea.ReadOnlySectionProvider = libraryRanges;

            readOnlyText.Text = reason ?? (showAbc && libraryRanges.Segments.Count > 0 ? "Adobe library code (fl.*) is read-only." : "");
            readOnlyText.Visibility = readOnlyText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            applyButton.IsEnabled = shownEdited && reason == null;
            revertButton.IsEnabled = shownEdited && !compiling;
            mxmlcButton.ToolTip = $"mxmlc: {MxmlcPath ?? "not found"}";

            var pending = editedFiles.Select(Path.GetFileName).ToList();

            if (abcEdited)
                pending.Add("ABC");

            statusText.Text = pending.Count > 0 ? "Not applied: " + string.Join(", ", pending) : "";
            statusText.ToolTip = statusText.Text;
        }
        #endregion

        #region Apply
        private async void Apply_Click(object sender, RoutedEventArgs e)
        {
            if (document == null || !IsEdited(editor.Document))
                return;

            if (showAbc)
            {
                ApplyAbc();
                return;
            }

            string file = shownFile;
            string text = editor.Document.Text;
            Abc abc = shownAbc;
            Dictionary<string, string> files = decompiler.Files;
            CodeResult result;

            compiling = true;
            UpdateState();
            LogView.Add(LogKind.Info, $"Compiling {file} with mxmlc.");

            try
            {
                result = await Task.Run(() => ActionScript.ApplyAs3(abc, files, file, text, MxmlcPath));
            }
            catch (Exception ex)
            {
                LogView.Add(LogKind.Error, $"Could not compile {file}: {ex.GetBaseException().Message}", file);
                return;
            }
            finally
            {
                compiling = false;
                UpdateState();
            }

            foreach (CodeError warning in result.Warnings)
                LogView.Add(LogKind.Warning, warning.Message, warning.File, warning.Line);

            if (!AddErrors(result))
                return;

            if (document.Abc != abc)
            {
                LogView.Add(LogKind.Error, "The movie code changed while mxmlc was running, so the edit was not applied. Apply it again.", file);
                return;
            }

            if (result.ChangedMethods.Count == 0)
            {
                LogView.Add(LogKind.Info, $"{file}: no method body changed, so the movie is not changed.", file);
                return;
            }

            //The applied text is replaced by the decompiled result
            as3Texts.Remove(file);
            Edits.SetAbc(document, result.Abc, $"Edit AS3 {Path.GetFileNameWithoutExtension(file)}");
            LogView.Add(LogKind.Info, $"Applied {file}. Changed method bodies: {string.Join(", ", result.ChangedMethods)}.", file);
        }

        private void ApplyAbc()
        {
            CodeResult result = ActionScript.Assemble(abcText.Text, document.Exports.Select(export => export.Name));

            if (!AddErrors(result))
                return;

            var oldBodies = shownAbc.MethodBodies.ToDictionary(body => body.Method);
            int changed = result.Abc.MethodBodies.Count(body => !(oldBodies.TryGetValue(body.Method, out AbcMethodBody old) && old.Code.SequenceEqual(body.Code)));
            Edits.SetAbc(document, result.Abc, "Edit ABC");
            LogView.Add(LogKind.Info, $"Applied the ABC text. Method bodies with other code: {changed}.", ActionScript.ABC_FILE);
        }

        /// <summary>Logs the errors of a result. True when there are none.</summary>
        private static bool AddErrors(CodeResult result)
        {
            foreach (CodeError error in result.Errors)
                LogView.Add(LogKind.Error, error.Message, error.File, error.Line);

            return result.Errors.Count == 0;
        }

        private void Revert_Click(object sender, RoutedEventArgs e)
        {
            if (showAbc)
                abcText = null;
            else if (shownFile != null)
                as3Texts.Remove(shownFile);

            ShowText();
        }

        private void Mxmlc_Click(object sender, RoutedEventArgs e)
        {
            PickMxmlc(Window.GetWindow(this));
            UpdateState();
        }

        internal static bool PickMxmlc(Window owner)
        {
            var dialog = new OpenFileDialog() { Filter = "mxmlc (mxmlc.exe)|mxmlc.exe|Programs (*.exe;*.bat)|*.exe;*.bat", Title = "Flex SDK compiler for AS3 edits" };

            if (dialog.ShowDialog(owner) != true)
                return false;

            SetMxmlc(dialog.FileName);
            LogView.Add(LogKind.Info, $"mxmlc for AS3 edits: {dialog.FileName}");
            return true;
        }

        /// <param name="path">The compiler, or "" for mxmlc.exe from PATH.</param>
        internal static void SetMxmlc(string path)
        {
            SettingsManager.Instance.Settings.IggyEditor_MxmlcPath = path;
            SettingsManager.Instance.SaveSettings();
            mxmlcSearched = false;
        }
        #endregion
    }
}
